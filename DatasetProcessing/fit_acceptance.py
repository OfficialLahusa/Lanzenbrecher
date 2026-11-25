"""
The acceptance model of trade offers (TODO.md "Annahme als Wahrscheinlichkeit statt Regel") against today's rule, on the
answers to our offers in recorded games (OpenSeat trade-answers: one CSV per run, one row per offer and addressee).

Today's rule (TradeOffers, PartnerFairness 0): a partner accepts any trade that raises its utility by more than the
answer margin. As a classifier it gets two fitted rates, one where the rule says yes and one where it says no. The model:
q = sigmoid(b + w1 partner gain + w2 own gain - w3 max(0, own gain - partner gain) + w4 own public points + b shape), all
from the offerer's side (own = ours), gains in percentage points of utility by our net, b shape per numbers of cards given
and asked for. Both against the base rate, by log-loss on held-out games (k folds, each game whole in one fold).

Counted: acceptances (1) against rejections and counteroffers (0); left out: rejections forced by missing cards, answers
censored by an earlier acceptance, and rows where the addressee lacks the cards.

Usage: python fit_acceptance.py CSV_OR_DIR [...] [--out RESULT.json] [--folds 5] [--only SUBSTRING]
"""

import argparse
import csv
import glob
import json
import os
import sys

import numpy as np

# TradeDecisions.ValueMargin: the gain a partner needs under today's rule
RULE_MARGIN = 0.002
SHAPES = [(a, b) for a in (1, 2, 3) for b in (1, 2, 3)]
FEATURES = ["bias", "partner gain", "own gain", "own gain above the partner's", "own public points"] + [f"shape {a}:{b}" for a, b in SHAPES]


def load_answers(paths, only=None):
    """The counted rows of every CSV (files, or folders of answers-*.csv) as arrays, each row's run (the file's name),
    its game (run and game) and how many rows were left out and why"""
    files = []
    for path in paths:
        files += sorted(glob.glob(os.path.join(path, "answers-*.csv"))) if os.path.isdir(path) else [path]
    if only:
        files = [f for f in files if only in os.path.basename(f)]
    columns = {key: [] for key in ("run", "game", "accepted", "given", "asked", "offerer_before", "offerer_after", "responder_before",
                                   "responder_after", "offerer_public_vp")}
    dropped = {"forced": 0, "censored": 0, "without the cards": 0}
    for path in files:
        run = os.path.splitext(os.path.basename(path))[0]
        with open(path, newline="", encoding="utf-8") as file:
            for r in csv.DictReader(file):
                if r["forced"] == "1":
                    dropped["forced"] += 1
                    continue
                if r["answer"] == "censored":
                    dropped["censored"] += 1
                    continue
                if r["holds"] != "1" or r["responder_after"] == "":
                    dropped["without the cards"] += 1
                    continue
                columns["run"].append(run)
                columns["game"].append(f"{run}/{r['file']}/{r['game']}")
                columns["accepted"].append(1 if r["answer"] == "accept" else 0)
                columns["given"].append(sum(int(r[f"give_{k}"]) for k in ("lumber", "brick", "wool", "grain", "ore")))
                columns["asked"].append(sum(int(r[f"get_{k}"]) for k in ("lumber", "brick", "wool", "grain", "ore")))
                for key in ("offerer_before", "offerer_after", "responder_before", "responder_after"):
                    columns[key].append(float(r[key]))
                columns["offerer_public_vp"].append(int(r["offerer_public_vp"]))
    data = {key: np.array(values) for key, values in columns.items()}
    data["dropped"] = dropped
    return data


def gains(data):
    """The partner's and our gain in utility units"""
    return data["responder_after"] - data["responder_before"], data["offerer_after"] - data["offerer_before"]


def features(data):
    """The model's inputs per row in the order of FEATURES (gains in percentage points)"""
    partner, own = (100 * g for g in gains(data))
    shapes = np.stack([(data["given"] == a) & (data["asked"] == b) for a, b in SHAPES], axis=1).astype(np.float64)
    return np.column_stack([np.ones(len(partner)), partner, own, np.maximum(0, own - partner), data["offerer_public_vp"].astype(np.float64), shapes])


def fit_logistic(x, y, l2=1e-3, iterations=50):
    """Logistic regression by Newton's method with an L2 penalty (not on the first column, the bias)"""
    w = np.zeros(x.shape[1])
    penalty = np.full(x.shape[1], l2)
    penalty[0] = 0
    for _ in range(iterations):
        p = 1 / (1 + np.exp(-np.clip(x @ w, -30, 30)))
        gradient = x.T @ (p - y) + penalty * w
        hessian = (x * (p * (1 - p))[:, None]).T @ x + np.diag(penalty + 1e-9)
        step = np.linalg.solve(hessian, gradient)
        w -= step
        if np.abs(step).max() < 1e-8:
            break
    return w


