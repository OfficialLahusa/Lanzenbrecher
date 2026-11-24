"""
The probe of a trade evaluation head (probe_trade_head.py): reading the output of SelfPlayCollector trade-targets, the
head's 28 numbers, the role order of its outputs, the code slots, the worth of a candidate as TradeOffers judges it in
one world, the 16 best of a ranking and what is lost by keeping only those, the hand heuristic of the bots without a
net, and the head itself (context once per position, the partner's code per row).

Skipped when torch is not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import copy
import csv
import json
import os
import sys
import tempfile
import unittest

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))

try:
    import torch
    from probe_trade_head import (TradeHead, after_trade_features, batch_rows, candidate_worth, change_targets, code_slot, decision,
                                  hand_value, load_trade_targets, position_decisions, reencoded_and_full, reencoded_utilities, roles,
                                  row_inputs, top, trade_numbers)
    from state_to_vector import BASE_FEATURE_DIM, DERIVED_FEATURE_DIM, FEATURE_DIM, load_state_yaml, state_to_feature_vector
    from structured_net import StructuredValueNet
except ImportError as error:  # pragma: no cover - depends on the environment
    IMPORT_ERROR = error
else:
    IMPORT_ERROR = None

# Resource order of the C# side: lumber, brick, wool, grain, ore
L, B, W, G, O = range(5)
RESOURCES = ["Lumber", "Brick", "Wool", "Grain", "Ore"]
MIDGAME = os.path.join(REPO, "Tests", "Fixtures", "Vectorizer", "midgame.yaml")


def traded(state, actor, partner, give, get):
    """The YAML state after the actor gives one set of cards to the partner and gets the other"""
    state = copy.deepcopy(state)
    for r, name in enumerate(RESOURCES):
        state["Players"][actor]["ResourceCards"][name] += int(get[r] - give[r])
        state["Players"][partner]["ResourceCards"][name] += int(give[r] - get[r])
    return state


def vector(state):
    return np.asarray(state_to_feature_vector(copy.deepcopy(state)), dtype=np.float32)


def hand(**cards):
    counts = np.zeros(5, dtype=np.float32)
    for name, count in cards.items():
        counts["LBWGO".index(name)] = count
    return counts


def write_targets(directory, positions, features, hands, base, terms, after):
    """A folder in the layout SelfPlayCollector trade-targets writes"""
    with open(os.path.join(directory, "positions.csv"), "w", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        writer.writerow(["game", "action", "round", "actor", "first_row", "rows"])
        writer.writerows(positions)
    np.asarray(features, dtype="<f4").tofile(os.path.join(directory, "features.f32"))
    np.asarray(hands, dtype=np.uint8).tofile(os.path.join(directory, "hands.u8"))
    np.asarray(base, dtype="<f4").tofile(os.path.join(directory, "base_values.f32"))
    np.asarray(terms, dtype="<i2").tofile(os.path.join(directory, "terms.i16"))
    np.asarray(after, dtype="<f4").tofile(os.path.join(directory, "after_values.f32"))
    with open(os.path.join(directory, "metadata.json"), "w", encoding="utf-8") as file:
        json.dump({"feature_dim": np.asarray(features).shape[1]}, file)


def term(candidate, partner, give, get):
    return [candidate, partner, *give.astype(int), *get.astype(int)]


@unittest.skipIf(IMPORT_ERROR is not None, f"training dependencies missing: {IMPORT_ERROR}")
class TradeHeadTest(unittest.TestCase):
    def test_the_hand_value_is_the_bots_formula(self):
        # 0.02 per card, then per building its weight times the share of its cost covered, squared
        self.assertAlmostEqual(float(hand_value(hand(L=1, B=1))), 0.04 + 1 * 1.0 + 3 * 0.5 ** 2, places=5)
        self.assertAlmostEqual(float(hand_value(hand(G=2, O=3))), 0.10 + 3 * 1.0 + 3 * 0.25 ** 2 + 1.5 * (2 / 3) ** 2, places=5)
        self.assertAlmostEqual(float(hand_value(hand(L=5))), 0.10 + 1 * 0.5 ** 2 + 3 * 0.25 ** 2, places=5)
        np.testing.assert_allclose(hand_value(np.stack([hand(L=1, B=1), hand(L=5)])), [1.79, 0.5375], rtol=1e-5)

    def test_the_numbers_are_the_trade_and_both_hands_after_it(self):
        give, get = hand(L=1, B=1), hand(O=2)
        offerer, partner = hand(L=2, B=1, G=1, O=1), hand(W=1, O=3)
        numbers = trade_numbers(*(torch.as_tensor(x)[None] for x in (give, get, offerer, partner)))[0].numpy()
        # Given, asked for, the offerer's hand after (L1 G1 O3), the partner's (L1 B1 W1 O1), then what each still lacks
        # for a road, a settlement, a city and a development card
        expected = [1, 1, 0, 0, 0, 0, 0, 0, 0, 2, 1, 0, 0, 1, 3, 1, 1, 1, 0, 1, 1, 2, 1, 1, 0, 1, 4, 1]
        np.testing.assert_array_equal(numbers, expected)

    def test_the_roles_are_offerer_partner_and_the_others_after_the_offerer(self):
        np.testing.assert_array_equal(roles([1, 3, 0, 2], [3, 0, 1, 1]), [[1, 3, 2, 0], [3, 0, 1, 2], [0, 1, 2, 3], [2, 1, 3, 0]])
        after = torch.tensor([[0.1, 0.2, 0.3, 0.4], [0.5, 0.1, 0.2, 0.2]])
        base = torch.tensor([[0.25, 0.25, 0.25, 0.25], [0.4, 0.2, 0.2, 0.2]])
        changes = change_targets(after, base, torch.tensor([0, 1]), torch.as_tensor(roles([1, 0], [3, 2])))
        torch.testing.assert_close(changes, torch.tensor([[-5.0, 15.0, 5.0, -15.0], [10.0, 0.0, -10.0, 0.0]]))

    def test_a_seats_code_lies_where_the_encoding_puts_it(self):
        # Relative player p is absolute seat frame + p; absolute nets have frame 0
        self.assertEqual(code_slot(torch.tensor([2, 0, 3]), torch.tensor([2, 3, 0])).tolist(), [0, 1, 3])

    def test_a_candidate_is_worth_the_offerers_best_gain_among_accepting_partners(self):
        candidate = np.array([0, 0, 1, 2, 2, 3])
        offerer = np.array([0.010, 0.050, 0.0015, 0.004, 0.006, 0.020])
        partner = np.array([0.003, 0.001, 0.010, 0.010, 0.020, 0.002])
        # c0: the second partner wouldn't accept (0.001), c1: too little for the offerer, c2: the better of two, c3: the
        # partner's gain is not above the margin, c4: nobody holds the cards
        np.testing.assert_allclose(candidate_worth(candidate, offerer, partner, 5), [0.010, 0.0, 0.006, 0.0, 0.0])

    def test_keeping_the_best_of_a_ranking_loses_what_it_drops(self):
        np.testing.assert_array_equal(top(np.array([0.1, 0.3, 0.3, 0.2]), 3), [1, 2, 3])
        truth = np.array([0.01, 0.02, 0.0, 0.03])
        hit, lost, offer = decision(truth, np.array([5.0, 4.0, 3.0, 0.0]), k=2)
        self.assertEqual((hit, offer), (False, True))
        self.assertAlmostEqual(lost, 0.01)
        # A candidate as good as the best counts
        self.assertEqual(decision(np.array([0.03, 0.0, 0.03]), np.array([0.0, 1.0, 2.0]), k=1)[:2], (True, 0.0))
        # Nothing worth offering
        self.assertEqual(decision(np.array([0.004, 0.001]), np.array([0.0, 1.0]), k=1)[2], False)

    def test_the_collectors_files_are_read_with_each_rows_position(self):
        hands = np.arange(40).reshape(2, 4, 5) % 4
        terms = [term(0, 2, hand(L=1), hand(O=1)), term(1, 3, hand(L=1), hand(G=1)), term(0, 0, hand(B=1), hand(W=2))]
        with tempfile.TemporaryDirectory() as directory:
            write_targets(directory, [[7, 40, 3, 1, 0, 2], [9, 12, 2, 3, 2, 1]], np.arange(6).reshape(2, 3), hands,
                          [[0.25] * 4, [0.1, 0.2, 0.3, 0.4]], terms, np.arange(12).reshape(3, 4) / 12)
            data = load_trade_targets(directory)
            np.testing.assert_array_equal(data["position"], [0, 0, 1])
            np.testing.assert_array_equal(data["actor"], [1, 3])
            np.testing.assert_array_equal(data["features"][1], [3, 4, 5])
            np.testing.assert_array_equal(data["hands"], hands)
            np.testing.assert_array_equal(data["terms"][2], terms[2])
            np.testing.assert_allclose(data["after"][1], np.arange(4, 8) / 12)
            np.testing.assert_allclose(data["base"][1], [0.1, 0.2, 0.3, 0.4])
            # A first_row that doesn't add up is refused
            write_targets(directory, [[7, 40, 3, 1, 0, 2], [9, 12, 2, 3, 1, 1]], np.arange(6).reshape(2, 3), hands,
                          [[0.25] * 4] * 2, terms, np.zeros((3, 4)))
            with self.assertRaises(ValueError):
                load_trade_targets(directory)

    def test_a_batch_takes_its_positions_rows_in_its_own_order(self):
        first_row, row_count = torch.tensor([0, 3, 5, 9]), torch.tensor([3, 2, 4, 1])
        rows, local = batch_rows(first_row, row_count, torch.tensor([2, 0, 3]))
        self.assertEqual(rows.tolist(), [5, 6, 7, 8, 0, 1, 2, 9])
        self.assertEqual(local.tolist(), [0, 0, 0, 0, 1, 1, 1, 2])

    def test_each_row_reads_its_offerers_and_its_partners_hand(self):
        # Two positions, every seat with a hand of its own; the batch takes them in reverse
        hands = torch.tensor([[[1, 0, 0, 0, 0], [0, 1, 0, 0, 0], [0, 0, 1, 0, 0], [0, 0, 0, 1, 0]],
                              [[2, 0, 0, 0, 1], [0, 2, 0, 1, 0], [0, 0, 2, 0, 0], [1, 1, 1, 1, 1]]], dtype=torch.float32)
        terms = torch.tensor([term(0, 2, hand(L=1), hand(W=1)), term(0, 1, hand(G=1), hand(B=1)), term(1, 3, hand(O=1), hand(G=1))])
        actor, frames = torch.tensor([0, 2]), torch.tensor([0, 2])
        chosen = torch.tensor([1, 0])
        rows, local = batch_rows(torch.tensor([0, 1]), torch.tensor([1, 2]), chosen)
        numbers, offerer_slot, partner_slot = row_inputs(terms, hands, actor, frames, chosen, rows, local)
        self.assertEqual(rows.tolist(), [1, 2, 0])
        for r, (p, row) in enumerate(zip([1, 1, 0], [1, 2, 0])):
            offerer, partner = hands[p, actor[p]], hands[p, terms[row, 1]]
            expected = trade_numbers(terms[row, 2:7][None].float(), terms[row, 7:12][None].float(), offerer[None], partner[None])[0] / 3
            torch.testing.assert_close(numbers[r], expected)
        # Position 1 has frame 2: its offerer (seat 2) is slot 0, partners 1 and 3 slots 3 and 1; position 0 is absolute
        self.assertEqual(offerer_slot.tolist(), [0, 0])
        self.assertEqual(partner_slot.tolist(), [3, 1, 2])

    def test_the_head_reads_the_context_once_per_position_and_the_partners_code_per_row(self):
        torch.manual_seed(0)
        head = TradeHead(features=6, code_width=3, hidden=8).eval()
        numbers = torch.zeros(3, 28)
        features, codes = torch.randn(2, 6), torch.randn(2, 4, 3)
        local = torch.tensor([0, 0, 1])
        with torch.no_grad():
            out = head(numbers, local, features, codes, torch.tensor([0, 2]), torch.tensor([1, 1, 3]))
            again = head(numbers, local, features, codes, torch.tensor([0, 2]), torch.tensor([1, 2, 3]))
        self.assertEqual(out.shape, (3, 4))
        # The same numbers, position and partner give the same output; another partner another one
        torch.testing.assert_close(out[0], out[1])
        self.assertFalse(torch.allclose(out[1], again[1]))
        torch.testing.assert_close(out[[0, 2]], again[[0, 2]])
        # Each row by its own position's context and code
        alone = head(numbers[2:], torch.tensor([0]), features[1:], codes[1:], torch.tensor([2]), torch.tensor([3]))
        torch.testing.assert_close(out[2], alone[0].detach())
        # Without context only the numbers count
        plain = TradeHead(features=6, code_width=3, hidden=8, context=False)
        self.assertEqual(plain(torch.randn(5, 28), torch.zeros(5, dtype=torch.long)).shape, (5, 4))
        # Per row 28 -> 256 -> 256 -> 4: about 74k multiply-adds
        full = TradeHead(2048, 128, 256)
        per_row = full.numbers.weight.numel() + sum(m.weight.numel() for m in full.body if isinstance(m, torch.nn.Linear))
        self.assertEqual(per_row, 28 * 256 + 256 * 256 + 256 * 4)

    def test_a_trade_in_feature_space_is_the_vectorizer_on_the_traded_position(self):
        state = load_state_yaml(MIDGAME)["GameState"]
        before = vector(state)
        # Seat 3 (L2 W1 G4 O2) gives a lumber and two grain to seat 2 (L2 W3 O3) for a wool and an ore, and in a second row
        # seat 1 (G2) gives two grain to seat 0 (L1 W3 O1) for a lumber
        trades = [(3, 2, hand(L=1, G=2), hand(W=1, O=1)), (1, 0, hand(G=2), hand(L=1))]
        actor, partner = np.array([a for a, _, _, _ in trades]), np.array([p for _, p, _, _ in trades])
        give, get = np.stack([g for _, _, g, _ in trades]), np.stack([g for _, _, _, g in trades])
        after = after_trade_features(np.stack([before, before]), actor, partner, give, get)
        for row, (a, p, g, k) in enumerate(trades):
            np.testing.assert_allclose(after[row], vector(traded(state, a, p, g, k)), atol=1e-6, err_msg=f"trade {row}")
        # The derived features changed (seat 3 can afford a city now), so they were recomputed, not copied
        derived = slice(BASE_FEATURE_DIM, BASE_FEATURE_DIM + DERIVED_FEATURE_DIM)
        self.assertTrue((after[0, derived] != before[derived]).any())
        # The input stays untouched
        np.testing.assert_array_equal(before, vector(state))

    def test_reencoding_only_the_players_is_the_net_where_the_trunk_ignores_the_player_codes(self):
        state = load_state_yaml(MIDGAME)["GameState"]
        before = vector(state)
        give, get = hand(L=1, G=2), hand(W=1, O=1)
        after = after_trade_features(before[None], np.array([3]), np.array([2]), give[None], get[None])
        x_before, x_after = torch.as_tensor(before[None]), torch.as_tensor(after)
        for relative in (False, True):
            torch.manual_seed(0)
            net = StructuredValueNet(FEATURE_DIM, hidden=64, widths=(8, 4, 4, 16), relative_seats=relative).eval()
            with torch.no_grad():
                full = torch.softmax(net(x_after), dim=1)
                approx = reencoded_utilities(net, x_before, x_after, torch.tensor([0]))
                # The trunk reads the player codes, so the approximation differs from the net
                self.assertFalse(torch.allclose(approx, full, atol=1e-6), f"relative {relative}")
                # A trade of nothing gives the net's own utilities, in absolute seat order
                torch.testing.assert_close(reencoded_utilities(net, x_before, x_before, torch.tensor([0])), torch.softmax(net(x_before), dim=1))
                # Rows read their own position's trunk: the trunk of the traded position with its own codes is the net
                both = reencoded_utilities(net, torch.cat([x_after, x_before]), torch.cat([x_after, x_after]), torch.tensor([1, 0]))
                torch.testing.assert_close(both[1], full[0])
                torch.testing.assert_close(both[0], approx[0])
                # Without the player codes in the trunk's first layer, only the per-player path sees the trade: exact
                parts = net._encode_parts(x_before)
                start = sum(parts[k][0].numel() for k in ("tile_code", "intersection_code", "edge_code"))
                first = next(m for m in net.trunk if isinstance(m, torch.nn.Linear))
                first.weight[:, start:start + parts["player_code"][0].numel()] = 0
                torch.testing.assert_close(reencoded_utilities(net, x_before, x_after, torch.tensor([0])), torch.softmax(net(x_after), dim=1))

    def test_the_changes_of_a_batch_are_the_net_on_each_traded_position(self):
        state = load_state_yaml(MIDGAME)["GameState"]
        # Two different positions: the midgame, and the midgame after seat 2 gave seat 3 a wool for a grain
        states = [state, traded(state, 2, 3, hand(W=1), hand(G=1))]
        vectors = [vector(s) for s in states]
        # Position 0: seat 3 offers, to seat 2 (a lumber and two grain for a wool and an ore) and to seat 0 (a grain for a
        # wool); position 1: seat 1 offers seat 0 two grain for a lumber
        trades = [(0, 3, 2, hand(L=1, G=2), hand(W=1, O=1)), (0, 3, 0, hand(G=1), hand(W=1)), (1, 1, 0, hand(G=2), hand(L=1))]
        data = {"features": np.stack(vectors), "actor": np.array([3, 1]), "first_row": np.array([0, 2]), "rows": np.array([2, 1]),
                "terms": np.array([term(c, p, g, k) for c, (_, _, p, g, k) in enumerate(trades)], dtype=np.int16)}
        torch.manual_seed(0)
        net = StructuredValueNet(FEATURE_DIM, hidden=64, widths=(8, 4, 4, 16), relative_seats=False).eval()
        with torch.no_grad():
            rows, changes, full = reencoded_and_full(net, data, np.array([1, 0]), torch.device("cpu"))
            self.assertEqual(rows.tolist(), [2, 0, 1])
            for batch_row, global_row in enumerate(rows):
                position, actor, partner, give, get = trades[global_row]
                seats = roles([actor], [partner])[0]
                before = torch.as_tensor(vectors[position][None])
                utility_before = torch.softmax(net(before), dim=1)[0]
                # The full net on the vectorizer's own vector of the traded position, independently of the feature-space trade
                after = torch.as_tensor(vector(traded(states[position], actor, partner, give, get))[None])
                direct = torch.softmax(net(after), dim=1)[0]
                torch.testing.assert_close(full[batch_row], direct, atol=1e-5, rtol=0)
                np.testing.assert_allclose(changes["full net"][batch_row], (direct - utility_before)[seats].numpy(), atol=1e-5)
                # The re-encoded players: the trunk before the trade, the codes after it, in the same role order
                reencoded = reencoded_utilities(net, before, after, torch.tensor([0]))[0]
                np.testing.assert_allclose(changes["re-encoded players"][batch_row], (reencoded - utility_before)[seats].numpy(), atol=1e-5)

    def test_a_residual_head_starts_at_its_base_and_reads_it(self):
        torch.manual_seed(0)
        head = TradeHead(features=6, code_width=3, hidden=8, inputs=32, zero_output=True)
        args = (torch.randn(3, 32), torch.tensor([0, 0, 1]), torch.randn(2, 6), torch.randn(2, 4, 3), torch.tensor([0, 2]), torch.tensor([1, 1, 3]))
        torch.testing.assert_close(head(*args), torch.zeros(3, 4))
        # It learns: after a step its output moves
        optimizer = torch.optim.SGD(head.parameters(), lr=0.1)
        head(*args).sum().backward()
        optimizer.step()
        self.assertFalse(torch.allclose(head(*args), torch.zeros(3, 4)))
        self.assertEqual(head.numbers.in_features, 32)

    def test_the_decisions_of_a_batch_judge_each_position_on_its_own_rows(self):
        rng = np.random.default_rng(0)
        hands = np.zeros((2, 4, 5), dtype=np.uint8)
        hands[:, :, :] = 2
        # The seat after position 0's offerer would rank the other way (a grain completes its city)
        hands[0, 1] = [2, 2, 2, 1, 3]
        terms = np.array([term(0, 1, hand(L=1), hand(O=1)), term(1, 1, hand(L=1), hand(G=1)), term(1, 2, hand(L=1), hand(G=1)),
                          term(0, 3, hand(B=1), hand(W=1)), term(1, 3, hand(B=1), hand(O=1))], dtype=np.int16)
        data = {"rows": np.array([3, 2]), "terms": terms, "hands": hands, "actor": np.array([0, 2])}
        # Batch in reverse: position 1's rows (3, 4), then position 0's (0, 1, 2)
        rows = np.array([3, 4, 0, 1, 2])
        truth = np.array([[0.004, 0.01], [0.003, 0.01], [0.01, 0.01], [0.001, 0.01], [0.03, 0.01]])
        # Position 1: candidates worth 0.004 and 0.003, no offer; position 0: 0.01 and 0.03 (its first partner for
        # candidate 1 gains too little)
        results = position_decisions(data, np.array([1, 0]), rows, {"truth": truth, "head": truth}, rng)
        self.assertEqual(set(results), {"head", "hand heuristic", "random"})
        self.assertEqual(results["head"], [(True, 0.0, False), (True, 0.0, True)])
        for name, decided in results.items():
            self.assertEqual([offer for _, _, offer in decided], [False, True], name)
        # A ranking that prefers position 0's candidate 0 loses the difference when only the best one is kept
        wrong = truth.copy()
        wrong[2:] = [[0.05, 0.01], [0.0, 0.0], [0.0, 0.0]]
        narrow = position_decisions(data, np.array([1, 0]), rows, {"truth": truth, "wrong": wrong}, rng, k=1)
        self.assertEqual(narrow["wrong"][0][:2], (True, 0.0))
        self.assertEqual(narrow["wrong"][1][0], False)
        self.assertAlmostEqual(narrow["wrong"][1][1], 0.02)
        # The bots' heuristic with all twos in hand: a lumber for an ore (candidate 0) completes a city, one for a grain
        # doesn't, so it keeps candidate 0 and loses the same
        self.assertFalse(narrow["hand heuristic"][1][0])
        self.assertAlmostEqual(narrow["hand heuristic"][1][1], 0.02)


if __name__ == "__main__":
    unittest.main()
