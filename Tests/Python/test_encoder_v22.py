"""
The v2.2 encoder additions of the structured net (structured_net.py, train.py --encoder-extras):
- reach: per player and intersection how many free road steps away it is (0 to 3 and more, never through a foreign
  building), per player and edge whether a road can be built there now, checked against a breadth-first search on the
  fixtures' YAML, including a board where a foreign settlement cuts a path
- hop2: a second round in which each code sees its neighbors' codes, checked against a hand computation
- pool: the mean and maximum of each kind of code, added to every code through a linear layer, checked by hand
All three start at zero output, so a net with them computes what v2.1 computes, and every combination exports with parity.

Skipped when torch or onnxruntime are not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import copy
import os
import sys
import tempfile
import unittest

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))

from state_to_vector import CLASSIC_EDGE_INTERSECTIONS, FEATURE_DIM, load_state_yaml, state_to_feature_vector  # noqa: E402

try:
    import torch
    from structured_net import StructuredValueNet, _aggregate
except ImportError as error:  # pragma: no cover - depends on the environment
    IMPORT_ERROR = error
else:
    IMPORT_ERROR = None

FIXTURES = os.path.join(REPO, "Tests", "Fixtures", "Vectorizer")
FIXTURE_NAMES = ("setup", "initial", "first_roll", "robber", "discard", "midgame", "ended")
INTERSECTIONS = 54
EDGES_AT = [[e for e, ends in enumerate(CLASSIC_EDGE_INTERSECTIONS) if i in ends] for i in range(INTERSECTIONS)]


def game(name):
    return load_state_yaml(os.path.join(FIXTURES, f"{name}.yaml"))["GameState"]


def reference_reach(state):
    """Per player: the free road steps to every intersection (0 on the own network, 3 for three or more), and whether a
    road can be built on every edge now, by breadth-first search on the YAML"""
    board = state["Board"]
    owner = [x["Owner"] if x["Building"] != "None" else -1 for x in board["Intersections"]]
    road = [x["Owner"] if x["Building"] == "Road" else -1 for x in board["Edges"]]
    distance = np.full((4, INTERSECTIONS), 3)
    buildable = np.zeros((4, len(road)))
    for p in range(4):
        # The network: own buildings and the ends of own roads, but no intersection with a foreign building
        network = {i for i in range(INTERSECTIONS) if owner[i] == p}
        network |= {i for e, ends in enumerate(CLASSIC_EDGE_INTERSECTIONS) if road[e] == p for i in ends}
        network = {i for i in network if owner[i] in (-1, p)}
        distance[p, list(network)] = 0
        reached, frontier = set(network), set(network)
        for steps in (1, 2):
            new = set()
            for i in frontier:
                for e in EDGES_AT[i]:
                    if road[e] == -1:
                        new |= {j for j in CLASSIC_EDGE_INTERSECTIONS[e] if j not in reached}
            distance[p, list(new)] = steps
            reached |= new
            # A foreign building can be reached but not passed
            frontier = {j for j in new if owner[j] in (-1, p)}
        for e, ends in enumerate(CLASSIC_EDGE_INTERSECTIONS):
            buildable[p, e] = road[e] == -1 and any(i in network for i in ends)
    return distance, buildable


def blocked_midgame():
    """The midgame with a settlement of player 1 on a free intersection one step from player 0's network, so one of
    player 0's paths is cut there"""
    original = game("midgame")
    distance, _ = reference_reach(original)
    for i in range(INTERSECTIONS):
        if distance[0, i] != 1 or original["Board"]["Intersections"][i]["Building"] != "None":
            continue
        state = copy.deepcopy(original)
        state["Board"]["Intersections"][i]["Building"], state["Board"]["Intersections"][i]["Owner"] = "Settlement", 1
        # Only a settlement that makes some intersection farther away for player 0 cuts a path
        if (reference_reach(state)[0][0] > distance[0]).any():
            return state
    raise AssertionError("no free intersection one step from player 0 cuts a path")


def net(**extras):
    torch.manual_seed(0)
    return StructuredValueNet(FEATURE_DIM, hidden=64, widths=(8, 4, 4, 16), relative_seats=False, **extras).eval()


