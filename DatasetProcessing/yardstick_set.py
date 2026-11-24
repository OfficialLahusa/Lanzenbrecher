"""
Precision sets from strong play: the positions of a self-play run, labelled two ways for evaluate_precision.py.

- search labels: the pooled root values of deep searches of each position (target checks, SelfPlayCollector
  target-check, every check holding the same positions), scaled to sum to 1
- outcome labels: the result of the position's game, one-hot on the winner

Both sets hold the same positions (those of finished games, sorted by game and action) in the layout of a prepared
precision set: states.npy, win_rates.npy, actors.npy, match_seeds.npy (the game's seed, so evaluate_precision pairs by
game), sibling_groups.npy (all -1: no sibling groups), chance_moves.npy, finished_playouts.npy (the iterations behind a
search label, 1 behind a result, so evaluate_precision's noise floor reads about 0) and dataset_index.csv, next to
yardstick.json with the sources.

The search labels are the searching net's own deep values, so they favor nets close to it; the outcome labels are
unbiased but carry the luck of the dice.

Usage: python yardstick_set.py RUN_DIR --check FILE.jsonl [--check FILE.jsonl ...] [--searches clean,deep]
                               --search-out DIR --outcome-out DIR
"""

import argparse
import csv
import hashlib
import json
import os
import sys
from typing import Dict, List, Sequence, Tuple

import numpy as np

from playout_results import PLAYER_COUNT
from selfplay_to_dataset import read_run

# How far the pooled root values may sum from 1 before they count as broken rather than rounded
SUM_TOLERANCE = 0.02


def name_of(key: Tuple[int, int]) -> str:
    return f"g{key[0]}_a{key[1]}"


def read_checks(paths: Sequence[str], searches: Sequence[str]) -> Dict[Tuple[int, int], Tuple[int, np.ndarray, int]]:
    """Per position (game, action): the decider, the mean root values of the named searches over all checks, and the
    iterations behind them. Every check must hold the same positions with the same decider."""
    pooled: Dict[Tuple[int, int], Tuple[int, List[np.ndarray], int]] = {}
    for number, path in enumerate(paths):
        found: Dict[Tuple[int, int], Tuple[int, np.ndarray, int]] = {}
        with open(path, encoding="utf-8") as file:
            for line in file:
                if not line.strip():
                    continue
                record = json.loads(line)
                key = (int(record["game"]), int(record["action"]))
                roots, iterations = [], 0
                for name in searches:
                    search = record["searches"].get(name)
                    if search is None:
                        raise ValueError(f"{path}: {name_of(key)} has no search \"{name}\"")
                    # A player without a value is null in the file
                    roots.append([np.nan if value is None else float(value) for value in search["root"]])
                    iterations += int(search["iterations"])
                found[key] = (int(record["decider"]), np.array(roots, dtype=np.float64), iterations)
        if number == 0:
            pooled = {key: (decider, [roots], iterations) for key, (decider, roots, iterations) in found.items()}
            continue
        if set(found) != set(pooled):
            raise ValueError(f"{path} doesn't hold the same positions as {paths[0]}")
        for key, (decider, roots, iterations) in found.items():
            if decider != pooled[key][0]:
                raise ValueError(f"{path}: {name_of(key)} has decider {decider}, {paths[0]} has {pooled[key][0]}")
            pooled[key][1].append(roots)
            pooled[key] = (decider, pooled[key][1], pooled[key][2] + iterations)
    return {key: (decider, np.concatenate(roots).mean(axis=0), iterations) for key, (decider, roots, iterations) in pooled.items()}


