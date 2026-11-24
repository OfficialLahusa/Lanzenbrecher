"""
Probe of a trade evaluation head (TODO.md "Trade-Eval-Head"): on the frozen trunk of a trained v2.1 net, learn the net's
own judgement of trades between players, so an agent could rank all its candidate offers with a small head instead of
one full net run per candidate and partner. The data comes from SelfPlayCollector trade-targets: recorded positions of a
self-play run with every trade an agent looks at (up to three cards for three), every partner who holds the asked
cards and the net's utilities before and after each trade.

The head reads per row 28 numbers (cards given and asked for, both hands after the trade, what each of the two still
lacks for a road, a settlement, a city and a development card), and per position the trunk's features and the codes of
offerer and partner, which a real agent computes once per position: 28 -> 256 -> 256 -> 4, about 74k multiply-adds per
row against about 14M for a net run. It predicts the change of every player's utility (offerer, partner, then the two
others in seat order after the offerer). A second head sees the 28 numbers alone, to show what the trunk adds.

Passed (TODO.md) if on the held-out positions where an offer is worth making (best worth above TradeOffers' margin) the
best candidate lies among the head's 16 best in at least 95 % of them and less than 0.001 utility is lost on average:
TradeOffers judges the 16 best of the first world in every world, so a candidate the head drops is never offered. A
candidate is worth what TradeOffers.ExpectedGains gives it in one world: the offerer's best gain among the partners who
gain more than the answer margin, if that gain beats the margin too, else 0. For comparison the hand heuristic of the
bots without a net (TradeDecisions.HandValue) and a random order, both over the candidates someone could take (the
data has no rows for the others, which are worth 0 anyway).

Usage: python probe_trade_head.py --ckpt CHECKPOINT --data DIR --out DIR [--epochs 6] [--positions-per-batch 64]
       [--lr 1e-3] [--hidden 256] [--val-share 0.1] [--seed 0]
Held out: whole games (a share of the games in the data).
"""

import argparse
import csv
import json
import os
import sys
import time

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "DatasetProcessing"))

# Resources in the order of the C# side (CardTypeExtensions.ResourceTypes): lumber, brick, wool, grain, ore. Costs of a
# road, a settlement, a city and a development card, and the weights of TradeDecisions.HandValue
COSTS = np.array([[1, 1, 0, 0, 0], [1, 1, 1, 1, 0], [0, 0, 0, 2, 3], [0, 0, 1, 1, 1]], dtype=np.float32)
HAND_WEIGHTS = np.array([1.0, 3.0, 3.0, 1.5], dtype=np.float32)
# TradeDecisions.ValueMargin (an answer and a pick), TradeOffers.Margin (an offer), TradeOffers.Prune
VALUE_MARGIN, OFFER_MARGIN, PRUNE = 0.002, 0.005, 16
NUMBERS = 28


def load_trade_targets(directory):
    """The output of SelfPlayCollector trade-targets as arrays, with each row's position"""
    with open(os.path.join(directory, "metadata.json"), encoding="utf-8") as file:
        metadata = json.load(file)
    with open(os.path.join(directory, "positions.csv"), newline="", encoding="utf-8") as file:
        lines = list(csv.DictReader(file))
    columns = {key: np.array([int(line[key]) for line in lines], dtype=np.int64) for key in ("game", "action", "round", "actor", "first_row", "rows")}
    count, dim = len(lines), metadata["feature_dim"]
    rows = columns["rows"]
    if not np.array_equal(columns["first_row"], np.concatenate([[0], np.cumsum(rows)[:-1]]) if count else rows):
        raise ValueError("first_row doesn't add up the rows of the positions before")
    data = dict(columns,
                features=np.fromfile(os.path.join(directory, "features.f32"), dtype="<f4").reshape(count, dim),
                hands=np.fromfile(os.path.join(directory, "hands.u8"), dtype=np.uint8).reshape(count, 4, 5),
                base=np.fromfile(os.path.join(directory, "base_values.f32"), dtype="<f4").reshape(count, 4),
                terms=np.fromfile(os.path.join(directory, "terms.i16"), dtype="<i2").reshape(-1, 12),
                after=np.fromfile(os.path.join(directory, "after_values.f32"), dtype="<f4").reshape(-1, 4),
                metadata=metadata)
    if len(data["terms"]) != rows.sum() or len(data["after"]) != rows.sum():
        raise ValueError("the rows don't match positions.csv")
    data["position"] = np.repeat(np.arange(count), rows)
    return data