def predict_logistic(x, w):
    return 1 / (1 + np.exp(-np.clip(x @ w, -30, 30)))


def fit_rule(partner_gain, y):
    """Today's rule as a classifier: the acceptance rate where it says no and where it says yes (smoothed by half a count)"""
    yes = partner_gain > RULE_MARGIN
    return np.array([(y[~yes].sum() + 0.5) / ((~yes).sum() + 1), (y[yes].sum() + 0.5) / (yes.sum() + 1)])


def predict_rule(partner_gain, rates):
    return np.where(partner_gain > RULE_MARGIN, rates[1], rates[0])


def folds(games, k, seed=0):
    """A fold per row, each game whole in one fold"""
    names = np.unique(games)
    order = np.random.default_rng(seed).permutation(len(names))
    fold_of = {names[i]: rank % k for rank, i in enumerate(order)}
    return np.array([fold_of[g] for g in games])


def log_loss(y, p):
    p = np.clip(p, 1e-12, 1 - 1e-12)
    return float(-np.mean(y * np.log(p) + (1 - y) * np.log(1 - p)))


def evaluate(data, k):
    """Held-out log-loss and accuracy of the base rate, today's rule and the model (with and without parts)"""
    y = data["accepted"].astype(np.float64)
    x = features(data)
    partner, _ = gains(data)
    fold = folds(data["game"], k)
    columns = {"model": list(range(len(FEATURES))),
               "model, gains only": [0, 1, 2],
               "model, without shapes": [0, 1, 2, 3, 4]}
    predictions = {name: np.zeros(len(y)) for name in ("base rate", "today's rule", *columns)}
    for f in range(k):
        train, test = fold != f, fold == f
        predictions["base rate"][test] = y[train].mean()
        predictions["today's rule"][test] = predict_rule(partner[test], fit_rule(partner[train], y[train]))
        for name, cols in columns.items():
            predictions[name][test] = predict_logistic(x[test][:, cols], fit_logistic(x[train][:, cols], y[train]))
    return {name: {"log_loss": log_loss(y, p), "accuracy": float(np.mean((p > 0.5) == (y > 0.5)))} for name, p in predictions.items()}


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.strip().splitlines()[0])
    parser.add_argument("paths", nargs="+")
    parser.add_argument("--out", default=None)
    parser.add_argument("--folds", type=int, default=5)
    args = parser.parse_args(argv)

    report = {}
    for label, only in (("all runs", None), ("runs built from a6789d8 (fewer late answers)", "a6789d8")):
        data = load_answers(args.paths, only)
        y = data["accepted"]
        partner, own = gains(data)
        rule = partner > RULE_MARGIN
        print(f"\n{label}: {len(y)} answers in {len(np.unique(data['game']))} games, {y.mean():.3f} accepted; left out: {data['dropped']}")
        print(f"  today's rule says yes for {rule.mean():.3f} of them; accepted where it says yes {y[rule].mean():.3f}, where it says no {y[~rule].mean():.3f}")
        bins = [-1, -0.01, 0, RULE_MARGIN, 0.01, 0.02, 0.05, 1]
        print("  acceptance by the partner's gain (utility): " + ", ".join(
            f"({lo:+.3f}, {hi:+.3f}] {y[(partner > lo) & (partner <= hi)].mean():.3f} of {((partner > lo) & (partner <= hi)).sum()}"
            for lo, hi in zip(bins[:-1], bins[1:]) if ((partner > lo) & (partner <= hi)).any()))
        scores = evaluate(data, args.folds)
        for name, s in scores.items():
            print(f"  {name:<24} held-out log-loss {s['log_loss']:.4f}, accuracy {s['accuracy']:.3f}")
        weights = fit_logistic(features(data), y.astype(np.float64))
        print("  weights on all rows: " + ", ".join(f"{n} {w:+.3f}" for n, w in zip(FEATURES, weights)))
        report[label] = {"answers": int(len(y)), "games": int(len(np.unique(data["game"]))), "accepted": float(y.mean()),
                         "dropped": data["dropped"], "rule_yes": float(rule.mean()), "accepted_rule_yes": float(y[rule].mean()),
                         "accepted_rule_no": float(y[~rule].mean()), "scores": scores, "weights": dict(zip(FEATURES, map(float, weights)))}
    if args.out:
        with open(args.out, "w", encoding="utf-8") as file:
            json.dump(report, file, indent=2)
    return 0


if __name__ == "__main__":
    sys.exit(main())
