"""
Value net v2.1: block encoders with the board's structure, in front of the v1 trunk (see block_encoder.py for v2).

1. Relative seats: the feature vector is rotated so the player to act is player 0 (owners of buildings and roads, the
   player blocks and their derived features, see augmentation.rotation_index), the outputs are rotated back. The
   player rotation is then a symmetry of the net instead of something learned from augmentation; the absolute seat of
   the player to act stays in the global features (the setup's snake order depends on it). The input normalization is
   made the same for all players (symmetrize_normalization), so normalizing and rotating commute.
2. Neighbor features, gathered along the fixed board graph: a tile also sees the buildings on its corners, an
   intersection the production of its tiles (resource times pips, and what the robber blocks), the buildings on its
   neighbor intersections and the owners of its roads, an edge the buildings on its ends and the owners of the roads
   next to it. So the shared encoders can learn local rules (distance rule, a spot's yield, roads reaching a
   settlement) once for every slot.
3. Per-player board summaries: each player's encoding also gets the sum of the encodings of the intersections and
   edges it owns.
4. Per-player heads: the value logit, the placements and the VP share of a player come from one head shared by all
   players, from the trunk's features and that player's encoding.

Inputs and outputs are those of the MLP, so the exported net is a drop-in for the C# search.
"""

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

from augmentation import ROTATION_INDEX
from block_encoder import LAND_TILES, _ROBBER_X, _ROBBER_Y, _TURN_PLAYER, block_indices
from location_policy import LocationPolicyHead
from state_to_vector import CLASSIC_EDGE_INTERSECTIONS, CLASSIC_INTERSECTION_TILES, CLASSIC_MAP_WIDTH, PLAYER_COUNT

_TILE_TYPES = 8                                     # type one-hot (HEX_TYPES), then the normalized number and the present flag
_BUILDINGS, _OWNERS = 3, 5                          # building one-hot, owner one-hot over [none, players]
_HEAD_WIDTH = 256


def geometry():
    """Incidence matrices of the classic board: intersections x land tiles, edges x intersections, and the neighbor
    intersections and edges (sharing an edge or an end)"""
    tile_slot = {tile: slot for slot, tile in enumerate(LAND_TILES)}
    intersection_tiles = np.zeros((len(CLASSIC_INTERSECTION_TILES), len(LAND_TILES)), dtype=np.float32)
    for i, tiles in enumerate(CLASSIC_INTERSECTION_TILES):
        intersection_tiles[i, [tile_slot[t] for t in tiles]] = 1
    edge_intersections = np.zeros((len(CLASSIC_EDGE_INTERSECTIONS), len(CLASSIC_INTERSECTION_TILES)), dtype=np.float32)
    for e, ends in enumerate(CLASSIC_EDGE_INTERSECTIONS):
        edge_intersections[e, list(ends)] = 1
    intersection_neighbors = (edge_intersections.T @ edge_intersections > 0).astype(np.float32)
    np.fill_diagonal(intersection_neighbors, 0)
    edge_neighbors = (edge_intersections @ edge_intersections.T > 0).astype(np.float32)
    np.fill_diagonal(edge_neighbors, 0)
    return intersection_tiles, edge_intersections, intersection_neighbors, edge_neighbors


def _aggregate(values: torch.Tensor, matrix_t: torch.Tensor) -> torch.Tensor:
    """Sum over the neighbors given by matrix (targets x sources, passed transposed) of values [batch, sources, features],
    as one matrix product with the batch folded into the rows"""
    return (values.transpose(1, 2) @ matrix_t).transpose(1, 2)


def _mlp(inputs: int, hidden: int, outputs: int) -> nn.Module:
    return nn.Sequential(nn.Linear(inputs, hidden), nn.GELU(), nn.Linear(hidden, outputs))


def _zero_output(module: nn.Module) -> nn.Module:
    """The module with its last linear layer at zero, so an addition starts as nothing"""
    last = module[-1] if isinstance(module, nn.Sequential) else module
    nn.init.zeros_(last.weight)
    nn.init.zeros_(last.bias)
    return module


