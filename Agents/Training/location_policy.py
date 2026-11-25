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

For the C# search the scorers' values of all place moves come as one table per row (place_logits), which the export puts
after the queries: ActionEncoding.Logits adds a move's column (ActionEncoding.PlaceIndex, place_index here) to its token
readout. graft_hybrid_head puts a hybrid trained by the probe onto the frozen net it was trained on.
"""

import copy

import torch
import torch.nn as nn
import torch.nn.functional as F

from block_encoder import LAND_TILES

PLAYER_COUNT = 4
# Move types as numbered by ActionEncoding.MoveType (C#): the ones that name a place
ROAD, SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD, ROBBER = range(5, 13)
INTERSECTION_TYPES = (SETTLEMENT, CITY, FIRST_INITIAL_SETTLEMENT, SECOND_INITIAL_SETTLEMENT)
EDGE_TYPES = (ROAD, FIRST_INITIAL_ROAD, SECOND_INITIAL_ROAD)
# The place table's columns (ActionEncoding.PlaceIndex): per intersection type its 54 intersections, then per edge type its
# 72 edges, then per map tile (water tiles stay 0) the robber with each victim token (none, then the player 1, 2 or 3 seats
# after the mover)
INTERSECTION_COUNT, EDGE_COUNT, TILE_COUNT, VICTIM_COUNT = 54, 72, 49, 4
EDGE_PLACES = len(INTERSECTION_TYPES) * INTERSECTION_COUNT
ROBBER_PLACES = EDGE_PLACES + len(EDGE_TYPES) * EDGE_COUNT
PLACE_COUNT = ROBBER_PLACES + TILE_COUNT * VICTIM_COUNT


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
        if (layout["intersections"][1] != INTERSECTION_COUNT or layout["edges"][1] != EDGE_COUNT or layout["tiles"][1] != TILE_COUNT
                or layout["victims"][1] != VICTIM_COUNT):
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
        # The place table's land slot per map tile, water tiles on a row of zeros after the land tiles
        self.register_buffer("table_slot", torch.where(land_slot >= 0, land_slot, len(LAND_TILES)), persistent=False)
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

    def place_index(self, tokens):
        """Per move (tokens [moves, max tokens] as in the policy batches) its column in the place table (place_logits), -1
        for the moves the token readout scores alone"""
        tokens = F.pad(tokens, (0, max(0, 3 - tokens.shape[1])), value=-1)
        move_type, place = tokens[:, 0], tokens[:, 1]
        slot = self.type_slot[move_type.clamp(min=0)]
        column = torch.full_like(move_type, -1)
        column = torch.where(torch.isin(move_type, self.intersection_types),
                             slot * INTERSECTION_COUNT + place - self.intersection_start, column)
        column = torch.where(torch.isin(move_type, self.edge_types), EDGE_PLACES + slot * EDGE_COUNT + place - self.edge_start, column)
        return torch.where(move_type == ROBBER,
                           ROBBER_PLACES + (place - self.tile_start) * VICTIM_COUNT + tokens[:, 2] - self.victim_start, column)

    def place_logits(self, parts):
        """The scorers' value of every place move, one table per row [batch, PLACE_COUNT] in the columns of place_index: what
        the hybrid adds to a move's token readout (or what the head gives it alone). The export hands it to the C# search
        after the queries, so the search scores the place moves without running the scorers"""
        features = parts["features"]
        batch = features.shape[0]
        tables = []
        for scorer, codes in ((self.intersections, parts["intersection_code"]), (self.edges, parts["edge_code"])):
            # [batch, types, places, hidden]: each place's code plus the row's context of each of the kind's move types
            hidden = scorer.code(codes)[:, None] + scorer.context(features).view(batch, scorer.types, 1, scorer.hidden)
            tables.append(scorer.out(F.gelu(hidden)).flatten(1))

        # The robber per land tile and victim token: no victim, or the player that many seats after the actor (the player
        # codes come in the encoding's order, relative player p is absolute seat frame + p)
        player = parts["player_code"]
        after = torch.arange(1, VICTIM_COUNT, device=player.device)
        seats = (parts["acting"][:, None] + after[None, :] - parts["frame"][:, None]) % PLAYER_COUNT
        victims = torch.cat([self.no_victim.to(player.dtype).expand(batch, 1, -1),
                             player.gather(1, seats[..., None].expand(-1, -1, player.shape[-1]))], dim=1)
        hidden = (self.robber.code(parts["tile_code"])[:, :, None] + self.robber.context(features).view(batch, 1, 1, self.robber.hidden)
                  + self.victim(victims)[:, None])
        robber = self.robber.out(F.gelu(hidden)).squeeze(-1)
        # From land slots to map tiles, water tiles on the row of zeros
        robber = torch.cat([robber, robber.new_zeros(batch, 1, VICTIM_COUNT)], dim=1)[:, self.table_slot]
        tables.append(robber.flatten(1))
        return torch.cat(tables, dim=1)


def graft_hybrid_head(model, head_state, layout):
    """A copy of a v2.1 net with the token readout whose policy is a hybrid head trained on the net's frozen trunk (the
    probe's hybrid_head.pt, probe_policy_head.py): encoders, trunk and value heads stay as they are, the hybrid's own token
    readout and place scorers replace the net's query and embeddings. The weights have to be a hybrid's: a head per
    location alone has the same weights, but replaces the token readout instead of adding to it"""
    if getattr(model, "policy_query", None) is None or not hasattr(model, "policy_parts"):
        raise ValueError("grafting needs a v2.1 net (StructuredValueNet) with the token readout")
    widths = (model.tile[-1].out_features, model.intersection[-1].out_features, model.edge[-1].out_features, model.player[-1].out_features)
    head = LocationPolicyHead(layout, model.policy_query.in_features, model.policy_types, model.policy_embeddings.num_embeddings, widths,
                              dim=model.policy_dim, hidden=head_state["intersections.out.weight"].shape[1], residual=True)
    head.load_state_dict(head_state)
    grafted = copy.deepcopy(model)
    grafted.policy_query = grafted.policy_embeddings = None
    grafted.policy_location = head.to(next(model.parameters()).device).train(model.training)
    return grafted