def roles(actor, partner):
    """Per row the seats in the head's order: offerer, partner, then the two others in seat order after the offerer"""
    actor, partner = np.asarray(actor), np.asarray(partner)
    seats = (actor[:, None] + np.arange(1, 4)[None, :]) % 4
    others = seats[seats != partner[:, None]].reshape(-1, 2)
    return np.concatenate([actor[:, None], partner[:, None], others], axis=1)


def trade_numbers(give, get, offerer_hand, partner_hand):
    """The head's 28 numbers per row (torch, any device): cards given, cards asked for, the offerer's and the partner's
    hand after the trade, and for each of the two the cards still missing for a road, a settlement, a city and a
    development card"""
    costs = torch.as_tensor(COSTS, device=give.device)
    offerer_after = offerer_hand - give + get
    partner_after = partner_hand + give - get

    def lacks(hand):
        return (costs[None, :, :] - hand[:, None, :]).clamp(min=0).sum(dim=-1)

    return torch.cat([give, get, offerer_after, partner_after, lacks(offerer_after), lacks(partner_after)], dim=1)


def hand_value(hands):
    """TradeDecisions.HandValue of each hand (numpy, last axis the five resources)"""
    hands = np.asarray(hands, dtype=np.float32)
    covered = np.minimum(hands[..., None, :], COSTS).sum(axis=-1) / COSTS.sum(axis=-1)
    return 0.02 * hands.sum(axis=-1) + (HAND_WEIGHTS * covered ** 2).sum(axis=-1)


def candidate_worth(candidate, offerer_gain, partner_gain, candidates):
    """Each candidate's worth in one world as TradeOffers.ExpectedGains judges it: the offerer's best gain among the
    partners who gain more than the answer margin, if that gain beats the margin too, else 0"""
    worth = np.zeros(candidates, dtype=np.float64)
    accepts = (partner_gain > VALUE_MARGIN) & (offerer_gain > VALUE_MARGIN)
    np.maximum.at(worth, candidate[accepts], offerer_gain[accepts])
    return worth


def top(worth, k):
    """The k best candidates by worth, ties by index (as TradeOffers.Pruned orders them)"""
    return np.argsort(-worth, kind="stable")[:k]


def decision(true_worth, ranking_worth, k=PRUNE):
    """Whether the best candidate by its true worth is among the k best of a ranking (a tie in true worth counts), the
    true worth lost by keeping only those k, and whether an offer is worth making at all"""
    best = true_worth.max(initial=0.0)
    kept = true_worth[top(ranking_worth, k)].max(initial=0.0)
    return kept >= best, best - kept, best > OFFER_MARGIN


# Where the cards of a player's hand lie in its block of the base vector (lumber first; state_to_vector.derived_features)
HAND_OFFSET = 8


def after_trade_features(features, actor, partner, give, get):
    """The net's input features after each trade (numpy, one row per trade): the two players' cards changed in the base
    vector, the derived and endgame features recomputed as the vectorizer computes them, the rest as before"""
    from state_to_vector import BASE_FEATURE_DIM, DERIVED_FEATURE_DIM, ENDGAME_FEATURE_DIM, PLAYER_BLOCK_STARTS, PORT_FEATURE_DIM,         derived_features, endgame_features
    x = np.array(features, dtype=np.float32, copy=True)
    rows = np.arange(len(x))
    starts = np.asarray(PLAYER_BLOCK_STARTS)
    for r in range(5):
        x[rows, starts[actor] + HAND_OFFSET + r] += get[:, r] - give[:, r]
        x[rows, starts[partner] + HAND_OFFSET + r] += give[:, r] - get[:, r]
    base = x[:, :BASE_FEATURE_DIM]
    x[:, BASE_FEATURE_DIM:BASE_FEATURE_DIM + DERIVED_FEATURE_DIM] = derived_features(base)
    endgame = BASE_FEATURE_DIM + DERIVED_FEATURE_DIM + PORT_FEATURE_DIM
    x[:, endgame:endgame + ENDGAME_FEATURE_DIM] = endgame_features(base)
    return x


