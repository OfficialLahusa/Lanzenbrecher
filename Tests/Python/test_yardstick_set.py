"""
Tests of DatasetProcessing/yardstick_set.py: precision sets from a self-play run and its target checks (one labelled by the
pooled deep searches, one by the games' results).

Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import csv
import json
import os
import shutil
import sys
import tempfile
import unittest

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
REPO = os.path.abspath(os.path.join(REPO, ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))

from yardstick_set import build, main  # noqa: E402

FEATURES = 5
GAME_HEADER = "game,seed,finished,winner,vp0,vp1,vp2,vp3,rounds,actions,positions,searched_moves,seconds,record_chunk,record_offset,record_length"
SAMPLE_HEADER = "game,position,action,round,actor,iterations,root_visits,q0,q1,q2,q3,chunk,row,visits"


def write_run(directory, games, samples, chunks, features=FEATURES):
    """A run directory the way SelfPlayCollector writes it (with a tiny feature layout unless given)."""
    os.makedirs(directory)
    with open(os.path.join(directory, "metadata.json"), "w") as file:
        json.dump({"model": {"feature_dim": features}}, file)
    with open(os.path.join(directory, "games.csv"), "w", newline="") as file:
        file.write(GAME_HEADER + "\n" + "".join(line + "\n" for line in games))
    with open(os.path.join(directory, "samples.csv"), "w", newline="") as file:
        file.write(SAMPLE_HEADER + "\n" + "".join(line + "\n" for line in samples))
    for chunk, rows in enumerate(chunks):
        np.asarray(rows, dtype="<f2").tofile(os.path.join(directory, f"states_c{chunk:04d}.f16"))


def check_line(game, action, decider, roots, iterations=20000):
    """One position of a target check's JSONL: the searches by name with their root values"""
    return json.dumps({"game": game, "action": action, "round": 1, "decider": decider,
                       "searches": {name: {"iterations": iterations, "root": root} for name, root in roots.items()}, "moves": 3})


def write_check(path, lines):
    with open(path, "w") as file:
        file.write("".join(line + "\n" for line in lines))


