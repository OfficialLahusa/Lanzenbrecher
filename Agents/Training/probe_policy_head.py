"""
Probe of the policy readout (TODO.md "Policy pro Ort"): on the frozen trunk of a trained v2.1 net, train a fresh copy of
today's token readout (the control) and the per-location head (location_policy.py) on the same self-play data, then
compare their held-out KL to the policy targets per kind of decision (the move type of each row's most visited move),
with the net's own trained head as a reference. Value, trunk and encoders stay untouched, so the probe only asks what
each readout can take from the same features.

Usage: python probe_policy_head.py --ckpt CHECKPOINT --data DIR [--data DIR ...] --out DIR [--epochs 4]
       [--epoch-samples 2000000] [--batch-size 1024] [--lr 1e-3] [--policy-temperature 2] [--num-workers 8]
Training rows: every source's idx_train in equal shares; held out: every source's idx_val (whole games).
"""

import argparse
import json
import os
import sys
import time

import numpy as np
import torch
import torch.nn.functional as F
from torch.utils.data import DataLoader, Subset

import runlog
from location_policy import LocationPolicyHead, TokenPolicyHead
from state_value_net import StateValueModule
from train import MixedDataset, MixSampler, StateDataset, keep_batch, read_policy_layout

MOVE_TYPE_NAMES = ["EndTurn", "Roll", "BuyDevelopmentCard", "Knight", "RoadBuilding", "Road", "Settlement", "City",
                   "FirstInitialSettlement", "SecondInitialSettlement", "FirstInitialRoad", "SecondInitialRoad", "Robber",
                   "Monopoly", "YearOfPlenty", "FourToOneTrade", "ThreeToOneTrade", "TwoToOneTrade", "Discard"]


def padded_logits(moves, batch):
    """The moves' logits in the padded [rows, width] matrix of the targets, -inf where no move is"""
    mask = batch["policy_mask"]
    logits = torch.full(mask.shape, float("-inf"), device=moves.device, dtype=moves.dtype)
    logits = logits.index_put((batch["policy_rows"], batch["policy_slots"]), moves)
    return logits.masked_fill(~mask, float("-inf"))


def row_kl(moves, batch):
    """Per row the KL from the targets to the softmax of the moves' logits (cross-entropy minus the targets' entropy),
    0 for rows without moves, and which rows have moves"""
    mask, targets = batch["policy_mask"], batch["policy_targets"].float()
    logits = padded_logits(moves.float(), batch)
    has_moves = mask.any(dim=1)
    log_probs = torch.where(mask, F.log_softmax(logits.masked_fill(~has_moves[:, None], 0.0), dim=-1), torch.zeros_like(logits))
    log_targets = torch.where(targets > 0, torch.log(targets.clamp(min=1e-30)), torch.zeros_like(targets))
    kl = (targets * (log_targets - log_probs)).sum(dim=-1)
    return torch.where(has_moves, kl, torch.zeros_like(kl)), has_moves


def row_kinds(batch):
    """Per row the move type of its most visited move (-1 for rows without moves)"""
    mask, targets = batch["policy_mask"], batch["policy_targets"].float()
    top = targets.masked_fill(~mask, -1.0).argmax(dim=1)
    kinds = torch.full((mask.shape[0],), -1, dtype=torch.long, device=mask.device)
    rows, slots = batch["policy_rows"], batch["policy_slots"]
    is_top = slots == top[rows]
    kinds[rows[is_top]] = batch["policy_tokens"][is_top, 0]
    return torch.where(mask.any(dim=1), kinds, torch.full_like(kinds, -1))


