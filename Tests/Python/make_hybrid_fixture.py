"""
Writes the fixture of the C# test PolicyTests.AHybridNetScoresItsMovesAsPyTorchDoes: a tiny untrained v2.1 net with the
hybrid policy head (Tests/Fixtures/ValueNet/hybrid_tiny.onnx, relative seats, and placements as the nets in play), a
state with player 2 to act, its moves and the logits PyTorch gives them (hybrid_tiny.json). The C# search has to score
the moves from the exported queries and place table the same way, so the place layout of the export and
ActionEncoding.PlaceIndex have to agree.

Run from the repository root:  Agents/env/python.exe Tests/Python/make_hybrid_fixture.py
"""

import json
import os
import sys

import torch

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_location_policy import E0, END_TURN, I0, T0, V0, LAYOUT, hybrid_net, moves  # noqa: E402
from block_encoder import _TURN_PLAYER  # noqa: E402
from export_onnx import export_model  # noqa: E402
from location_policy import (CITY, FIRST_INITIAL_ROAD, FIRST_INITIAL_SETTLEMENT, ROAD, ROBBER, SECOND_INITIAL_ROAD,  # noqa: E402
                             SECOND_INITIAL_SETTLEMENT, SETTLEMENT)
from state_to_vector import FEATURE_DIM  # noqa: E402

FIXTURES = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "Fixtures", "ValueNet"))
ACTING = 2
# (move type name of ActionEncoding.MoveType, place, the robbed seat or None), every kind of place move and one without
MOVES = [("Settlement", 5, None), ("City", 7, None), ("FirstInitialSettlement", 53, None), ("SecondInitialSettlement", 0, None),
         ("Road", 0, None), ("FirstInitialRoad", 71, None), ("SecondInitialRoad", 30, None), ("Robber", 9, None),
         ("Robber", 9, 3), ("Robber", 39, 0), ("Robber", 24, 1), ("EndTurn", None, None), ("Settlement", 17, None), ("Road", 40, None)]
TYPES = {"Settlement": SETTLEMENT, "City": CITY, "FirstInitialSettlement": FIRST_INITIAL_SETTLEMENT,
         "SecondInitialSettlement": SECOND_INITIAL_SETTLEMENT, "Road": ROAD, "FirstInitialRoad": FIRST_INITIAL_ROAD,
         "SecondInitialRoad": SECOND_INITIAL_ROAD, "Robber": ROBBER, "EndTurn": END_TURN}


def tokens_of(name, place, victim):
    """The move's tokens as ActionEncoding.Encode writes them (the victim counted in seats after the mover, 0: none)"""
    move_type = TYPES[name]
    if name == "EndTurn":
        return [move_type]
    if name == "Robber":
        return [move_type, T0 + place, V0 + (0 if victim is None else (victim - ACTING + 4) % 4)]
    return [move_type, (E0 if "Road" in name else I0) + place]


def main():
    model = hybrid_net(relative_seats=True, placements=True)
    assert model.policy_location.intersection_start == LAYOUT["intersections"][0]
    generator = torch.Generator().manual_seed(20261125)
    x = torch.rand(1, FEATURE_DIM, generator=generator)
    x[0, _TURN_PLAYER:_TURN_PLAYER + 4] = 0
    x[0, _TURN_PLAYER + ACTING] = 1
    rows, tokens, weights = moves(*[(0, tokens_of(*move)) for move in MOVES])
    with torch.no_grad():
        logits = model.policy_logits(model.forward_all(x)["policy_query"], rows, tokens, weights)

    os.makedirs(FIXTURES, exist_ok=True)
    export_model(model, os.path.join(FIXTURES, "hybrid_tiny.onnx"), FEATURE_DIM)
    with open(os.path.join(FIXTURES, "hybrid_tiny.json"), "w", encoding="utf-8", newline="\n") as file:
        json.dump({"acting": ACTING, "moves": [list(move) for move in MOVES], "logits": [round(float(v), 6) for v in logits],
                   "state": [float(v) for v in x[0]]}, file)
        file.write("\n")
    print(f"wrote hybrid_tiny.onnx and hybrid_tiny.json to {FIXTURES}: logits {[round(float(v), 3) for v in logits]}")


if __name__ == "__main__":
    main()