def reencoded_utilities(net, before, after, row_position):
    """Every player's utility after each trade (absolute seat order) by the net with the trunk's features of the position
    before the trade and the player codes of the position after it: only the value head's per-player path sees the trade,
    which in an agent would cost the two players' encoders and the value head instead of a net run. before [positions,
    F] and after [rows, F] are the net's inputs, row_position each row's position."""
    features = net.policy_parts(before)["features"][row_position]
    parts = net._encode_parts(after)
    per_player = net.head_out(F.gelu(net.head_trunk(features)[:, None, :] + net.head_player(parts["player_code"])))
    # Absolute player p is relative player p - frame
    frame = parts["frame"]
    source = (torch.arange(4, device=frame.device)[None, :] - frame[:, None]) % 4
    return torch.softmax(per_player[..., 0].gather(1, source), dim=1)


def batch_rows(first_row, row_count, chosen):
    """The rows of the chosen positions one position after the other (torch), and each row's index among the chosen"""
    counts = row_count[chosen]
    local = torch.repeat_interleave(torch.arange(len(chosen), device=chosen.device), counts)
    starts = torch.repeat_interleave(first_row[chosen] - torch.cumsum(counts, 0) + counts, counts)
    return starts + torch.arange(int(counts.sum()), device=chosen.device), local


def code_slot(seat, frame):
    """Where a seat's code lies on the encoding's player axis (relative player p is absolute seat frame + p)"""
    return (seat - frame) % 4


def row_inputs(terms, hands, actor, frames, chosen, rows, local):
    """The head's inputs for a batch of positions (torch): the 28 numbers of each row (divided by 3), the code slot of
    each position's offerer and of each row's partner. terms [all rows, 12], hands [positions, 4, 5], actor and frames
    [positions]; chosen: the batch's positions, rows and local from batch_rows."""
    give, get = terms[rows, 2:7].float(), terms[rows, 7:12].float()
    offerer_seat, partner_seat = actor[chosen], terms[rows, 1].long()
    numbers = trade_numbers(give, get, hands[chosen[local], offerer_seat[local]], hands[chosen[local], partner_seat])
    frame = frames[chosen]
    return numbers / 3, code_slot(offerer_seat, frame), code_slot(partner_seat, frame[local])


def change_targets(after, base, position, role_seats):
    """Each row's change of every player's utility in the head's role order, in percentage points"""
    return 100 * (after.gather(1, role_seats) - base[position].gather(1, role_seats))


def position_decisions(data, chosen, rows, gains, rng, k=PRUNE):
    """Per chosen position the decision metrics (decision()) of each ranking: the true changes under "truth" and each
    head's predicted ones in gains (name -> [rows, 2+]: the offerer's and the partner's change for each of the batch's
    rows, in utility units), the hand heuristic and a random order, keeping the k best of each. rows are the batch's global row indices, the chosen
    positions' rows one after the other."""
    results = {name: [] for name in gains if name != "truth"}
    results.update({"hand heuristic": [], "random": []})
    hi = 0
    for p in chosen:
        lo, hi = hi, hi + int(data["rows"][p])
        candidate = data["terms"][rows[lo:hi], 0].astype(np.int64)
        n = int(candidate.max()) + 1 if hi > lo else 0
        truth = candidate_worth(candidate, gains["truth"][lo:hi, 0], gains["truth"][lo:hi, 1], n)
        rankings = {name: candidate_worth(candidate, g[lo:hi, 0], g[lo:hi, 1], n) for name, g in gains.items() if name != "truth"}
        # The hand heuristic ranks a candidate by the offerer's gain in hand value, whoever takes it
        give, get = data["terms"][rows[lo:hi], 2:7], data["terms"][rows[lo:hi], 7:12]
        hand = data["hands"][p, data["actor"][p]].astype(np.float32)
        heuristic = np.full(n, -np.inf)
        np.maximum.at(heuristic, candidate, hand_value(hand - give + get) - hand_value(hand))
        rankings["hand heuristic"] = heuristic
        rankings["random"] = rng.random(n)
        for name, ranking in rankings.items():
            results[name].append(decision(truth, ranking, k))
    return results