def file_sha256(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as file:
        for block in iter(lambda: file.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def write_set(directory: str, arrays: Dict[str, np.ndarray], names: List[str], meta: dict):
    os.makedirs(directory, exist_ok=True)
    for name, array in arrays.items():
        np.save(os.path.join(directory, f"{name}.npy"), array)
    with open(os.path.join(directory, "dataset_index.csv"), "w", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["entry_idx", "group_idx", "subdir_name", "entry_name"])
        for index, name in enumerate(names):
            writer.writerow([index, -1, "", name])
    with open(os.path.join(directory, "yardstick.json"), "w", encoding="utf-8") as file:
        json.dump(meta, file, indent=2)


def build(run_dir: str, checks: Sequence[str], search_out: str, outcome_out: str, searches: Sequence[str] = ("clean", "deep")) -> int:
    """Writes the search-labelled and the outcome-labelled set; returns the number of positions"""
    feature_dim, arrays, _ = read_run(run_dir)
    # (game, action) of every line of samples.csv, and the kept lines (finished games) by position
    with open(os.path.join(run_dir, "samples.csv"), newline="") as file:
        keys = [(int(sample["game"]), int(sample["action"])) for sample in csv.DictReader(file)]
    recorded = set(keys)
    kept = {keys[line]: index for index, line in enumerate(arrays["line"])}

    labels = read_checks(checks, searches)
    selected, unfinished = [], 0
    for key in sorted(labels):
        if key not in recorded:
            raise ValueError(f"{name_of(key)} is not a position the run recorded")
        if key not in kept:
            # A game without a result: no outcome label, so neither set takes it
            unfinished += 1
            continue
        index = kept[key]
        decider, root, iterations = labels[key]
        if decider != arrays["actor"][index]:
            raise ValueError(f"{name_of(key)}: the checks' decider is {decider}, the run recorded {arrays['actor'][index]}")
        if np.isnan(root).any():
            raise ValueError(f"{name_of(key)}: a search has no value for every player")
        total = float(root.sum())
        if abs(total - 1) > SUM_TOLERANCE:
            raise ValueError(f"{name_of(key)}: the root values sum to {total:.3f}, not 1")
        selected.append((key, index, root / total, iterations))
    if not selected:
        raise ValueError("No checked position belongs to a finished game of the run.")

    rows = np.array([index for _, index, _, _ in selected])
    # The feature rows, chunk by chunk
    states = np.empty((len(rows), feature_dim), dtype=np.float16)
    chunks, chunk_rows = arrays["chunk"][rows], arrays["row"][rows]
    for chunk in np.unique(chunks):
        data = np.memmap(os.path.join(run_dir, f"states_c{chunk:04d}.f16"), dtype="<f2", mode="r").reshape(-1, feature_dim)
        at = np.flatnonzero(chunks == chunk)
        states[at] = data[chunk_rows[at]]

    n = len(rows)
    common = {
        "states": states,
        "actors": arrays["actor"][rows].astype(np.int8),
        "match_seeds": arrays["seed"][rows].astype(np.uint64),
        "sibling_groups": np.full(n, -1, dtype=np.int64),
        "chance_moves": np.zeros(n, dtype=bool),
    }
    names = [name_of(key) for key, _, _, _ in selected]
    sources = {"run": os.path.abspath(run_dir), "searches": list(searches), "positions": n, "unfinished_left_out": unfinished,
               "checks": [{"path": os.path.abspath(path), "sha256": file_sha256(path)} for path in checks]}

    search_labels = np.array([root for _, _, root, _ in selected], dtype=np.float32)
    write_set(search_out, {**common, "win_rates": search_labels,
                           "finished_playouts": np.array([iterations for _, _, _, iterations in selected], dtype=np.int32)},
              names, {"labels": "search", **sources})
    outcome_labels = np.eye(PLAYER_COUNT, dtype=np.float32)[arrays["winner"][rows].astype(np.int64)]
    write_set(outcome_out, {**common, "win_rates": outcome_labels, "finished_playouts": np.ones(n, dtype=np.int32)},
              names, {"labels": "outcome", **sources})
    print(f"{n} positions ({unfinished} of unfinished games left out), search labels from {len(checks)} checks x {len(searches)} searches")
    return n


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Precision sets from a self-play run and its target checks.")
    parser.add_argument("run", help="the self-play run directory the checks drew their positions from")
    parser.add_argument("--check", action="append", required=True, help="a target check's JSONL (repeatable, same positions)")
    parser.add_argument("--searches", default="clean,deep", help="the checks' searches to pool, comma-separated")
    parser.add_argument("--search-out", required=True)
    parser.add_argument("--outcome-out", required=True)
    args = parser.parse_args(argv)
    build(args.run, args.check, args.search_out, args.outcome_out, tuple(args.searches.split(",")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
