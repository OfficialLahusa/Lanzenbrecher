"""
Policy logits per location (location_policy.py): a move that names a place reads its logit from that place's encoder
code and its own row's context, the robber from its tile and its victim together, every other move from the token head
as today. Plus what the net hands a policy head (StructuredValueNet.policy_parts) and the probe's per-row KL and kinds.

Skipped when torch is not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import os
import sys
import unittest

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))

from state_to_vector import FEATURE_DIM  # noqa: E402

try:
    import torch
    from block_encoder import LAND_TILES
    from location_policy import (CITY, EDGE_TYPES, FIRST_INITIAL_ROAD, FIRST_INITIAL_SETTLEMENT, INTERSECTION_TYPES, PLACE_COUNT,
                                 ROAD, ROBBER, SECOND_INITIAL_ROAD, SECOND_INITIAL_SETTLEMENT, SETTLEMENT, LocationPolicyHead,
                                 TokenPolicyHead, graft_hybrid_head)
    from probe_policy_head import row_kinds, row_kl
    from structured_net import StructuredValueNet
except ImportError as error:  # pragma: no cover - depends on the environment
    IMPORT_ERROR = error
else:
    IMPORT_ERROR = None

# The token layout of policy_layout.json (ActionEncoding.cs)
LAYOUT = {"move_types": [0, 19], "intersections": [19, 54], "edges": [73, 72], "tiles": [145, 49], "victims": [194, 4],
          "given_resources": [198, 5], "received_resources": [203, 5], "discarded_resources": [208, 5], "vocabulary": [0, 213],
          "max_tokens": [6]}
I0, E0, T0, V0, GIVEN, RECEIVED = 19, 73, 145, 194, 198, 203
END_TURN, FOUR_TO_ONE = 0, 15
WIDTHS = (6, 5, 3, 7)                                       # tile, intersection, edge and player code widths
FEATURES = 12


def parts(batch=3, seed=0, frame=None, acting=None):
    """What policy_parts hands out, with random codes"""
    generator = torch.Generator().manual_seed(seed)
    tile, intersection, edge, player = WIDTHS
    return {"features": torch.randn(batch, FEATURES, generator=generator),
            "tile_code": torch.randn(batch, len(LAND_TILES), tile, generator=generator),
            "intersection_code": torch.randn(batch, 54, intersection, generator=generator),
            "edge_code": torch.randn(batch, 72, edge, generator=generator),
            "player_code": torch.randn(batch, 4, player, generator=generator),
            "frame": torch.zeros(batch, dtype=torch.long) if frame is None else frame,
            "acting": torch.zeros(batch, dtype=torch.long) if acting is None else acting}


def moves(*specs):
    """rows, tokens [moves, 6] (-1 padded) and weights from (row, [tokens]) pairs"""
    rows = torch.tensor([row for row, _ in specs], dtype=torch.long)
    tokens = torch.full((len(specs), 6), -1, dtype=torch.long)
    for m, (_, toks) in enumerate(specs):
        tokens[m, :len(toks)] = torch.tensor(toks)
    return rows, tokens, (tokens >= 0).float()


def head(seed=1):
    torch.manual_seed(seed)
    return LocationPolicyHead(LAYOUT, FEATURES, 19, 213, WIDTHS, dim=8, hidden=9).eval()


def changed(before, after):
    return [m for m in range(len(before)) if not torch.isclose(before[m], after[m], atol=1e-6)]


def every_place_move(rows):
    """Every move that names a place, in each of the rows, with the column its logit has in the place table (the layout of
    ActionEncoding.PlaceIndex, worked out here on its own), plus two moves without a place (column -1)"""
    specs, columns = [], []
    for row in rows:
        for slot, move_type in enumerate((SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT)):
            for place in range(54):
                specs.append((row, [move_type, I0 + place]))
                columns.append(slot * 54 + place)
        for slot, move_type in enumerate((ROAD, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD)):
            for place in range(72):
                specs.append((row, [move_type, E0 + place]))
                columns.append(216 + slot * 72 + place)
        for tile in LAND_TILES:
            for victim in range(4):
                specs.append((row, [ROBBER, T0 + tile, V0 + victim]))
                columns.append(432 + tile * 4 + victim)
        specs += [(row, [END_TURN]), (row, [FOUR_TO_ONE, GIVEN + 1, RECEIVED + 2])]
        columns += [-1, -1]
    return specs, torch.tensor(columns)


def scored_like_csharp(queries, embeddings, dim, rows, tokens, weights, columns):
    """The logits as ActionEncoding.Logits computes them from the exported outputs: the query of the move's type times the
    weighted sum of its token embeddings, plus its column of the place table after the queries"""
    types = 19 * dim
    logits = np.zeros(len(rows))
    for m in range(len(rows)):
        query = queries[rows[m], tokens[m, 0] * dim:(tokens[m, 0] + 1) * dim]
        for t in range(tokens.shape[1]):
            if tokens[m, t] >= 0:
                logits[m] += weights[m, t] * float(query @ embeddings[tokens[m, t]])
        if columns[m] >= 0:
            logits[m] += queries[rows[m], types + columns[m]]
    return logits


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class LocationPolicyTest(unittest.TestCase):
    def test_the_place_kinds_follow_the_move_types_of_the_action_encoding(self):
        self.assertEqual((ROAD, SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT, FIRST_INITIAL_ROAD,
                          SECOND_INITIAL_ROAD, ROBBER), (5, 6, 7, 8, 9, 10, 11, 12))
        self.assertEqual(set(INTERSECTION_TYPES), {SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT})
        self.assertEqual(set(EDGE_TYPES), {ROAD, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD})

    def test_an_intersection_move_reads_its_own_intersection_in_its_own_row(self):
        model, p = head(), parts()
        rows, tokens, weights = moves((0, [SETTLEMENT, I0 + 5]), (1, [CITY, I0 + 7]), (0, [FIRST_INITIAL_SETTLEMENT, I0 + 53]),
                                      (2, [SECOND_INITIAL_SETTLEMENT, I0 + 0]))
        with torch.no_grad():
            before = model(p, rows, tokens, weights)
            for row, place, expected in ((0, 5, [0]), (1, 7, [1]), (0, 53, [2]), (2, 0, [3]), (0, 6, []), (1, 5, []), (2, 53, [])):
                q = {k: v.clone() for k, v in p.items()}
                q["intersection_code"][row, place] += 1.0
                self.assertEqual(changed(before, model(q, rows, tokens, weights)), expected, (row, place))
            # The context comes from the move's own row
            q = {k: v.clone() for k, v in p.items()}
            q["features"][1] += 1.0
            self.assertEqual(changed(before, model(q, rows, tokens, weights)), [1])

    def test_the_four_intersection_types_score_the_same_place_differently(self):
        model, p = head(), parts()
        rows, tokens, weights = moves(*[(0, [t, I0 + 9]) for t in INTERSECTION_TYPES])
        with torch.no_grad():
            logits = model(p, rows, tokens, weights)
        self.assertEqual(len(set(np.round(logits.numpy(), 6))), 4)

    def test_an_edge_move_reads_its_own_edge(self):
        model, p = head(), parts()
        rows, tokens, weights = moves((0, [ROAD, E0 + 0]), (1, [FIRST_INITIAL_ROAD, E0 + 71]), (2, [SECOND_INITIAL_ROAD, E0 + 30]))
        with torch.no_grad():
            before = model(p, rows, tokens, weights)
            for row, place, expected in ((0, 0, [0]), (1, 71, [1]), (2, 30, [2]), (0, 1, []), (1, 70, []), (0, 30, [])):
                q = {k: v.clone() for k, v in p.items()}
                q["edge_code"][row, place] += 1.0
                self.assertEqual(changed(before, model(q, rows, tokens, weights)), expected, (row, place))
            # Intersection codes don't reach a road
            q = {k: v.clone() for k, v in p.items()}
            q["intersection_code"] += 1.0
            self.assertEqual(changed(before, model(q, rows, tokens, weights)), [])

    def test_the_robber_reads_its_tile_and_its_victim_together(self):
        model = head()
        # Row 0: absolute seats (frame 0), player 2 to act. Row 1: relative seats, frame = the player to act (3)
        p = parts(batch=2, frame=torch.tensor([0, 3]), acting=torch.tensor([2, 3]))
        k = 4
        rows, tokens, weights = moves((0, [ROBBER, T0 + LAND_TILES[k], V0 + 1]), (0, [ROBBER, T0 + LAND_TILES[k], V0 + 0]),
                                      (1, [ROBBER, T0 + LAND_TILES[0], V0 + 2]), (0, [ROBBER, T0 + LAND_TILES[18], V0 + 3]))
        with torch.no_grad():
            before = model(p, rows, tokens, weights)
            # Tiles by their land slot
            for row, slot, expected in ((0, k, [0, 1]), (1, 0, [2]), (0, 18, [3]), (0, k + 1, []), (1, k, [])):
                q = {key: v.clone() for key, v in p.items()}
                q["tile_code"][row, slot] += 1.0
                self.assertEqual(changed(before, model(q, rows, tokens, weights)), expected, ("tile", row, slot))
            # The victim one seat after the actor: absolute seat 3 in row 0, relative 2 in row 1; seat 1 in row 0 is the
            # victim three after the actor; no victim reads none of the players
            for row, seat, expected in ((0, 3, [0]), (0, 1, [3]), (1, 2, [2]), (0, 2, []), (0, 0, []), (1, 1, [])):
                q = {key: v.clone() for key, v in p.items()}
                q["player_code"][row, seat] += 1.0
                self.assertEqual(changed(before, model(q, rows, tokens, weights)), expected, ("victim", row, seat))
            # Tile and victim are not just added: the same victim change moves the logit by different amounts on two tiles
            rows2, tokens2, weights2 = moves((0, [ROBBER, T0 + LAND_TILES[2], V0 + 1]), (0, [ROBBER, T0 + LAND_TILES[7], V0 + 1]),
                                             (0, [ROBBER, T0 + LAND_TILES[2], V0 + 2]), (0, [ROBBER, T0 + LAND_TILES[7], V0 + 2]))
            logits = model(p, rows2, tokens2, weights2)
            self.assertFalse(torch.isclose(logits[2] - logits[0], logits[3] - logits[1], atol=1e-5))

    def test_other_moves_keep_the_token_readout(self):
        model, p = head(), parts()
        rows, tokens, weights = moves((0, [END_TURN]), (1, [FOUR_TO_ONE, GIVEN + 2, RECEIVED + 4]), (2, [SETTLEMENT, I0 + 3]))
        reference = TokenPolicyHead(FEATURES, 19, 213, dim=8)
        reference.load_state_dict(model.tokens.state_dict())
        with torch.no_grad():
            logits = model(p, rows, tokens, weights)
            expected = reference(p, rows, tokens, weights)
            torch.testing.assert_close(logits[:2], expected[:2])
            # The token readout is today's formula: the type's query times the weighted sum of the token embeddings
            query = reference.query(p["features"]).view(-1, 19, 8)
            by_hand = (query[1, FOUR_TO_ONE] * (reference.embeddings.weight[FOUR_TO_ONE] + reference.embeddings.weight[GIVEN + 2]
                                                 + reference.embeddings.weight[RECEIVED + 4])).sum()
            torch.testing.assert_close(expected[1], by_hand)
            # Board codes don't reach these moves
            q = {k: v.clone() for k, v in p.items()}
            for key in ("tile_code", "intersection_code", "edge_code", "player_code"):
                q[key] += 1.0
            self.assertEqual(changed(logits, model(q, rows, tokens, weights)), [2])

    def test_the_hybrid_adds_the_place_scorers_to_the_token_readout(self):
        torch.manual_seed(1)
        model = LocationPolicyHead(LAYOUT, FEATURES, 19, 213, WIDTHS, dim=8, hidden=9, residual=True).eval()
        p = parts()
        rows, tokens, weights = moves((0, [SETTLEMENT, I0 + 5]), (1, [ROAD, E0 + 7]), (2, [ROBBER, T0 + LAND_TILES[3], V0 + 2]),
                                      (0, [END_TURN]))
        with torch.no_grad():
            # With the scorers' outputs at zero every logit is the token readout's
            for scorer in (model.intersections, model.edges, model.robber):
                scorer.out.weight.zero_()
                scorer.out.bias.zero_()
            torch.testing.assert_close(model(p, rows, tokens, weights), model.tokens(p, rows, tokens, weights))
            # A scorer's bias moves exactly its kind's moves by that much
            model.edges.out.bias.fill_(0.5)
            difference = model(p, rows, tokens, weights) - model.tokens(p, rows, tokens, weights)
            torch.testing.assert_close(difference, torch.tensor([0.0, 0.5, 0.0, 0.0]))
            # Codes still reach only their own moves, and the token readout still reaches the place moves
            model.intersections.out.weight.normal_()
            before = model(p, rows, tokens, weights)
            q = {k: v.clone() for k, v in p.items()}
            q["intersection_code"][0, 5] += 1.0
            self.assertEqual(changed(before, model(q, rows, tokens, weights)), [0])
            model.tokens.embeddings.weight[I0 + 5] += 1.0
            self.assertEqual(changed(before, model(p, rows, tokens, weights)), [0])

    def test_a_batch_of_place_moves_learns(self):
        # Gradients reach the place scorers, and fitting one row's targets lowers its cross-entropy
        torch.manual_seed(0)
        model = LocationPolicyHead(LAYOUT, FEATURES, 19, 213, WIDTHS, dim=8, hidden=9).train()
        p = parts(batch=1)
        rows, tokens, weights = moves(*[(0, [SETTLEMENT, I0 + i]) for i in range(6)])
        target = torch.tensor([0.7, 0.1, 0.1, 0.05, 0.05, 0.0])
        optimizer = torch.optim.Adam(model.parameters(), lr=0.05)
        losses = []
        for _ in range(60):
            loss = -(target * torch.log_softmax(model(p, rows, tokens, weights), dim=0)).sum()
            optimizer.zero_grad()
            loss.backward()
            optimizer.step()
            losses.append(loss.item())
        self.assertLess(losses[-1], losses[0] - 0.3)


def net(relative_seats=False):
    torch.manual_seed(0)
    model = StructuredValueNet(FEATURE_DIM, hidden=64, normalize_inputs=True, widths=(8, 4, 4, 16), policy_types=19,
                               policy_vocabulary=213, policy_dim=8, relative_seats=relative_seats)
    model.input_mean.uniform_(-0.5, 0.5)
    model.input_scale.uniform_(0.5, 2.0)
    model.symmetrize_normalization()
    return model.eval()


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class PolicyPartsTest(unittest.TestCase):
    def test_the_parts_are_what_the_net_computes(self):
        for relative in (False, True):
            model = net(relative)
            x = torch.rand(5, FEATURE_DIM)
            # One player to act per row (the turn one-hot the encoder reads)
            from block_encoder import _TURN_PLAYER
            x[:, _TURN_PLAYER:_TURN_PLAYER + 4] = 0
            acting = torch.tensor([0, 1, 2, 3, 1])
            x[torch.arange(5), _TURN_PLAYER + acting] = 1
            seen = {}
            hooks = [getattr(model, name).register_forward_hook(lambda _, args, out, name=name: seen.__setitem__(name, out))
                     for name in ("tile", "intersection", "edge")]
            with torch.no_grad():
                outputs = model.forward_all(x)
                got = model.policy_parts(x)
            for hook in hooks:
                hook.remove()
            # The features give the net's own policy queries, the codes are the encoders' outputs
            torch.testing.assert_close(model.policy_query(got["features"]).view(-1, 19, 8), outputs["policy_query"])
            torch.testing.assert_close(got["tile_code"], seen["tile"])
            torch.testing.assert_close(got["intersection_code"], seen["intersection"])
            torch.testing.assert_close(got["edge_code"], seen["edge"])
            self.assertEqual(got["player_code"].shape, (5, 4, 16))
            self.assertEqual(got["acting"].tolist(), acting.tolist())
            self.assertEqual(got["frame"].tolist(), acting.tolist() if relative else [0] * 5)


def probe_batch():
    """Row 0: three settlement or city moves, the second most visited. Row 1: no moves. Row 2: a robber and an end of turn."""
    rows, tokens, weights = moves((0, [SETTLEMENT, I0 + 1]), (0, [SETTLEMENT, I0 + 2]), (0, [CITY, I0 + 3]),
                                  (2, [ROBBER, T0 + LAND_TILES[0], V0 + 1]), (2, [END_TURN]))
    slots = torch.tensor([0, 1, 2, 0, 1])
    targets = torch.tensor([[0.2, 0.5, 0.3], [0, 0, 0], [0.9, 0.1, 0]])
    mask = torch.tensor([[True, True, True], [False, False, False], [True, True, False]])
    return {"policy_rows": rows, "policy_slots": slots, "policy_tokens": tokens, "policy_weights": weights,
            "policy_targets": targets, "policy_mask": mask}


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class PlaceTableTest(unittest.TestCase):
    """The place scorers' values as one table per row (LocationPolicyHead.place_logits), which the export hands the C#
    search after the queries, and the column of each move in it (place_index, ActionEncoding.PlaceIndex in C#)"""

    def test_each_place_move_has_its_column_in_the_layout_of_the_action_encoding(self):
        # The same columns as PolicyTests.PlaceIndexFollowsTheLayoutOfThePlaceTable (C#)
        _, tokens, _ = moves((0, [SETTLEMENT, I0 + 5]), (0, [CITY, I0 + 7]), (0, [FIRST_INITIAL_SETTLEMENT, I0 + 53]),
                             (0, [SECOND_INITIAL_SETTLEMENT, I0 + 0]), (0, [ROAD, E0 + 0]), (0, [FIRST_INITIAL_ROAD, E0 + 71]),
                             (0, [SECOND_INITIAL_ROAD, E0 + 30]), (0, [ROBBER, T0 + 24, V0 + 2]), (0, [ROBBER, T0 + 48, V0 + 0]),
                             (0, [END_TURN]), (0, [FOUR_TO_ONE, GIVEN + 1, RECEIVED + 2]))
        self.assertEqual(PLACE_COUNT, 628)
        self.assertEqual(head().place_index(tokens).tolist(), [5, 61, 161, 162, 216, 359, 390, 530, 624, -1, -1])
        specs, columns = every_place_move([0])
        self.assertEqual(head().place_index(moves(*specs)[1]).tolist(), columns.tolist())

    def test_the_table_holds_what_the_head_gives_every_place_move(self):
        # Rows with different players to act and frames, so the robber's victim is a different seat in each
        p = parts(batch=4, frame=torch.tensor([0, 0, 1, 3]), acting=torch.tensor([0, 2, 1, 2]))
        specs, columns = every_place_move(range(4))
        rows, tokens, weights = moves(*specs)
        for residual in (True, False):
            torch.manual_seed(2)
            model = LocationPolicyHead(LAYOUT, FEATURES, 19, 213, WIDTHS, dim=8, hidden=9, residual=residual).eval()
            with torch.no_grad():
                logits = model(p, rows, tokens, weights)
                readout = model.tokens(p, rows, tokens, weights)
                table = model.place_logits(p)
            self.assertEqual(tuple(table.shape), (4, PLACE_COUNT))
            placed = columns >= 0
            expected = table[rows[placed], columns[placed]] + (readout[placed] if residual else 0)
            torch.testing.assert_close(logits[placed], expected, msg=f"residual {residual}")
            torch.testing.assert_close(logits[~placed], readout[~placed])
            # The robber never stands on water: those columns stay 0
            water = torch.tensor([tile for tile in range(49) if tile not in LAND_TILES])
            self.assertTrue((table[:, (432 + water[:, None] * 4 + torch.arange(4)).flatten()] == 0).all())


def hybrid_net(relative_seats=False, placements=False):
    torch.manual_seed(0)
    model = StructuredValueNet(FEATURE_DIM, hidden=64, normalize_inputs=True, widths=(8, 4, 4, 16), policy_types=19, aux_heads=placements,
                               policy_vocabulary=213, policy_dim=8, relative_seats=relative_seats, policy_head="hybrid", policy_layout=LAYOUT)
    model.placements_trained = placements
    model.input_mean.uniform_(-0.5, 0.5)
    model.input_scale.uniform_(0.5, 2.0)
    return model.eval()


def turn_states(batch=3):
    from block_encoder import _TURN_PLAYER
    x = torch.rand(batch, FEATURE_DIM)
    x[:, _TURN_PLAYER:_TURN_PLAYER + 4] = 0
    x[torch.arange(batch), _TURN_PLAYER + torch.arange(batch) % 4] = 1
    return x


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class HybridNetTest(unittest.TestCase):
    def test_the_net_scores_moves_with_its_hybrid_head(self):
        model, x = hybrid_net(), turn_states()
        self.assertIsNone(model.policy_query)
        self.assertIsNone(model.policy_embeddings)
        self.assertTrue(model.policy_location.residual)
        rows, tokens, weights = moves((0, [SETTLEMENT, I0 + 5]), (1, [ROAD, E0 + 7]), (2, [ROBBER, T0 + LAND_TILES[3], V0 + 2]),
                                      (0, [END_TURN]))
        with torch.no_grad():
            state = model.forward_all(x)["policy_query"]
            logits = model.policy_logits(state, rows, tokens, weights)
            # The same as the head on what policy_parts hands out
            expected = model.policy_location(model.policy_parts(x), rows, tokens, weights)
        torch.testing.assert_close(logits, expected)

    def test_the_policy_loss_trains_the_hybrid_head_and_the_trunk(self):
        from state_value_net import policy_cross_entropy
        model = hybrid_net().train()
        x = turn_states()
        batch = probe_batch()
        # The place scorers reach the codes of exactly the places the moves name (with the features cut off, the codes'
        # only way to the loss): intersections 1 to 3 of row 0, the robber's tile and victim in row 2 (row 2's player to
        # act is 2, the victim one seat after it)
        state = dict(model.forward_all(x)["policy_query"])
        state["features"] = state["features"].detach()
        for key in ("intersection_code", "tile_code", "player_code"):
            state[key].retain_grad()
        loss, _ = policy_cross_entropy(model, state, batch)
        loss.backward()
        # (Row 2's intersections are reached too, through the victim's player code, which sums what the player owns)
        used = state["intersection_code"].grad.abs().sum(dim=-1)
        self.assertEqual(torch.nonzero(used[0]).flatten().tolist(), [1, 2, 3])
        self.assertEqual(torch.nonzero(used[1]).flatten().tolist(), [])
        self.assertEqual(torch.nonzero(state["tile_code"].grad.abs().sum(dim=-1)).tolist(), [[2, 0]])
        self.assertEqual(torch.nonzero(state["player_code"].grad.abs().sum(dim=-1)).tolist(), [[2, 3]])
        # With the features, the loss trains the trunk too
        model.zero_grad()
        loss, _ = policy_cross_entropy(model, model.forward_all(x)["policy_query"], batch)
        loss.backward()
        self.assertTrue(torch.isfinite(loss))
        for name, parameter in (("place scorer", model.policy_location.intersections.code.weight),
                                ("robber's victim", model.policy_location.victim.weight),
                                ("token readout", model.policy_location.tokens.query.weight),
                                ("trunk", model.trunk[0].weight), ("intersection encoder", model.intersection[0].weight)):
            self.assertGreater(parameter.grad.abs().sum().item(), 0, name)

    def test_a_hybrid_net_exports_its_place_table_after_its_queries(self):
        import tempfile
        import onnxruntime as ort
        from export_onnx import export_model
        for relative_seats in (False, True):
            model, x = hybrid_net(relative_seats), turn_states(4)
            specs, columns = every_place_move(range(4))
            rows, tokens, weights = moves(*specs)
            with torch.no_grad():
                expected = model.policy_logits(model.forward_all(x)["policy_query"], rows, tokens, weights).numpy()
            with tempfile.TemporaryDirectory() as directory:
                path = os.path.join(directory, "hybrid.onnx")
                self.assertLess(export_model(model, path, FEATURE_DIM), 1e-4)
                session = ort.InferenceSession(path, providers=["CPUExecutionProvider"])
                self.assertEqual(["logits", "policy_query", "policy_embeddings"], [output.name for output in session.get_outputs()])
                _, queries, embeddings = session.run(None, {"state": x.numpy()})
            self.assertEqual((4, 19 * 8 + PLACE_COUNT), queries.shape)
            np.testing.assert_allclose(embeddings, model.policy_location.tokens.embeddings.weight.detach().numpy(), rtol=1e-6)
            # The queries come as float16, as the token net's
            actual = scored_like_csharp(queries.astype(np.float32), embeddings, 8, rows.numpy(), tokens.numpy(), weights.numpy(), columns.numpy())
            np.testing.assert_allclose(actual, expected, atol=2e-2, err_msg=f"relative seats {relative_seats}")
        # The float16 export (layers in float16, for CUDA) passes its parity check too
        with tempfile.TemporaryDirectory() as directory:
            self.assertLess(export_model(hybrid_net(True), os.path.join(directory, "hybrid16.onnx"), FEATURE_DIM, fp16=True), 5e-2)

    def test_a_probe_head_grafted_onto_a_token_net_gives_the_probes_logits_and_the_nets_value(self):
        torch.manual_seed(3)
        token_net = StructuredValueNet(FEATURE_DIM, hidden=64, normalize_inputs=True, widths=(8, 4, 4, 16), policy_types=19,
                                       policy_vocabulary=213, policy_dim=8, aux_heads=True).eval()
        token_net.placements_trained = True
        probe = LocationPolicyHead(LAYOUT, 32, 19, 213, (8, 4, 4, 16), dim=8, hidden=5, residual=True).eval()
        x = turn_states(4)
        specs, _ = every_place_move(range(4))
        rows, tokens, weights = moves(*specs)
        with torch.no_grad():
            before = token_net.forward_all(x)
            expected = probe(token_net.policy_parts(x), rows, tokens, weights)
        grafted = graft_hybrid_head(token_net, probe.state_dict(), LAYOUT)
        self.assertIsNone(grafted.policy_query)
        self.assertIsNone(grafted.policy_embeddings)
        self.assertTrue(grafted.policy_location.residual)
        with torch.no_grad():
            after = grafted.forward_all(x)
            for key in ("logits", "placements"):
                torch.testing.assert_close(after[key], before[key], rtol=0, atol=0)
            torch.testing.assert_close(grafted.policy_logits(after["policy_query"], rows, tokens, weights), expected)
        # A head of other widths doesn't fit
        other = LocationPolicyHead(LAYOUT, 32, 19, 213, (8, 4, 4, 16), dim=4, hidden=5, residual=True)
        with self.assertRaises(RuntimeError):
            graft_hybrid_head(token_net, other.state_dict(), LAYOUT)
        # A net without the token readout has nothing to graft onto
        with self.assertRaises(ValueError):
            graft_hybrid_head(hybrid_net(), probe.state_dict(), LAYOUT)

    def test_training_takes_the_head_from_the_command_line(self):
        from state_value_net import StateValueModule
        from train import build_parser
        self.assertEqual(build_parser().parse_args([]).policy_head, "token")
        self.assertEqual(build_parser().parse_args(["--policy-head", "hybrid"]).policy_head, "hybrid")
        module = StateValueModule(in_dim=FEATURE_DIM, hidden=64, structured=True, blocks=[8, 4, 4, 16], policy_weight=1.0,
                                  policy_types=19, policy_vocabulary=213, policy_dim=8, policy_head="hybrid", policy_layout=LAYOUT)
        self.assertIsNotNone(module.model.policy_location)
        token = StateValueModule(in_dim=FEATURE_DIM, hidden=64, structured=True, blocks=[8, 4, 4, 16], policy_weight=1.0,
                                 policy_types=19, policy_vocabulary=213, policy_dim=8)
        self.assertIsNone(token.model.policy_location)
        self.assertIsNotNone(token.model.policy_query)


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class ProbeMetricsTest(unittest.TestCase):
    def batch(self):
        return probe_batch()

    def test_each_row_is_kinded_by_its_most_visited_move(self):
        self.assertEqual(row_kinds(self.batch()).tolist(), [SETTLEMENT, -1, ROBBER])

    def test_the_row_kl_is_the_cross_entropy_above_the_targets_entropy(self):
        batch = self.batch()
        logits = torch.tensor([0.5, 1.0, -0.3, 2.0, 0.1])
        kl, has_moves = row_kl(logits, batch)
        self.assertEqual(has_moves.tolist(), [True, False, True])
        for row, (z, t) in {0: ([0.5, 1.0, -0.3], [0.2, 0.5, 0.3]), 2: ([2.0, 0.1], [0.9, 0.1])}.items():
            z, t = np.array(z), np.array(t)
            log_p = z - np.log(np.exp(z).sum())
            self.assertAlmostEqual(kl[row].item(), float((t * (np.log(t) - log_p)).sum()), places=5)
        self.assertEqual(kl[1].item(), 0.0)


if __name__ == "__main__":
    unittest.main()