def to_device(batch, device):
    return {key: value.to(device, non_blocking=True) if torch.is_tensor(value) else value for key, value in batch.items()}


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.strip().splitlines()[0])
    parser.add_argument("--ckpt", required=True, help="checkpoint of a v2.1 net with a policy head (the frozen trunk and the reference)")
    parser.add_argument("--data", action="append", required=True, help="prepared self-play directory with policy targets (repeatable)")
    parser.add_argument("--out", required=True)
    parser.add_argument("--epochs", type=int, default=4)
    parser.add_argument("--epoch-samples", type=int, default=2_000_000)
    parser.add_argument("--batch-size", type=int, default=1024)
    parser.add_argument("--lr", type=float, default=1e-3)
    parser.add_argument("--hidden", type=int, default=64, help="hidden width of the place scorers")
    parser.add_argument("--policy-temperature", type=float, default=2.0)
    parser.add_argument("--num-workers", type=int, default=8)
    parser.add_argument("--max-val-rows", type=int, default=200_000)
    parser.add_argument("--seed", type=int, default=0)
    args = parser.parse_args(argv)
    os.makedirs(args.out, exist_ok=True)
    torch.manual_seed(args.seed)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

    with runlog.begin("other", name=f"policy-probe-{os.path.basename(os.path.normpath(args.out))}",
                      inputs={"ckpt": args.ckpt, "data": args.data}, outputs={"out": args.out}) as run:
        module = StateValueModule.load_from_checkpoint(args.ckpt, map_location="cpu", weights_only=True)
        net = module.model.to(device).eval()
        for parameter in net.parameters():
            parameter.requires_grad_(False)
        if net.policy_query is None or not hasattr(net, "policy_parts"):
            raise SystemExit("the checkpoint needs a v2.1 net (--structured) with a policy head")
        layout = read_policy_layout(args.data[0])
        types, vocabulary = layout["move_types"][1], layout["vocabulary"][1]
        features = net.policy_query.in_features
        widths = (net.tile[-1].out_features, net.intersection[-1].out_features, net.edge[-1].out_features, net.player[-1].out_features)

        datasets = [StateDataset(os.path.join(d, "states.npy"), os.path.join(d, "win_rates.npy"), d, policy_temperature=args.policy_temperature)
                    for d in args.data]
        mixed = MixedDataset(datasets)
        train_indices = [np.load(os.path.join(d, "idx_train.npy")) + offset for d, offset in zip(args.data, mixed.offsets)]
        val_indices = np.concatenate([np.load(os.path.join(d, "idx_val.npy")) + offset for d, offset in zip(args.data, mixed.offsets)])
        if len(val_indices) > args.max_val_rows:
            val_indices = np.sort(np.random.default_rng(args.seed).choice(val_indices, args.max_val_rows, replace=False))
        sampler = MixSampler(train_indices, [1.0] * len(args.data), args.epoch_samples)
        loader_args = dict(batch_size=args.batch_size, num_workers=args.num_workers, pin_memory=True, persistent_workers=args.num_workers > 0,
                           collate_fn=keep_batch)
        train_loader = DataLoader(mixed, sampler=sampler, **loader_args)
        val_loader = DataLoader(Subset(mixed, val_indices), shuffle=False, **loader_args)

        heads = {"token": TokenPolicyHead(features, types, vocabulary, net.policy_dim).to(device),
                 "location": LocationPolicyHead(layout, features, types, vocabulary, widths, dim=net.policy_dim, hidden=args.hidden).to(device),
                 "hybrid": LocationPolicyHead(layout, features, types, vocabulary, widths, dim=net.policy_dim, hidden=args.hidden,
                                              residual=True).to(device)}
        optimizers = {name: torch.optim.AdamW(head.parameters(), lr=args.lr, weight_decay=1e-4) for name, head in heads.items()}
        print(f"{len(train_indices)} sources, {sum(len(i) for i in train_indices)} training and {len(val_indices)} held-out rows, "
              f"heads: token {sum(p.numel() for p in heads['token'].parameters())} and location "
              f"{sum(p.numel() for p in heads['location'].parameters())} weights", flush=True)

        def parts_of(batch):
            with torch.no_grad(), torch.autocast(device.type, dtype=torch.bfloat16, enabled=device.type == "cuda"):
                parts = net.policy_parts(batch["x"].float())
            return {key: value.float() if value.is_floating_point() else value for key, value in parts.items()}

        def evaluate():
            totals = {name: np.zeros(len(MOVE_TYPE_NAMES) + 1) for name in ("own", *heads)}
            counts = np.zeros(len(MOVE_TYPE_NAMES) + 1)
            for head in heads.values():
                head.eval()
            with torch.no_grad():
                for batch in val_loader:
                    batch = to_device(batch, device)
                    if batch["policy_mask"].shape[1] == 0:
                        continue
                    parts = parts_of(batch)
                    kinds = row_kinds(batch)
                    has = kinds >= 0
                    kind_index = kinds[has].cpu().numpy()
                    np.add.at(counts, kind_index, 1)
                    counts[-1] += int(has.sum())
                    query = net.policy_query(parts["features"]).view(-1, net.policy_types, net.policy_dim)
                    own = net.policy_logits(query, batch["policy_rows"], batch["policy_tokens"], batch["policy_weights"].float())
                    for name, moves in (("own", own), *((n, h(parts, batch["policy_rows"], batch["policy_tokens"], batch["policy_weights"].float()))
                                                        for n, h in heads.items())):
                        kl, _ = row_kl(moves, batch)
                        values = kl[has].cpu().numpy()
                        np.add.at(totals[name], kind_index, values)
                        totals[name][-1] += values.sum()
            for head in heads.values():
                head.train()
            return {name: {label: float(total[i] / counts[i]) for i, label in enumerate(MOVE_TYPE_NAMES + ["all"]) if counts[i]}
                    for name, total in totals.items()}, {label: int(counts[i]) for i, label in enumerate(MOVE_TYPE_NAMES + ["all"]) if counts[i]}

        history = []
        for epoch in range(args.epochs):
            started, steps, running = time.time(), 0, {name: 0.0 for name in heads}
            for batch in train_loader:
                batch = to_device(batch, device)
                if batch["policy_mask"].shape[1] == 0:
                    continue
                parts = parts_of(batch)
                for name, head in heads.items():
                    moves = head(parts, batch["policy_rows"], batch["policy_tokens"], batch["policy_weights"].float())
                    kl, has = row_kl(moves, batch)
                    loss = kl.sum() / has.sum().clamp(min=1)
                    optimizers[name].zero_grad(set_to_none=True)
                    loss.backward()
                    optimizers[name].step()
                    running[name] += loss.item()
                steps += 1
            scores, counts = evaluate()
            history.append({"epoch": epoch + 1, "train": {name: total / max(steps, 1) for name, total in running.items()}, "val": scores})
            print(f"epoch {epoch + 1}: {steps} steps in {time.time() - started:.0f} s, train KL "
                  + ", ".join(f"{name} {total / max(steps, 1):.4f}" for name, total in running.items())
                  + ", held-out KL " + ", ".join(f"{name} {s['all']:.4f}" for name, s in scores.items()), flush=True)

        # Per kind of decision: rows, the net's own head, the control, then each new head with its change against the control
        others = [name for name in heads if name != "token"]
        print(f"\n{'decision (top move)':<26}{'rows':>9}{'own':>9}{'token':>9}" + "".join(f"{name:>10}{'change':>9}" for name in others))
        for label, count in sorted(counts.items(), key=lambda item: -item[1]):
            token = scores["token"][label]
            print(f"{label:<26}{count:>9}{scores['own'][label]:>9.4f}{token:>9.4f}"
                  + "".join(f"{scores[name][label]:>10.4f}{100 * (scores[name][label] - token) / token:>8.1f}%" for name in others))
        for name, head in heads.items():
            torch.save(head.state_dict(), os.path.join(args.out, f"{name}_head.pt"))
        with open(os.path.join(args.out, "probe.json"), "w", encoding="utf-8") as file:
            json.dump({"args": vars(args), "counts": counts, "history": history}, file, indent=2)
        run.result(held_out_kl={name: round(s["all"], 5) for name, s in scores.items()},
                   robber={name: round(s.get("Robber", float("nan")), 5) for name, s in scores.items()},
                   initial_settlements={name: round(np.mean([s.get(k, np.nan) for k in ("FirstInitialSettlement", "SecondInitialSettlement")]), 5)
                                        for name, s in scores.items()})
    return 0


if __name__ == "__main__":
    sys.exit(main())