class StructuredValueNet(nn.Module):
    def __init__(self, in_dim, hidden=2048, aux_heads=False, normalize_inputs=False, policy_types=0, policy_vocabulary=0,
                 policy_dim=64, widths=(32, 16, 8, 128), relative_seats=True, policy_head="token", policy_layout=None,
                 reach=False, second_hop=False, pooled_context=False):
        super().__init__()
        # Without relative seats (as the deployed aru1cjq2) every state is encoded in absolute seat order like in the MLP
        self.relative_seats = relative_seats
        if normalize_inputs:
            self.register_buffer("input_mean", torch.zeros(in_dim))
            self.register_buffer("input_scale", torch.ones(in_dim))
        else:
            self.input_mean = None
            self.input_scale = None

        indices = block_indices(in_dim)
        for name in ("tiles", "intersections", "edges", "players", "global_features"):
            self.register_buffer(name, torch.tensor(indices[name], dtype=torch.long), persistent=False)
        self.register_buffer("land_tiles", torch.tensor(LAND_TILES, dtype=torch.long), persistent=False)
        # Source index per feature that makes player a player 0, one row per a (the rotation by -a)
        rotation = np.stack([ROTATION_INDEX[(PLAYER_COUNT - a) % PLAYER_COUNT, :in_dim] for a in range(PLAYER_COUNT)])
        self.register_buffer("rotation", torch.tensor(rotation, dtype=torch.long), persistent=False)
        intersection_tiles, edge_intersections, intersection_neighbors, edge_neighbors = geometry()
        for name, matrix in (("intersection_tiles", intersection_tiles), ("tile_intersections", intersection_tiles.T),
                             ("edge_intersections", edge_intersections), ("intersection_edges", edge_intersections.T),
                             ("intersection_neighbors", intersection_neighbors), ("edge_neighbors", edge_neighbors)):
            self.register_buffer(name, torch.tensor(np.ascontiguousarray(matrix)), persistent=False)

        tile, intersection, edge, player = widths
        pairs = _BUILDINGS * _OWNERS
        # v2.2 additions (train.py --encoder-extras), each off by default and starting at zero output
        self.reach, self.second_hop, self.pooled_context = reach, second_hop, pooled_context
        reach_intersection, reach_edge = (4 * PLAYER_COUNT, PLAYER_COUNT) if reach else (0, 0)
        self.tile = _mlp(self.tiles.shape[1] + 1 + pairs, 4 * tile, tile)
        self.intersection = _mlp(self.intersections.shape[1] + 2 * _TILE_TYPES + pairs + _OWNERS + reach_intersection, 4 * intersection, intersection)
        self.edge = _mlp(self.edges.shape[1] + pairs + _OWNERS + reach_edge, 4 * edge, edge)
        if pooled_context:
            pooled = 2 * (tile + intersection + edge)
            self.pool_tile, self.pool_intersection, self.pool_edge = (_zero_output(nn.Linear(pooled, width)) for width in (tile, intersection, edge))
        if second_hop:
            self.hop_intersection = _zero_output(_mlp(2 * intersection + edge + tile, 4 * intersection, intersection))
            self.hop_edge = _zero_output(_mlp(2 * edge + intersection, 4 * edge, edge))
            self.hop_tile = _zero_output(_mlp(tile + intersection, 4 * tile, tile))
        self.player = _mlp(self.players.shape[1], 2 * player, player)
        self.player_mix = _mlp(player + intersection + edge, 2 * player, player)

        trunk_dim = (len(LAND_TILES) * tile + self.intersections.shape[0] * intersection + self.edges.shape[0] * edge
                     + PLAYER_COUNT * player + len(self.global_features) + PLAYER_COUNT)
        # Zero padding to a multiple of 64: other widths fall back to much slower matrix kernels
        self.trunk_padding = -trunk_dim % 64
        self.trunk = nn.Sequential(
            nn.Linear(trunk_dim + self.trunk_padding, hidden), nn.LayerNorm(hidden), nn.GELU(), nn.Dropout(0.2),
            nn.Linear(hidden, hidden), nn.LayerNorm(hidden), nn.GELU(), nn.Dropout(0.2),
            nn.Linear(hidden, hidden // 2), nn.LayerNorm(hidden // 2), nn.GELU(), nn.Dropout(0.2),
        )
        # Per player: value logit, 4 placement logits, VP share logit
        self.head_trunk = nn.Linear(hidden // 2, _HEAD_WIDTH)
        self.head_player = nn.Linear(player, _HEAD_WIDTH)
        self.head_out = nn.Linear(_HEAD_WIDTH, 1 + PLAYER_COUNT + 1)
        self.aux = nn.ModuleDict({"rounds_left": nn.Linear(hidden // 2, 1)}) if aux_heads else None
        self.placements_trained = False

        self.policy_query = nn.Linear(hidden // 2, policy_types * policy_dim) if policy_types > 0 else None
        self.policy_embeddings = nn.Embedding(policy_vocabulary, policy_dim) if policy_types > 0 else None
        self.policy_types, self.policy_dim = policy_types, policy_dim
        # The hybrid head (location_policy.py) replaces query and embeddings: the token readout plus scorers that read the
        # codes of the place a move names. The export puts its place table after its queries (export_onnx.py).
        self.policy_location = None
        if policy_head not in ("token", "hybrid"):
            raise ValueError(f"unknown policy head {policy_head!r}")
        if policy_types > 0 and policy_head == "hybrid":
            if policy_layout is None:
                raise ValueError("the hybrid policy head needs the token layout (policy_layout.json)")
            self.policy_query, self.policy_embeddings = None, None
            self.policy_location = LocationPolicyHead(policy_layout, hidden // 2, policy_types, policy_vocabulary, widths,
                                                      dim=policy_dim, residual=True)

    def symmetrize_normalization(self):
        """Mean and scale averaged over the players' copies of each feature, so they are the same for every player"""
        if self.input_mean is not None and self.relative_seats:
            self.input_mean.copy_(self.input_mean[self.rotation].mean(dim=0))
            self.input_scale.copy_(self.input_scale[self.rotation].mean(dim=0))

    def _normalize(self, x):
        return x if self.input_mean is None else (x - self.input_mean) * self.input_scale

    def _acting(self, raw):
        """Index of the player to act [batch] (player 0 if none is set)"""
        return raw[:, _TURN_PLAYER:_TURN_PLAYER + PLAYER_COUNT].float().argmax(dim=1)

    def encode(self, x, raw=None):
        """The trunk's input, the players' encodings in relative order and the frame: the absolute seat of relative
        player 0 (the player to act, or 0 without relative seats)"""
        parts = self._encode_parts(x, raw)
        return parts["trunk_in"], parts["player_code"], parts["frame"]

    def policy_parts(self, x, raw=None):
        """What a policy head can read (location_policy.py): the trunk's features, the codes of every land tile (in
        LAND_TILES order), intersection, edge and player (players in the encoding's order: relative player p is
        absolute seat frame + p), the frame and the player to act"""
        parts = self._encode_parts(x, raw)
        parts["features"] = self.trunk(F.pad(parts.pop("trunk_in"), (0, self.trunk_padding)))
        return parts

    def _first_codes(self, x, raw=None):
        """The encoders' first round: the codes from each element's own features and its direct neighbors (with
        --encoder-extras reach also the reach of every player), and what the rest of the encoding needs"""
        raw = x if raw is None else raw
        normalized = self._normalize(x)
        acting = self._acting(raw)
        frame = acting if self.relative_seats else torch.zeros_like(acting)
        relative = normalized.gather(1, self.rotation[frame])
        padded = F.pad(relative, (0, 1))
        tiles, intersections, edges = padded[:, self.tiles], padded[:, self.intersections], padded[:, self.edges]
        players = padded[:, self.players]

        # Production per tile and resource (type times pips), from the unnormalized numbers; tiles have no owner
        raw_tiles = raw[:, self.tiles].float()
        number = torch.round(raw_tiles[..., _TILE_TYPES] * 10 + 2)
        pips = (6 - (7 - number).abs()).clamp(min=0) * raw_tiles[..., _TILE_TYPES + 1] / 36
        production = raw_tiles[..., :_TILE_TYPES] * pips[..., None]
        robber = torch.round(raw[:, _ROBBER_Y].float()) * CLASSIC_MAP_WIDTH + torch.round(raw[:, _ROBBER_X].float())
        on_robber = (self.land_tiles[None, :].to(robber.dtype) == robber[:, None]).float()
        production, blocked, on_robber = (production.to(normalized.dtype), (production * on_robber[..., None]).to(normalized.dtype),
                                          on_robber.to(normalized.dtype))

        # Building and owner of each intersection as one joint one-hot, the owner of each edge's road
        buildings = (intersections[..., :_BUILDINGS, None] * intersections[..., None, _BUILDINGS:_BUILDINGS + _OWNERS]).flatten(2)
        roads = edges[..., 2:2 + _OWNERS]

        tile_in = torch.cat([tiles, on_robber[..., None], _aggregate(buildings, self.intersection_tiles)], dim=-1)
        intersection_in = [intersections, _aggregate(production, self.tile_intersections), _aggregate(blocked, self.tile_intersections),
                           _aggregate(buildings, self.intersection_neighbors), _aggregate(roads, self.edge_intersections)]
        edge_in = [edges, _aggregate(buildings, self.intersection_edges), _aggregate(roads, self.edge_neighbors)]
        if self.reach:
            steps, buildable = self._reach(intersections, roads)
            intersection_in.append(steps)
            edge_in.append(buildable)
        return {"tile_code": self.tile(tile_in), "intersection_code": self.intersection(torch.cat(intersection_in, dim=-1)),
                "edge_code": self.edge(torch.cat(edge_in, dim=-1)), "intersections": intersections, "edges": edges, "players": players,
                "relative": relative, "acting": acting, "frame": frame}

    def _reach(self, intersections, roads):
        """Per player (in the encoding's order) and intersection a one-hot over the free road steps to it: 0 on the own
        network (own buildings and the ends of own roads), 1, 2, or 3 and more, never through a foreign building. Per player
        and edge whether a road can be built there now (free and at the own network). Rules, not learned: from the
        building, owner and road one-hots, which the normalization leaves as they are."""
        owners = intersections[..., _BUILDINGS + 1:_BUILDINGS + _OWNERS] > 0.5          # [batch, 54, players]
        foreign = owners.any(dim=-1, keepdim=True) & ~owners
        free = roads[..., :1] > 0.5                                                      # [batch, 72, 1]
        own_roads = (roads[..., 1:] > 0.5).to(intersections.dtype)                       # [batch, 72, players]
        network = (owners | (_aggregate(own_roads, self.edge_intersections) > 0)) & ~foreign
        reached, frontier, levels = network, network, [network]
        for _ in range(2):
            # The free edges at the frontier, then their other ends
            active = (_aggregate(frontier.to(intersections.dtype), self.intersection_edges) > 0) & free
            new = (_aggregate(active.to(intersections.dtype), self.edge_intersections) > 0) & ~reached
            levels.append(new)
            reached = reached | new
            # A foreign building can be reached but not passed
            frontier = new & ~foreign
        levels.append(~reached)
        steps = torch.stack(levels, dim=-1).flatten(2)                                   # players one after another
        buildable = (_aggregate(network.to(intersections.dtype), self.intersection_edges) > 0) & free
        return steps.to(intersections.dtype), buildable.to(intersections.dtype)

    def _encode_parts(self, x, raw=None):
        first = self._first_codes(x, raw)
        tile_code, intersection_code, edge_code = first["tile_code"], first["intersection_code"], first["edge_code"]
        intersections, edges, players = first["intersections"], first["edges"], first["players"]
        relative, acting, frame = first["relative"], first["acting"], first["frame"]
        if self.pooled_context:
            # Mean and maximum of every kind of code, the same bias for every code of a kind
            pooled = torch.cat([torch.cat([code.mean(dim=1), code.amax(dim=1)], dim=-1) for code in (tile_code, intersection_code, edge_code)], dim=-1)
            tile_code = tile_code + self.pool_tile(pooled)[:, None, :]
            intersection_code = intersection_code + self.pool_intersection(pooled)[:, None, :]
            edge_code = edge_code + self.pool_edge(pooled)[:, None, :]
        if self.second_hop:
            # Every code sees its neighbors' codes: an intersection those of its neighbors, edges and tiles, an edge those
            # of its ends and neighbor edges, a tile those of its corners
            intersection_next = intersection_code + self.hop_intersection(torch.cat(
                [intersection_code, _aggregate(intersection_code, self.intersection_neighbors), _aggregate(edge_code, self.edge_intersections),
                 _aggregate(tile_code, self.tile_intersections)], dim=-1))
            edge_next = edge_code + self.hop_edge(torch.cat(
                [edge_code, _aggregate(intersection_code, self.intersection_edges), _aggregate(edge_code, self.edge_neighbors)], dim=-1))
            tile_code = tile_code + self.hop_tile(torch.cat([tile_code, _aggregate(intersection_code, self.intersection_tiles)], dim=-1))
            intersection_code, edge_code = intersection_next, edge_next

        # Each player's encoding plus the sum of what it owns on the board
        owned_intersections = intersections[..., _BUILDINGS + 1:_BUILDINGS + _OWNERS].transpose(1, 2) @ intersection_code
        owned_edges = edges[..., 3:2 + _OWNERS].transpose(1, 2) @ edge_code
        player_code = self.player(players)
        player_code = player_code + self.player_mix(torch.cat([player_code, owned_intersections, owned_edges], dim=-1))

        trunk_in = torch.cat([tile_code.flatten(1), intersection_code.flatten(1), edge_code.flatten(1), player_code.flatten(1),
                              relative[:, self.global_features],
                              (acting[:, None] == torch.arange(PLAYER_COUNT, device=acting.device)[None, :]).to(relative.dtype)], dim=1)
        return {"trunk_in": trunk_in, "tile_code": tile_code, "intersection_code": intersection_code, "edge_code": edge_code,
                "player_code": player_code, "frame": frame, "acting": acting}

    def forward_all(self, x, raw=None):
        """Value logits and, if present, the outputs of the aux heads and the policy queries, in absolute seat order"""
        parts = self._encode_parts(x, raw)
        trunk_in, player_code, frame = parts["trunk_in"], parts["player_code"], parts["frame"]
        features = self.trunk(F.pad(trunk_in, (0, self.trunk_padding)))
        per_player = self.head_out(F.gelu(self.head_trunk(features)[:, None, :] + self.head_player(player_code)))
        # Absolute player p is relative player p - frame
        source = (torch.arange(PLAYER_COUNT, device=frame.device)[None, :] - frame[:, None]) % PLAYER_COUNT

        def absolute(values):
            return values.gather(1, source.view(*source.shape, *[1] * (values.dim() - 2)).expand_as(values))

        outputs = {"logits": absolute(per_player[..., 0])}
        if self.aux is not None:
            outputs["placements"] = absolute(per_player[..., 1:1 + PLAYER_COUNT])
            outputs["vp_shares"] = absolute(per_player[..., 1 + PLAYER_COUNT])
            outputs["rounds_left"] = self.aux["rounds_left"](features).squeeze(-1)
        if self.policy_query is not None:
            outputs["policy_query"] = self.policy_query(features).view(-1, self.policy_types, self.policy_dim)
        elif self.policy_location is not None:
            # What the hybrid head reads per row, in place of a query: the features and the codes
            outputs["policy_query"] = {"features": features, "tile_code": parts["tile_code"], "intersection_code": parts["intersection_code"],
                                       "edge_code": parts["edge_code"], "player_code": player_code, "frame": frame, "acting": parts["acting"]}
        return outputs

    def forward(self, x):
        return self.forward_all(x)["logits"]

    def policy_logits(self, query, rows, tokens, weights):
        """Logits of the moves, one after another, as in StateValueNet (query: the policy_query output of forward_all)"""
        # getattr: the formula is shared with the MLP (StateValueNet), which has no hybrid head
        if getattr(self, "policy_location", None) is not None:
            return self.policy_location(query, rows, tokens, weights)
        # Per move the weighted sum of its token embeddings (empty tokens weigh 0)
        embedded = (self.policy_embeddings(tokens.clamp(min=0)) * (weights * (tokens >= 0))[..., None]).sum(dim=1)
        # Dot product with its row's query for its move type
        return (query[rows, tokens[:, 0].clamp(min=0)] * embedded).sum(dim=-1)