def reencoded_and_full(net, data, chosen, device):
    """For the chosen positions (numpy): their rows (global indices, one position after the other), per row the change of
    every player's utility in role order by the net with re-encoded players and by the full net on the traded features
    (float32, utility units), and the full net's utilities after each trade in absolute seat order"""
    rows_t, local_t = batch_rows(torch.as_tensor(data["first_row"]), torch.as_tensor(data["rows"]), torch.as_tensor(chosen))
    rows, local = rows_t.numpy(), local_t.numpy()
    position = chosen[local]
    after = after_trade_features(data["features"][position], data["actor"][position], data["terms"][rows, 1],
                                 data["terms"][rows, 2:7].astype(np.float32), data["terms"][rows, 7:12].astype(np.float32))
    before = torch.as_tensor(data["features"][chosen], device=device)
    after = torch.as_tensor(after, device=device)
    local = torch.as_tensor(local, device=device)
    utility_before = torch.softmax(net(before), dim=1)[local]
    full = torch.softmax(net(after), dim=1)
    reencoded = reencoded_utilities(net, before, after, local)
    seats = torch.as_tensor(roles(data["actor"][position], data["terms"][rows, 1]), device=device)
    changes = {name: (u.gather(1, seats) - utility_before.gather(1, seats)).cpu().numpy() for name, u in (("re-encoded players", reencoded), ("full net", full))}
    return rows, changes, full


