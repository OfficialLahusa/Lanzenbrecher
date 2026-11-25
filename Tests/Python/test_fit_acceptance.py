"""
The acceptance model's fit (DatasetProcessing/fit_acceptance.py) on the answers OpenSeat trade-answers writes: which rows
count (no forced rejections, no censored answers, a counteroffer is no acceptance), the features from the offerer's side,
the logistic fit recovering known weights, today's rule as a classifier with two fitted rates, and folds that keep each game
whole.

Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import csv
import os
import sys
import tempfile
import unittest

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))

from fit_acceptance import (FEATURES, RULE_MARGIN, features, fit_logistic, fit_rule, folds, load_answers, log_loss, predict_logistic,  # noqa: E402
                            predict_rule)

HEADER = ("file,game,n,offerer,responder,answer,forced,holds,give_lumber,give_brick,give_wool,give_grain,give_ore,"
          "get_lumber,get_brick,get_wool,get_grain,get_ore,offerer_before,offerer_after,responder_before,responder_after,"
          "offerer_public_vp,responder_public_vp").split(",")


def row(answer, forced=0, holds=1, give=(1, 0, 0, 0, 0), get=(0, 0, 0, 0, 1), offerer=(0.2, 0.25), responder=(0.3, 0.31),
        vp=(5, 4), game="g1", file="run/a.jsonl", n=10, responder_seat=1):
    after_o, after_r = ("", "") if not holds else (offerer[1], responder[1])
    return [file, game, n, 0, responder_seat, answer, forced, holds, *give, *get, offerer[0], after_o, responder[0], after_r, *vp]


def write(directory, name, rows):
    path = os.path.join(directory, name)
    with open(path, "w", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        writer.writerow(HEADER)
        writer.writerows(rows)
    return path


class FitAcceptanceTest(unittest.TestCase):
    def test_only_real_answers_count_and_a_counteroffer_is_no_acceptance(self):
        with tempfile.TemporaryDirectory() as directory:
            write(directory, "answers-x.csv", [row("accept"), row("reject"), row("counter"), row("reject", forced=1, holds=0),
                                               row("censored"), row("reject", holds=0)])
            data = load_answers([directory])
        self.assertEqual(data["accepted"].tolist(), [1, 0, 0])
        self.assertEqual(data["run"].tolist(), ["answers-x"] * 3)
        self.assertEqual(data["dropped"], {"forced": 1, "censored": 1, "without the cards": 1})

    def test_the_features_are_seen_from_the_offerer(self):
        with tempfile.TemporaryDirectory() as directory:
            # We give two ore for a brick: we gain 3 pp, the partner 1 pp, we show 7 points
            write(directory, "answers-x.csv", [row("accept", give=(0, 0, 0, 0, 2), get=(0, 1, 0, 0, 0), offerer=(0.30, 0.33),
                                                   responder=(0.20, 0.21), vp=(7, 3))])
            data = load_answers([directory])
        x = features(data)
        named = dict(zip(FEATURES, x[0]))
        self.assertAlmostEqual(named["partner gain"], 1.0, places=5)
        self.assertAlmostEqual(named["own gain"], 3.0, places=5)
        self.assertAlmostEqual(named["own gain above the partner's"], 2.0, places=5)
        self.assertAlmostEqual(named["own public points"], 7.0)
        self.assertEqual(named["shape 2:1"], 1.0)
        self.assertEqual(sum(v for k, v in named.items() if k.startswith("shape")), 1.0)
        self.assertEqual(named["bias"], 1.0)

    def test_the_logistic_fit_recovers_the_weights_it_was_drawn_from(self):
        rng = np.random.default_rng(0)
        x = np.column_stack([np.ones(20000), rng.normal(size=20000), rng.normal(size=20000)])
        weights = np.array([-1.0, 2.0, -0.5])
        y = (rng.random(20000) < 1 / (1 + np.exp(-x @ weights))).astype(np.float64)
        fitted = fit_logistic(x, y, l2=1e-6)
        np.testing.assert_allclose(fitted, weights, atol=0.08)
        p = predict_logistic(x, fitted)
        self.assertLess(log_loss(y, p), log_loss(y, np.full_like(p, y.mean())))

    def test_todays_rule_is_two_fitted_rates(self):
        partner_gain = np.array([0.01, 0.01, 0.01, 0.01, 0.0, 0.0, -0.01, RULE_MARGIN])
        y = np.array([1, 1, 1, 0, 0, 0, 1, 0], dtype=np.float64)
        rates = fit_rule(partner_gain, y)
        # Above the margin 3 of 4 accepted, at or below it 1 of 4 (smoothed by half a count each way)
        np.testing.assert_allclose(rates, [(1 + 0.5) / (4 + 1), (3 + 0.5) / (4 + 1)])
        np.testing.assert_allclose(predict_rule(partner_gain, rates), [0.7, 0.7, 0.7, 0.7, 0.3, 0.3, 0.3, 0.3])

    def test_folds_keep_each_game_whole(self):
        games = np.array(["a/1", "a/1", "a/2", "b/1", "b/1", "b/1", "c/7", "c/8", "c/9", "d/1"])
        assignment = folds(games, 3, seed=1)
        for game in np.unique(games):
            self.assertEqual(len(set(assignment[games == game])), 1, game)
        self.assertEqual(set(assignment), {0, 1, 2})

    def test_the_log_loss_is_the_mean_negative_log_likelihood(self):
        self.assertAlmostEqual(log_loss(np.array([1.0, 0.0]), np.array([0.8, 0.4])), -(np.log(0.8) + np.log(0.6)) / 2)


if __name__ == "__main__":
    unittest.main()