def capture(model, x):
    seen = {}
    hooks = [getattr(model, name).register_forward_pre_hook(lambda _, args, name=name: seen.__setitem__(name, args[0]))
             for name in ("intersection", "edge")]
    with torch.no_grad():
        model.forward_all(x)
    for hook in hooks:
        hook.remove()
    return seen


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class EncoderV22Test(unittest.TestCase):
    def test_reach_matches_a_search_on_the_board(self):
        model = net(reach=True)
        plain = net()
        own_intersection = plain.intersection[0].in_features
        own_edge = plain.edge[0].in_features
        states = [(name, game(name)) for name in FIXTURE_NAMES] + [("midgame with a cut path", blocked_midgame())]
        cut = False
        for name, state in states:
            distance, buildable = reference_reach(state)
            seen = capture(model, torch.tensor(np.asarray(state_to_feature_vector(state), dtype=np.float32))[None])
            reach = seen["intersection"][0, :, own_intersection:].numpy()
            self.assertEqual(reach.shape, (INTERSECTIONS, 16))
            # One-hot over 0, 1, 2 and 3 or more steps, players one after another
            expected = np.zeros((INTERSECTIONS, 16))
            for p in range(4):
                expected[np.arange(INTERSECTIONS), 4 * p + distance[p]] = 1
            np.testing.assert_array_equal(reach, expected, err_msg=f"{name}: steps per player")
            np.testing.assert_array_equal(seen["edge"][0, :, own_edge:].numpy(), buildable.T, err_msg=f"{name}: buildable roads")
            if name == "midgame with a cut path":
                before, _ = reference_reach(game("midgame"))
                cut = bool((distance[0] > before[0]).any())
        self.assertTrue(cut, "the inserted settlement cuts none of player 0's paths")
        # The midgame has every distance for some player
        distance, _ = reference_reach(game("midgame"))
        self.assertEqual(set(np.unique(distance)), {0, 1, 2, 3})

    def test_the_additions_start_as_v2_1(self):
        x = torch.rand(4, FEATURE_DIM)
        plain = net()
        with torch.no_grad():
            expected = plain.forward_all(x)["logits"]
        for extras in ({"second_hop": True}, {"pooled_context": True}, {"second_hop": True, "pooled_context": True}):
            model = net(**extras)
            missing, unexpected = model.load_state_dict(plain.state_dict(), strict=False)
            self.assertEqual(unexpected, [])
            self.assertTrue(missing and all(key.startswith(("hop_", "pool_")) for key in missing), (extras, missing))
            with torch.no_grad():
                torch.testing.assert_close(model.forward_all(x)["logits"], expected, msg=str(extras))

    def test_the_second_hop_reads_the_neighbors_codes(self):
        model = net(second_hop=True)
        for module in (model.hop_intersection, model.hop_edge, model.hop_tile):
            torch.nn.init.normal_(module[-1].weight, std=0.5)
        x = torch.rand(2, FEATURE_DIM)
        with torch.no_grad():
            parts = model._encode_parts(x)
            first = model._first_codes(x)
            tile, intersection, edge = first["tile_code"], first["intersection_code"], first["edge_code"]
            # By hand for intersection 9, edge 30 and tile 4 of row 1
            i, e, t = 9, 30, 4
            neighbors = [j for f in EDGES_AT[i] for j in CLASSIC_EDGE_INTERSECTIONS[f] if j != i]
            tiles_at = model.intersection_tiles[i].nonzero().flatten().tolist()
            expected_i = intersection[1, i] + model.hop_intersection(torch.cat(
                [intersection[1, i], intersection[1, neighbors].sum(0), edge[1, EDGES_AT[i]].sum(0), tile[1, tiles_at].sum(0)]))
            torch.testing.assert_close(parts["intersection_code"][1, i], expected_i)
            ends = list(CLASSIC_EDGE_INTERSECTIONS[e])
            edge_neighbors = [f for j in ends for f in EDGES_AT[j] if f != e]
            expected_e = edge[1, e] + model.hop_edge(torch.cat([edge[1, e], intersection[1, ends].sum(0), edge[1, edge_neighbors].sum(0)]))
            torch.testing.assert_close(parts["edge_code"][1, e], expected_e)
            corners = model.intersection_tiles[:, t].nonzero().flatten().tolist()
            expected_t = tile[1, t] + model.hop_tile(torch.cat([tile[1, t], intersection[1, corners].sum(0)]))
            torch.testing.assert_close(parts["tile_code"][1, t], expected_t)

    def test_the_pooled_context_adds_the_same_bias_to_every_code_of_a_kind(self):
        model = net(pooled_context=True)
        for module in (model.pool_tile, model.pool_intersection, model.pool_edge):
            torch.nn.init.normal_(module.weight, std=0.5)
        x = torch.rand(3, FEATURE_DIM)
        with torch.no_grad():
            parts = model._encode_parts(x)
            first = model._first_codes(x)
            pooled = torch.cat([torch.cat([code.mean(dim=1), code.amax(dim=1)], dim=-1)
                                for code in (first["tile_code"], first["intersection_code"], first["edge_code"])], dim=-1)
            for kind, module in (("tile_code", model.pool_tile), ("intersection_code", model.pool_intersection), ("edge_code", model.pool_edge)):
                torch.testing.assert_close(parts[kind], first[kind] + module(pooled)[:, None, :], msg=kind)

    def test_every_combination_exports_with_parity(self):
        from export_onnx import export_model
        for extras in ({"reach": True}, {"second_hop": True}, {"pooled_context": True},
                       {"reach": True, "second_hop": True, "pooled_context": True}):
            model = net(normalize_inputs=True, **extras)
            for module in model.modules():
                if isinstance(module, torch.nn.Linear) and module.weight.abs().sum() == 0:
                    torch.nn.init.normal_(module.weight, std=0.3)
            with tempfile.TemporaryDirectory() as directory:
                difference = export_model(model, os.path.join(directory, "v22.onnx"), FEATURE_DIM)
            self.assertLess(difference, 1e-4, str(extras))

    def test_a_checkpoint_without_the_additions_loads_and_computes_the_same(self):
        from state_value_net import StateValueModule
        from train import check_init_keys, extend_encoders

        def module(extras, seed):
            torch.manual_seed(seed)
            return StateValueModule(in_dim=FEATURE_DIM, hidden=64, structured=True, blocks=[8, 4, 4, 16], relative_seats=False,
                                    normalize_inputs=True, policy_weight=1.0, policy_types=19, policy_vocabulary=213, policy_dim=8,
                                    encoder_extras=extras).eval()

        plain = module("", 0)
        # A normalization of its own, which the load has to carry over
        plain.model.input_mean.normal_(0, 0.1)
        extended = module("reach,hop2,pool", 1)
        state = extend_encoders(plain.state_dict(), extended.state_dict())
        missing, unexpected = extended.load_state_dict(state, strict=False)
        check_init_keys(missing, unexpected)
        self.assertEqual(unexpected, [])
        self.assertTrue(missing and all(key.startswith(("model.hop_", "model.pool_")) for key in missing), missing)

        # The reach inputs come after each encoder's own: their columns start at zero, the others are the checkpoint's
        for name in ("intersection", "edge"):
            old, new = getattr(plain.model, name)[0].weight, getattr(extended.model, name)[0].weight
            self.assertGreater(new.shape[1], old.shape[1], name)
            torch.testing.assert_close(new[:, :old.shape[1]], old)
            self.assertTrue((new[:, old.shape[1]:] == 0).all(), name)

        # So the net computes what the checkpoint computes: value and policy, on real positions (where reach is not zero)
        x = torch.tensor(np.stack([np.asarray(state_to_feature_vector(game(name)), dtype=np.float32) for name in FIXTURE_NAMES]
                                  + [np.asarray(state_to_feature_vector(blocked_midgame()), dtype=np.float32)]))
        with torch.no_grad():
            before, after = plain.model.forward_all(x), extended.model.forward_all(x)
        for key in ("logits", "policy_query"):
            torch.testing.assert_close(after[key], before[key], msg=key)
        self.assertTrue((capture(extended.model, x)["intersection"][..., -16:] != 0).any(), "the fixtures give the reach inputs nothing to read")

        # A checkpoint whose encoders are wider than the model's, or another shape, is refused, as are keys missing elsewhere
        with self.assertRaises(ValueError):
            extend_encoders(extended.state_dict(), plain.state_dict())
        other = dict(plain.state_dict())
        other["model.edge.0.weight"] = other["model.edge.0.weight"][:-1]
        with self.assertRaises(ValueError):
            extend_encoders(other, extended.state_dict())
        with self.assertRaises(SystemExit):
            check_init_keys(["model.trunk.0.weight"], [])
        with self.assertRaises(SystemExit):
            check_init_keys([], ["model.something"])
        check_init_keys(["model.policy_query.weight"], [])

    def test_training_takes_the_additions_from_the_command_line(self):
        from state_value_net import StateValueModule
        from train import build_parser
        self.assertEqual(build_parser().parse_args([]).encoder_extras, "")
        self.assertEqual(build_parser().parse_args(["--encoder-extras", "reach,pool"]).encoder_extras, "reach,pool")
        module = StateValueModule(in_dim=FEATURE_DIM, hidden=64, structured=True, blocks=[8, 4, 4, 16], encoder_extras="reach,hop2")
        self.assertTrue(module.model.reach and module.model.second_hop and not module.model.pooled_context)
        with self.assertRaises(ValueError):
            StateValueModule(in_dim=FEATURE_DIM, hidden=64, structured=True, blocks=[8, 4, 4, 16], encoder_extras="reach,hop3")


if __name__ == "__main__":
    unittest.main()