class TradeHead(nn.Module):
    """28 numbers per row, with context the trunk's features per position and the codes of offerer and partner, to the
    change of every player's utility in the head's role order"""

    def __init__(self, features, code_width, hidden=256, context=True, inputs=NUMBERS, zero_output=False):
        super().__init__()
        self.numbers = nn.Linear(inputs, hidden)
        self.context = nn.Linear(features, hidden) if context else None
        self.pair = nn.Linear(2 * code_width, hidden) if context else None
        self.body = nn.Sequential(nn.ReLU(), nn.Linear(hidden, hidden), nn.ReLU(), nn.Linear(hidden, 4))
        if zero_output:
            # A correction of a base prediction starts at none
            nn.init.zeros_(self.body[-1].weight)
            nn.init.zeros_(self.body[-1].bias)

    def forward(self, numbers, row_position, features=None, codes=None, offerer_slot=None, partner_slot=None):
        """numbers [rows, 28]; row_position [rows]: each row's position in the batch; features [positions, F]; codes
        [positions, 4, W] in the encoding's player order; offerer_slot [positions] and partner_slot [rows]: indices
        into the codes' player axis"""
        h = self.numbers(numbers)
        if self.context is not None:
            # Once per position, and once per position and possible partner, not per row
            offerer = codes[torch.arange(len(codes), device=codes.device), offerer_slot]
            pairs = self.pair(torch.cat([offerer[:, None, :].expand_as(codes), codes], dim=-1))
            h = h + self.context(features)[row_position] + pairs[row_position, partner_slot]
        return self.body(h)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.strip().splitlines()[0])
    parser.add_argument("--ckpt", required=True, help="checkpoint of the v2.1 net whose ONNX export judged the trades")
    parser.add_argument("--data", required=True, help="output folder of SelfPlayCollector trade-targets")
    parser.add_argument("--out", required=True)
    parser.add_argument("--epochs", type=int, default=6)
    parser.add_argument("--positions-per-batch", type=int, default=64)
    parser.add_argument("--lr", type=float, default=1e-3)
    parser.add_argument("--hidden", type=int, default=256)
    parser.add_argument("--val-share", type=float, default=0.1)
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--heads", default="trunk,numbers",
                        help="heads to train: trunk (28 numbers with trunk and codes), numbers (28 numbers alone), residual (a correction "
                             "of the re-encoded players, which also gets their changes as input)")
    parser.add_argument("--reencode", action="store_true",
                        help="also rank by the net with the trunk of the position before the trade and the player codes after it (no "
                             "training), and check the full net on the traded features against the stored utilities")
    args = parser.parse_args(argv)
    os.makedirs(args.out, exist_ok=True)
    torch.manual_seed(args.seed)
    rng = np.random.default_rng(args.seed)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

    import runlog
    from state_value_net import StateValueModule

    with runlog.begin("other", name=f"trade-probe-{os.path.basename(os.path.normpath(args.out))}",
                      inputs={"ckpt": args.ckpt, "data": args.data}, outputs={"out": args.out}) as run:
        data = load_trade_targets(args.data)
        module = StateValueModule.load_from_checkpoint(args.ckpt, map_location="cpu", weights_only=True)
        net = module.model.to(device).eval()
        for parameter in net.parameters():
            parameter.requires_grad_(False)
        if not hasattr(net, "policy_parts"):
            raise SystemExit("the checkpoint needs a v2.1 net (--structured)")
        count = len(data["game"])

        # The frozen trunk's features and the player codes of every position, once
        features, codes, frames = [], [], []
        with torch.no_grad(), torch.autocast(device.type, dtype=torch.bfloat16, enabled=device.type == "cuda"):
            for start in range(0, count, 1024):
                parts = net.policy_parts(torch.as_tensor(data["features"][start:start + 1024], device=device))
                features.append(parts["features"].float())
                codes.append(parts["player_code"].float())
                frames.append(parts["frame"])
        features, codes, frames = torch.cat(features), torch.cat(codes), torch.cat(frames).long()

        # Rows on the device: positions, roles, numbers' inputs and the targets (changes in percentage points)
        terms = torch.as_tensor(data["terms"].astype(np.int32), device=device)
        position = torch.as_tensor(data["position"], device=device)
        actor = torch.as_tensor(data["actor"], device=device)
        role_seats = torch.as_tensor(roles(data["actor"][data["position"]], data["terms"][:, 1]), device=device)
        after = torch.as_tensor(data["after"], device=device)
        after_stored = after
        base = torch.as_tensor(data["base"], device=device)
        hands = torch.as_tensor(data["hands"].astype(np.float32), device=device)
        targets = change_targets(after, base, position, role_seats)
        first_row = torch.as_tensor(data["first_row"], device=device)
        row_count = torch.as_tensor(data["rows"], device=device)

        def predict(name, head, chosen):
            rows, local = batch_rows(first_row, row_count, chosen)
            numbers, offerer_slot, partner_slot = row_inputs(terms, hands, actor, frames, chosen, rows, local)
            if name == "residual":
                # The re-encoded players' changes as input and as the base the head corrects
                base = base_pp[rows]
                return rows, base + head(torch.cat([numbers, base / 3], dim=1), local, features[chosen], codes[chosen], offerer_slot, partner_slot)
            return rows, head(numbers, local, features[chosen], codes[chosen], offerer_slot, partner_slot)

        # Whole games held out
        games = np.unique(data["game"])
        held_games = rng.choice(games, max(1, int(round(args.val_share * len(games)))), replace=False)
        held = np.flatnonzero(np.isin(data["game"], held_games))
        train = np.flatnonzero(~np.isin(data["game"], held_games))
        # No heads without training: then only the baselines and, if asked, the re-encoded players
        kinds = {"trunk": lambda: TradeHead(features.shape[1], codes.shape[2], args.hidden),
                 "numbers": lambda: TradeHead(features.shape[1], codes.shape[2], args.hidden, context=False),
                 "residual": lambda: TradeHead(features.shape[1], codes.shape[2], args.hidden, inputs=NUMBERS + 4, zero_output=True)}
        heads = {} if args.epochs == 0 else {name: kinds[name]().to(device) for name in args.heads.split(",") if name}
        # The residual head's base: every row's changes by the re-encoded players, in percentage points (computed once,
        # kept beside the probe's output)
        base_pp = None
        if "residual" in heads:
            cache = os.path.join(args.out, "reencoded_changes.f32")
            if os.path.exists(cache) and os.path.getsize(cache) == len(data["terms"]) * 16:
                base = np.fromfile(cache, dtype="<f4").reshape(-1, 4)
            else:
                started, base = time.time(), np.zeros((len(data["terms"]), 4), dtype=np.float32)
                with torch.no_grad():
                    for start in range(0, count, args.positions_per_batch):
                        rows_np, changes, _ = reencoded_and_full(net, data, np.arange(start, min(count, start + args.positions_per_batch)), device)
                        base[rows_np] = changes["re-encoded players"]
                base.astype("<f4").tofile(cache)
                print(f"re-encoded players of all {len(base)} trades in {time.time() - started:.0f} s", flush=True)
            base_pp = torch.as_tensor(100 * base, device=device)
        optimizers = {name: torch.optim.AdamW(head.parameters(), lr=args.lr, weight_decay=1e-4) for name, head in heads.items()}
        steps_per_epoch = max(1, len(train) // args.positions_per_batch)
        schedulers = {name: torch.optim.lr_scheduler.OneCycleLR(optimizer, max_lr=args.lr, total_steps=args.epochs * steps_per_epoch)
                      for name, optimizer in optimizers.items()}
        print(f"{count} positions ({len(train)} training, {len(held)} held out in {len(held_games)} games), {len(terms)} trades, "
              f"{len(terms) / count:.0f} per position, weights per head: {', '.join(f'{name} {sum(p.numel() for p in head.parameters())}' for name, head in heads.items()) or 'none'}", flush=True)
        check = {"max": 0.0, "sum": 0.0, "count": 0}

        def reencoded_gains(chosen, rows, local):
            """The utility changes in role order by the net with re-encoded players and by the full net on the traded
            features (both in float32), and the full net's deviation from the stored utilities"""
            rows_np, changes, full = reencoded_and_full(net, data, chosen.cpu().numpy(), device)
            if not np.array_equal(rows_np, rows.cpu().numpy()):
                raise RuntimeError("the re-encoded rows are not the batch's rows")
            deviation = (full - after_stored[rows]).abs()
            check["max"] = max(check["max"], float(deviation.max()))
            check["sum"] += float(deviation.sum())
            check["count"] += deviation.numel()
            return changes

        def evaluate(with_reencode=False):
            """Error of the predicted changes and the decision metrics on the held-out positions"""
            names = (*heads, *(("re-encoded players", "full net") if with_reencode else ()), "hand heuristic", "random")
            results = {name: {"offer": []} for name in names}
            errors = {name: [] for name in heads}
            for head in heads.values():
                head.eval()
            with torch.no_grad():
                for start in range(0, len(held), args.positions_per_batch):
                    chosen = torch.as_tensor(held[start:start + args.positions_per_batch], device=device)
                    rows, local = batch_rows(first_row, row_count, chosen)
                    gains = {}
                    for name, head in heads.items():
                        _, predicted = predict(name, head, chosen)
                        errors[name].append((predicted[:, :2] - targets[rows, :2]).abs().cpu().numpy())
                        gains[name] = predicted.cpu().numpy() / 100
                    if with_reencode:
                        gains.update(reencoded_gains(chosen, rows, local))
                    gains["truth"] = targets[rows].cpu().numpy() / 100
                    # The 16 best as TradeOffers prunes, and with the re-encoded players also 32 and 64 (how many full
                    # net runs a ranking would still need)
                    for k in (PRUNE, 32, 64) if with_reencode else (PRUNE,):
                        for name, decided in position_decisions(data, chosen.cpu().numpy(), rows.cpu().numpy(), gains, rng, k).items():
                            for hit, lost, offer in decided:
                                results[name].setdefault(f"hit{k}", []).append(hit)
                                results[name].setdefault(f"loss{k}", []).append(lost)
                                if k == PRUNE:
                                    results[name]["offer"].append(offer)
            for head in heads.values():
                head.train()
            summary = {}
            for name, r in results.items():
                offer = np.array(r["offer"])
                summary[name] = {"offer_positions": int(offer.sum()), "positions": len(offer)}
                for key in [key for key in r if key.startswith("hit")]:
                    k = key[3:]
                    hit, loss = np.array(r[f"hit{k}"]), np.array(r[f"loss{k}"])
                    summary[name].update({f"hit{k}_offer": float(hit[offer].mean()) if offer.any() else float("nan"),
                                          f"loss{k}_offer": float(loss[offer].mean()) if offer.any() else float("nan"),
                                          f"loss{k}_all": float(loss.mean()), f"hit{k}_all": float(hit.mean())})
                if name in errors:
                    e = np.concatenate(errors[name])
                    summary[name]["mae_pp_offerer"], summary[name]["mae_pp_partner"] = float(e[:, 0].mean()), float(e[:, 1].mean())
            return summary

        history = []
        summary = evaluate() if args.epochs == 0 else None
        for epoch in range(args.epochs):
            started, running = time.time(), {name: 0.0 for name in heads}
            order = rng.permutation(train)
            for step in range(steps_per_epoch):
                chosen = torch.as_tensor(order[step * args.positions_per_batch:(step + 1) * args.positions_per_batch], device=device)
                for name, head in heads.items():
                    rows, predicted = predict(name, head, chosen)
                    loss = nn.functional.mse_loss(predicted, targets[rows])
                    optimizers[name].zero_grad(set_to_none=True)
                    loss.backward()
                    optimizers[name].step()
                    schedulers[name].step()
                    running[name] += loss.item()
            summary = evaluate()
            history.append({"epoch": epoch + 1, "train_mse": {name: total / steps_per_epoch for name, total in running.items()}, "held_out": summary})
            print(f"epoch {epoch + 1}: {time.time() - started:.0f} s, train MSE (pp^2) "
                  + ", ".join(f"{name} {total / steps_per_epoch:.4f}" for name, total in running.items())
                  + ", held out: " + ", ".join(f"{name} best in 16 {s['hit16_offer']:.3f}, lost {s['loss16_offer']:.5f}"
                                               for name, s in summary.items()), flush=True)

        if args.reencode:
            summary = evaluate(with_reencode=True)
            print(f"full net on the traded features against the stored utilities: mean deviation {check['sum'] / max(1, check['count']):.2e}, "
                  f"largest {check['max']:.2e}", flush=True)
        print(f"\n{'ranking':<20}{'offer pos.':>11}{'best in 16':>12}{'lost':>10}{'lost (all)':>12}{'MAE offerer':>13}{'MAE partner':>13}")
        for name, s in summary.items():
            print(f"{name:<20}{s['offer_positions']:>11}{s['hit16_offer']:>12.4f}{s['loss16_offer']:>10.5f}{s['loss16_all']:>12.5f}"
                  + (f"{s['mae_pp_offerer']:>11.3f}pp{s['mae_pp_partner']:>11.3f}pp" if "mae_pp_offerer" in s else ""))
        if args.reencode:
            print("\nbest kept among the k best where an offer is worth making (lost):")
            for name, s in summary.items():
                print(f"{name:<20}" + "".join(f"  k {k}: {s[f'hit{k}_offer']:.4f} ({s[f'loss{k}_offer']:.5f})" for k in (PRUNE, 32, 64)))
        judged = next((name for name in ("residual", "trunk", "re-encoded players") if name in summary), None)
        passed = judged is not None and summary[judged]["hit16_offer"] >= 0.95 and summary[judged]["loss16_offer"] < 0.001
        print(f"\npass mark (best in 16 at least 95 % and less than 0.001 lost where an offer is worth making), {judged}: {'passed' if passed else 'not passed'}")
        for name, head in heads.items():
            torch.save(head.state_dict(), os.path.join(args.out, f"{name}_trade_head.pt"))
        with open(os.path.join(args.out, "probe.json"), "w", encoding="utf-8") as file:
            json.dump({"args": vars(args), "history": history, "final": summary, "passed": passed,
                       "full_net_check": {"mean": check["sum"] / max(1, check["count"]), "max": check["max"]} if args.reencode else None}, file, indent=2)
        run.result(passed=passed, **{f"{name.replace(' ', '_')}_hit16": round(s["hit16_offer"], 4) for name, s in summary.items()},
                   **{f"{name.replace(' ', '_')}_loss16": round(s["loss16_offer"], 6) for name, s in summary.items()})
    return 0


if __name__ == "__main__":
    sys.exit(main())