class YardstickSetTest(unittest.TestCase):
    def setUp(self):
        self.base = tempfile.mkdtemp()
        self.rows = np.arange(4 * FEATURES, dtype=np.float32).reshape(4, FEATURES)
        write_run(
            os.path.join(self.base, "run"),
            games=[
                # Game 7: player 2 wins
                "7,1001,1,2,3,5,10,5,30,400,2,150,12.0,0,0,100",
                # Game 8 was stopped without a result: its position is left out of both sets
                "8,1002,0,-1,4,4,4,4,90,3000,1,900,99.0,0,100,100",
                # Game 9: player 0 wins
                "9,1003,1,0,10,2,2,2,25,300,1,100,9.0,0,200,100",
            ],
            samples=[
                "7,0,10,3,1,800,810,0.1,0.2,0.6,0.1,0,0,0:500 1:300",
                "7,1,90,20,2,800,950,0.0,0.0,1.0,0.0,1,0,0:950",
                "8,0,50,10,0,800,800,0.25,0.25,0.25,0.25,0,1,0:800",
                "9,0,40,8,3,800,800,0.4,0.2,0.2,0.2,0,2,2:800",
            ],
            chunks=[self.rows[:3], self.rows[3:]],
        )
        self.run = os.path.join(self.base, "run")
        # Two checks of the same positions, each with a clean and a deep search (and a shallow one that is not pooled)
        self.first, self.second = os.path.join(self.base, "a.jsonl"), os.path.join(self.base, "b.jsonl")
        write_check(self.first, [
            check_line(9, 40, 3, {"shallow": [1, 0, 0, 0], "clean": [0.1, 0.2, 0.3, 0.4], "deep": [0.2, 0.2, 0.2, 0.4]}),
            check_line(7, 90, 2, {"shallow": [1, 0, 0, 0], "clean": [0.0, 0.1, 0.8, 0.1], "deep": [0.0, 0.0, 0.9, 0.1]}),
            check_line(7, 10, 1, {"shallow": [1, 0, 0, 0], "clean": [0.3, 0.3, 0.2, 0.2], "deep": [0.1, 0.5, 0.2, 0.2]}),
            check_line(8, 50, 0, {"shallow": [1, 0, 0, 0], "clean": [0.25] * 4, "deep": [0.25] * 4}),
        ])
        write_check(self.second, [
            check_line(7, 10, 1, {"clean": [0.3, 0.3, 0.2, 0.2], "deep": [0.3, 0.3, 0.2, 0.2]}),
            check_line(7, 90, 2, {"clean": [0.0, 0.1, 0.8, 0.1], "deep": [0.0, 0.0, 0.9, 0.1]}),
            check_line(8, 50, 0, {"clean": [0.25] * 4, "deep": [0.25] * 4}),
            check_line(9, 40, 3, {"clean": [0.1, 0.2, 0.3, 0.4], "deep": [0.2, 0.2, 0.2, 0.4]}),
        ])
        self.search, self.outcome = os.path.join(self.base, "search"), os.path.join(self.base, "outcome")

    def tearDown(self):
        shutil.rmtree(self.base)

    def load(self, directory, name):
        return np.load(os.path.join(directory, f"{name}.npy"))

    def test_the_positions_of_finished_games_get_their_rows_pooled_labels_and_results(self):
        self.assertEqual(3, build(self.run, [self.first, self.second], self.search, self.outcome, searches=("clean", "deep")))
        for directory in (self.search, self.outcome):
            # Sorted by game and action: (7, 10), (7, 90), (9, 40), whose rows are 0, 3 and 2
            np.testing.assert_array_equal(self.load(directory, "states"), np.stack([self.rows[0], self.rows[3], self.rows[2]]).astype(np.float16))
            np.testing.assert_array_equal(self.load(directory, "actors"), [1, 2, 3])
            np.testing.assert_array_equal(self.load(directory, "match_seeds"), [1001, 1001, 1003])
            np.testing.assert_array_equal(self.load(directory, "sibling_groups"), [-1, -1, -1])
            np.testing.assert_array_equal(self.load(directory, "chance_moves"), [False, False, False])
            with open(os.path.join(directory, "dataset_index.csv"), newline="") as file:
                names = [row["entry_name"] for row in csv.DictReader(file)]
            self.assertEqual(["g7_a10", "g7_a90", "g9_a40"], names)
        # The mean of the clean and deep roots over both checks, the shallow ones left out
        np.testing.assert_allclose(self.load(self.search, "win_rates"), [
            [0.25, 0.35, 0.2, 0.2],
            [0.0, 0.05, 0.85, 0.1],
            [0.15, 0.2, 0.25, 0.4],
        ], rtol=1e-6)
        # Four searches of 20000 iterations behind each search label, one game behind each result
        np.testing.assert_array_equal(self.load(self.search, "finished_playouts"), [80000] * 3)
        np.testing.assert_array_equal(self.load(self.outcome, "win_rates"), [[0, 0, 1, 0], [0, 0, 1, 0], [1, 0, 0, 0]])
        np.testing.assert_array_equal(self.load(self.outcome, "finished_playouts"), [1, 1, 1])

    def test_the_labels_are_scaled_to_sum_to_one(self):
        write_check(self.first, [
            check_line(7, 10, 1, {"deep": [0.2, 0.2, 0.2, 0.4]}),
            check_line(7, 90, 2, {"deep": [0.0, 0.0, 0.99, 0.0]}),
            check_line(8, 50, 0, {"deep": [0.25] * 4}),
            check_line(9, 40, 3, {"deep": [0.1, 0.2, 0.3, 0.41]}),
        ])
        build(self.run, [self.first], self.search, self.outcome, searches=("deep",))
        labels = self.load(self.search, "win_rates")
        np.testing.assert_allclose(labels.sum(axis=1), 1, rtol=1e-6)
        np.testing.assert_allclose(labels[1], [0, 0, 1, 0], rtol=1e-6)

    def test_roots_far_from_a_distribution_are_refused(self):
        write_check(self.first, [
            check_line(7, 10, 1, {"deep": [0.2, 0.2, 0.2, 0.2]}),
            check_line(7, 90, 2, {"deep": [0.0, 0.0, 1.0, 0.0]}),
            check_line(8, 50, 0, {"deep": [0.25] * 4}),
            check_line(9, 40, 3, {"deep": [0.1, 0.2, 0.3, 0.4]}),
        ])
        with self.assertRaisesRegex(ValueError, "sum"):
            build(self.run, [self.first], self.search, self.outcome, searches=("deep",))

    def test_a_missing_value_is_refused(self):
        write_check(self.first, [
            check_line(7, 10, 1, {"deep": [0.5, None, 0.25, 0.25]}),
            check_line(7, 90, 2, {"deep": [0.0, 0.0, 1.0, 0.0]}),
            check_line(8, 50, 0, {"deep": [0.25] * 4}),
            check_line(9, 40, 3, {"deep": [0.1, 0.2, 0.3, 0.4]}),
        ])
        with self.assertRaisesRegex(ValueError, "g7_a10"):
            build(self.run, [self.first], self.search, self.outcome, searches=("deep",))

    def test_a_decider_other_than_the_runs_is_refused(self):
        write_check(self.first, [
            check_line(7, 10, 2, {"deep": [0.25] * 4}),
            check_line(7, 90, 2, {"deep": [0.25] * 4}),
            check_line(8, 50, 0, {"deep": [0.25] * 4}),
            check_line(9, 40, 3, {"deep": [0.25] * 4}),
        ])
        with self.assertRaisesRegex(ValueError, "decider"):
            build(self.run, [self.first], self.search, self.outcome, searches=("deep",))

    def test_a_position_the_run_did_not_record_is_refused(self):
        write_check(self.first, [check_line(7, 11, 1, {"deep": [0.25] * 4})])
        with self.assertRaisesRegex(ValueError, "g7_a11"):
            build(self.run, [self.first], self.search, self.outcome, searches=("deep",))

    def test_checks_of_different_positions_are_refused(self):
        write_check(self.second, [check_line(7, 10, 1, {"clean": [0.25] * 4, "deep": [0.25] * 4})])
        with self.assertRaisesRegex(ValueError, "same positions"):
            build(self.run, [self.first, self.second], self.search, self.outcome, searches=("deep",))

    def test_a_search_a_check_lacks_is_refused(self):
        with self.assertRaisesRegex(ValueError, "noisy"):
            build(self.run, [self.first], self.search, self.outcome, searches=("deep", "noisy"))

    def test_evaluate_precision_reads_both_sets(self):
        from evaluate_precision import evaluate, kl_divergence, load_precision_set
        from state_to_vector import FEATURE_DIM

        # The same run with the real feature width, which evaluate_precision reads the victory points from
        wide = os.path.join(self.base, "wide")
        with open(os.path.join(self.run, "games.csv")) as file:
            games = file.read().splitlines()[1:]
        with open(os.path.join(self.run, "samples.csv")) as file:
            samples = file.read().splitlines()[1:]
        rows = np.zeros((4, FEATURE_DIM), dtype=np.float32)
        write_run(wide, games, samples, [rows[:3], rows[3:]], features=FEATURE_DIM)
        self.run = wide
        build(self.run, [self.first, self.second], self.search, self.outcome, searches=("clean", "deep"))
        search = load_precision_set(self.search, None)
        outcome = load_precision_set(self.outcome, None)
        self.assertEqual(3, len(search["win_rates"]))
        self.assertEqual(3, len(outcome["win_rates"]))
        # A model that predicts the search labels has KL 0 against them and the log loss of the winners against the results
        perfect = np.asarray(search["win_rates"])
        self.assertAlmostEqual(0.0, float(kl_divergence(search["win_rates"], perfect).mean()), places=6)
        expected = -np.mean(np.log([0.2, 0.85, 0.15]))
        self.assertAlmostEqual(expected, float(kl_divergence(outcome["win_rates"], perfect).mean()), places=5)
        result = evaluate(search, [("perfect", perfect), ("flat", np.full_like(perfect, 0.25))])
        self.assertEqual(0.0, result["perfect"]["kl"])

    def test_the_command_line_writes_both_sets_and_their_sources(self):
        self.assertEqual(0, main([self.run, "--check", self.first, "--check", self.second, "--searches", "clean,deep",
                                  "--search-out", self.search, "--outcome-out", self.outcome]))
        for directory, kind in ((self.search, "search"), (self.outcome, "outcome")):
            with open(os.path.join(directory, "yardstick.json")) as file:
                meta = json.load(file)
            self.assertEqual(kind, meta["labels"])
            self.assertEqual(3, meta["positions"])
            self.assertEqual(["clean", "deep"], meta["searches"])
            self.assertEqual(2, len(meta["checks"]))
            self.assertEqual(64, len(meta["checks"][0]["sha256"]))


if __name__ == "__main__":
    unittest.main()
