"""
Policy logits per location (idea 1 of the brainstorm of 2026-11-24, TODO.md "Policy pro Ort").

Today's readout (StructuredValueNet.policy_logits, ActionEncoding.cs) scores a move as the query of its move type, a
linear map of the trunk's features, times the weighted sum of fixed token embeddings: every place has its own free
embedding, the robber scores tile plus victim, never the pair, and the board reaches the policy only through the trunk.

LocationPolicyHead reads the moves that name a place from that place's encoder code instead: settlements, cities and
both initial settlements from the intersection's code, roads and both initial roads from the edge's code, the robber
from its tile's code and its victim's player code together. One small scorer per kind of place, shared by all places of
that kind: the place's code and a context per move type from the trunk's features, added, through one hidden layer to
the logit. Every other move (end turn, rolls, development cards, bank trades, discards) keeps the token readout.

TokenPolicyHead is today's readout as a separate module, the control of the probe (probe_policy_head.py).
"""

import torch
import torch.nn as nn
import torch.nn.functional as F

from block_encoder import LAND_TILES

PLAYER_COUNT = 4
# Move types as numbered by ActionEncoding.MoveType (C#): the ones that name a place
ROAD, SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD, ROBBER = range(5, 13)
INTERSECTION_TYPES = (SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT)
EDGE_TYPES = (ROAD, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD)


class TokenPolicyHead(nn.Module):
    """Today's readout: per move type a query from the trunk's features, times the weighted sum of the move's token
    embeddings (empty tokens, -1, weigh 0)"""

    def __init__(self, features, types, vocabulary, dim=64):
        super().__init__()
        self.query = nn.Linear(features, types * dim)
        self.embeddings = nn.Embedding(vocabulary, dim)
        self.types, self.dim = types, dim

    def forward(self, parts, rows, tokens, weights):
        query = self.query(parts["features"]).view(-1, self.types, self.dim)
        embedded = (self.embeddings(tokens.clamp(min=0)) * (weights * (tokens >= 0))[..., None]).sum(dim=1)
        return (query[rows, tokens[:, 0].clamp(min=0)] * embedded).sum(dim=-1)


class _PlaceScorer(nn.Module):
    """The logit of a place for one of the kind's move types: its code plus its row's context for that type (plus an
    extra input, the robber's victim), through one hidden layer"""

    def __init__(self, code_width, features, types, hidden):
        super().__init__()
        self.code = nn.Linear(code_width, hidden)
        self.context = nn.Linear(features, types * hidden)
        self.out = nn.Linear(hidden, 1)
        self.types, self.hidden = types, hidden

    def forward(self, codes, features, rows, places, type_slots, extra=None):
        # The context once per row, then picked per move by its row and its type
        context = self.context(features).view(-1, self.types, self.hidden)[rows, type_slots]
        hidden = self.code(codes[rows, places]) + context
        if extra is not None:
            hidden = hidden + extra
        return self.out(F.gelu(hidden)).squeeze(-1)


class LocationPolicyHead(nn.Module):
    def __init__(self, layout, features, types, vocabulary, widths, dim=64, hidden=64, residual=False):
        """layout: the token layout (policy_layout.json), widths: the codes' widths (tile, intersection, edge, player);
        residual: the place scorers add to the token readout instead of replacing it (the hybrid, which keeps the trunk's
        global view of a place, e.g. where a road leads, next to the place's local code)"""
        super().__init__()
        self.residual = residual
        tile, intersection, edge, player = widths
        self.tokens = TokenPolicyHead(features, types, vocabulary, dim)
        self.intersections = _PlaceScorer(intersection, features, len(INTERSECTION_TYPES), hidden)
        self.edges = _PlaceScorer(edge, features, len(EDGE_TYPES), hidden)
        self.robber = _PlaceScorer(tile, features, 1, hidden)
        # The victim's player code joins the robber's hidden layer, so tile and victim are scored as a pair
        self.victim = nn.Linear(player, hidden, bias=False)
        self.no_victim = nn.Parameter(torch.zeros(player))
        self.intersection_start, self.edge_start = layout["intersections"][0], layout["edges"][0]
        self.tile_start, self.victim_start = layout["tiles"][0], layout["victims"][0]
        if layout["intersections"][1] != 54 or layout["edges"][1] != 72 or layout["victims"][1] != PLAYER_COUNT:
            raise ValueError(f"unexpected token layout {layout}")

        # Per move type its slot within its kind (-1 for the token readout), per map tile its land slot (-1 for water)
        type_slot = torch.full((types,), -1, dtype=torch.long)
        for kind in (INTERSECTION_TYPES, EDGE_TYPES, (ROBBER,)):
            for slot, move_type in enumerate(kind):
                type_slot[move_type] = slot
        land_slot = torch.full((layout["tiles"][1],), -1, dtype=torch.long)
        land_slot[torch.tensor(LAND_TILES)] = torch.arange(len(LAND_TILES))
        self.register_buffer("type_slot", type_slot, persistent=False)
        self.register_buffer("land_slot", land_slot, persistent=False)
        self.register_buffer("intersection_types", torch.tensor(INTERSECTION_TYPES), persistent=False)
        self.register_buffer("edge_types", torch.tensor(EDGE_TYPES), persistent=False)

    def forward(self, parts, rows, tokens, weights):
        """Logits of the moves (rows, tokens and weights as in the policy batches of train.py)"""
        logits = self.tokens(parts, rows, tokens, weights)
        types, features = tokens[:, 0], parts["features"]
        for kind, scorer, codes, start in ((self.intersection_types, self.intersections, parts["intersection_code"], self.intersection_start),
                                           (self.edge_types, self.edges, parts["edge_code"], self.edge_start)):
            picked = torch.nonzero(torch.isin(types, kind)).squeeze(1)
            if len(picked):
                values = scorer(codes, features, rows[picked], tokens[picked, 1] - start, self.type_slot[types[picked]])
                logits = self._place(logits, picked, values)

        picked = torch.nonzero(types == ROBBER).squeeze(1)
        if len(picked):
            row = rows[picked]
            tiles = self.land_slot[tokens[picked, 1] - self.tile_start]
            # The victim token counts seats after the actor (0: nobody), the player codes come in the encoding's order
            relative = tokens[picked, 2] - self.victim_start
            seat = (parts["acting"][row] + relative - parts["frame"][row]) % PLAYER_COUNT
            victim = torch.where((relative > 0)[:, None], parts["player_code"][row, seat], self.no_victim.to(features.dtype).expand(len(picked), -1))
            values = self.robber(parts["tile_code"], features, row, tiles, torch.zeros_like(row), extra=self.victim(victim))
            logits = self._place(logits, picked, values)
        return logits

    def _place(self, logits, picked, values):
        """The picked moves' logits: the scorer's values, or in the hybrid the token readout plus them"""
        values = values.to(logits.dtype)
        return logits.index_put((picked,), logits[picked] + values if self.residual else values)
