using Common;
using Common.Actions;
using System.Numerics;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;
using Tile = Common.Tile;

namespace Simulation
{
    /// <summary>
    /// What the C# client shows when a move is applied (GameScreen: PlaySoundForAction, the placement's ring of
    /// BoardOverlay.ShowPlacement, ShowRollEffects and ShowCardEffects), as data for the web client: the sound, the ring on
    /// the placed piece or the robber, and the cards that fly with their start, target and delay. A card the viewer may not
    /// know flies face down, as the log hides it. The view carries the effects of its latest moves, each with its place in
    /// the history, so a page plays the ones it hasn't played yet, also when one view covers several moves.
    /// </summary>
    public static class WebEffects
    {
        // How many of the latest moves a view carries effects for (a slower page skips older ones, as they are done by now)
        public const int Recent = 8;

        private static JsonArray Point(Vector2 p) => [Math.Round(p.X, 3), Math.Round(p.Y, 3)];

        // Where a card flies from or to: a seat's hand, the bank's slot of a card, or a point of the board
        private static JsonObject Seat(int seat) => new() { ["seat"] = seat };
        private static JsonObject Bank(string card) => new() { ["bank"] = card };
        private static JsonObject At(Vector2 point) => new() { ["at"] = Point(point) };

        // A card's name: a resource by its type, a development card as "dev:" and its type, face down "hidden" or "hiddenDev"
        private static string Card(ResourceCardType type) => type == ResourceCardType.Unknown ? "hidden" : type.ToString();

        /// <summary>
        /// The effects of the latest moves of a record, as a viewer sees them (null: everything, after the game): their
        /// positions are those of the board as it was when each move was made. A history that doesn't replay gives none,
        /// as the log gives its start, instead of failing the whole view
        /// </summary>
        public static JsonArray Latest(GameRecord record, int? viewer)
        {
            IReadOnlyList<HistoryEntry> history = record.History;
            int first = Math.Max(0, history.Count - Recent);
            JsonArray effects = [];
            try
            {
                GameState replay;
                int from;
                if (record.Start is GameState start)
                {
                    // A record that follows a seat's view: its moves can't be taken back from the view (a redacted steal
                    // whose card the seat had worked out), so the positions come forward from its start, as the log's do
                    replay = new GameState(start);
                    from = 0;
                }
                else
                {
                    // A full record: the moves of the window taken back, as far as an edit (the window's effects start after it)
                    replay = new GameState(record.State);
                    from = first;
                    for (int i = history.Count - 1; i >= first; i--)
                    {
                        if (history[i].Action is not Action action)
                        {
                            replay = history[i].Edit!.After;
                            from = i + 1;
                            break;
                        }
                        action.Clone().Revert(replay);
                    }
                }
                for (int i = from; i < history.Count; i++)
                {
                    if (history[i].Action is not Action action)
                    {
                        // An edit: what came before it doesn't play
                        replay = history[i].Edit!.After;
                        effects.Clear();
                        continue;
                    }
                    Action copy = action.Clone();
                    copy.Apply(replay);
                    if (i >= first) effects.Add(Of(i, copy, replay, viewer));
                }
            }
            catch (Exception)
            {
                return [];
            }
            return effects;
        }

        /// <summary>
        /// The effects of one move, made at place index of the history, in the position after it
        /// </summary>
        public static JsonObject Of(int index, Action action, GameState after, int? viewer)
        {
            Board board = after.Board;
            BoardLayout geometry = new(board);
            int player = action.PlayerIndex;
            JsonArray flights = [];
            float delay = 0;
            void Fly(string card, JsonObject from, JsonObject to, float step = 0.1f)
            {
                flights.Add(new JsonObject { ["card"] = card, ["from"] = from, ["to"] = to, ["delay"] = Math.Round(delay, 3) });
                delay += step;
            }
            void Pay(Func<ResourceCardType, JsonObject> to, params ResourceCardType[] cards)
            {
                foreach (ResourceCardType card in cards) Fly(Card(card), Seat(player), to(card), 0.08f);
            }
            // Trades with the bank go through the bank's slots, port trades through the port
            void BankTrade(ResourceCardType input, int ratio, ResourceCardType output, Func<ResourceCardType, JsonObject> place)
            {
                Pay(place, [.. Enumerable.Repeat(input, ratio)]);
                delay += 0.15f;
                Fly(Card(output), place(output), Seat(player));
            }
            Func<ResourceCardType, JsonObject> PortOf(Port.TradeType type) =>
                PortPosition(board, geometry, player, type) is Vector2 point ? _ => At(point) : card => Bank(card.ToString());
            bool Sees(params int[] players) => viewer is not int v || players.Contains(v);
            static IEnumerable<ResourceCardType> Each(CardSet<ResourceCardType> cards) =>
                CardTypeExtensions.ResourceTypes.SelectMany(type => Enumerable.Repeat(type, (int)cards.Get(type)));

            // The roll's yields: a card from its tile to the player per yield, as far as the bank paid it out (ShowRollEffects)
            if (action is RollAction roll && roll.History is RollAction.RollActionHistory outcome && !outcome.TriggeredRobber && outcome.AwardedYields != null)
            {
                uint[,] awarded = outcome.AwardedYields;
                uint[,] sent = new uint[awarded.GetLength(0), awarded.GetLength(1)];
                for (int tileIdx = 0; tileIdx < board.Map.Length; tileIdx++)
                {
                    Tile tile = board.Map.Values[tileIdx];
                    if (!tile.HasYield() || tile.Number != outcome.RollResult.Total || board.HasRobber(tile)) continue;
                    ResourceCardType resource = tile.Type.ToCardType();
                    int resourceIdx = CardSet<ResourceCardType>.ToInt(resource);
                    foreach (Intersection intersection in board.Adjacency.GetIntersections(tile))
                    {
                        if (!board.HasBuilding(intersection.Index)) continue;
                        int owner = board.GetBuildingOwner(intersection.Index);
                        int amount = board.GetBuilding(intersection.Index) == Intersection.BuildingType.City ? 2 : 1;
                        for (int i = 0; i < amount && sent[owner, resourceIdx] < awarded[owner, resourceIdx]; i++)
                        {
                            sent[owner, resourceIdx]++;
                            Fly(Card(resource), At(geometry.TileCenter(tile)), Seat(owner), 0.12f);
                        }
                    }
                }
                delay = 0;
            }

            // The move's own cards (ShowCardEffects)
            switch (action)
            {
                case SecondInitialSettlementAction settlement when settlement.History is { } placed:
                    {
                        List<Tile> tiles = [.. board.Adjacency.GetTiles(board.Intersections[settlement.IntersectionIndex]).Where(t => t.HasYield())];
                        foreach (ResourceCardType card in placed.InitialYields)
                        {
                            Tile? tile = tiles.FirstOrDefault(t => t.Type.ToCardType() == card);
                            if (tile == null) continue;
                            tiles.Remove(tile);
                            Fly(Card(card), At(geometry.TileCenter(tile)), Seat(player), 0.12f);
                        }
                        break;
                    }

                case RoadAction road when road.History is { WasFree: false }:
                    Pay(_ => At(Target(geometry, board, action)!.Value), ResourceCardType.Lumber, ResourceCardType.Brick);
                    break;

                case SettlementAction:
                    Pay(_ => At(Target(geometry, board, action)!.Value), ResourceCardType.Lumber, ResourceCardType.Brick, ResourceCardType.Wool, ResourceCardType.Grain);
                    break;

                case CityAction:
                    Pay(_ => At(Target(geometry, board, action)!.Value), ResourceCardType.Grain, ResourceCardType.Grain, ResourceCardType.Ore, ResourceCardType.Ore, ResourceCardType.Ore);
                    break;

                case BuyDevelopmentCardAction buy:
                    {
                        Pay(card => Bank(card.ToString()), ResourceCardType.Wool, ResourceCardType.Grain, ResourceCardType.Ore);
                        delay += 0.15f;
                        // Face down for whoever may not see it, also where the match sent the move redacted (an Unknown card)
                        DevelopmentCardType? drawn = buy.History?.DrawnType;
                        string card = Sees(player) && drawn is DevelopmentCardType type && type != DevelopmentCardType.Unknown ? $"dev:{type}" : "hiddenDev";
                        Fly(card, Bank("dev"), Seat(player));
                        break;
                    }

                case RobberAction robber when robber.History?.StolenCard is ResourceCardType stolen && robber.TargetPlayerIndex is sbyte victim:
                    {
                        // A card back for a steal the viewer didn't take part in, also where the match sent it redacted
                        string card = Sees(player, victim) ? Card(stolen) : "hidden";
                        delay = 0.2f;
                        Fly(card, Seat(victim), Seat(player));
                        break;
                    }

                case MonopolyAction monopoly when monopoly.History is { } taken:
                    foreach ((int victim, uint amount) in taken.TransferredCards)
                    {
                        for (int i = 0; i < amount; i++) Fly(Card(monopoly.ChosenType), Seat(victim), Seat(player), 0.08f);
                    }
                    break;

                case YearOfPlentyAction plenty:
                    Fly(Card(plenty.FirstChoice), Bank(plenty.FirstChoice.ToString()), Seat(player));
                    if (plenty.SecondChoice is ResourceCardType second) Fly(Card(second), Bank(second.ToString()), Seat(player));
                    break;

                case DiscardAction discard:
                    Pay(card => Bank(card.ToString()), [.. Each(discard.SelectedCards)]);
                    break;

                case FourToOneTradeAction trade:
                    BankTrade(trade.InputType, 4, trade.OutputType, card => Bank(card.ToString()));
                    break;

                case ThreeToOneTradeAction trade:
                    BankTrade(trade.InputType, 3, trade.OutputType, PortOf(Port.TradeType.Generic));
                    break;

                case TwoToOneTradeAction trade:
                    BankTrade(trade.InputType, 2, trade.OutputType, PortOf(Enum.Parse<Port.TradeType>(trade.InputType.ToString())));
                    break;

                case ConfirmTradeAction confirm when confirm.History?.TermsWith(confirm.Partner) is { } terms:
                    foreach (ResourceCardType card in Each(terms.give)) Fly(Card(card), Seat(player), Seat(confirm.Partner), 0.08f);
                    foreach (ResourceCardType card in Each(terms.get)) Fly(Card(card), Seat(confirm.Partner), Seat(player), 0.08f);
                    break;
            }

            return new JsonObject
            {
                ["index"] = index,
                ["player"] = player,
                ["sound"] = Sound(action),
                // The ring on the placed piece: the player's color, the robber's white (seat null)
                ["ring"] = Target(geometry, board, action) is Vector2 at
                    ? new JsonObject { ["at"] = Point(at), ["seat"] = action is RobberAction ? null : player }
                    : null,
                ["flights"] = flights,
            };
        }

        /// <summary>
        /// The client's sound for a move (GameScreen.PlaySoundForAction): the dice for a roll, the placing for a piece or the
        /// robber, none otherwise
        /// </summary>
        public static string? Sound(Action action) => action switch
        {
            RollAction => "dice",
            SettlementAction or CityAction or RoadAction or FirstInitialRoadAction or FirstInitialSettlementAction
                or SecondInitialRoadAction or SecondInitialSettlementAction or RobberAction => "place",
            _ => null,
        };

        /// <summary>
        /// Where a move puts a piece or the robber (GameScreen.TargetOf with BoardOverlay.Position), or null
        /// </summary>
        public static Vector2? Target(BoardLayout geometry, Board board, Action action) => action switch
        {
            FirstInitialSettlementAction a => geometry.IntersectionCenter(board.Intersections[a.IntersectionIndex]),
            SecondInitialSettlementAction a => geometry.IntersectionCenter(board.Intersections[a.IntersectionIndex]),
            SettlementAction a => geometry.IntersectionCenter(board.Intersections[a.IntersectionIndex]),
            CityAction a => geometry.IntersectionCenter(board.Intersections[a.IntersectionIndex]),
            FirstInitialRoadAction a => Middle(geometry, board.Edges[a.EdgeIndex]),
            SecondInitialRoadAction a => Middle(geometry, board.Edges[a.EdgeIndex]),
            RoadAction a => Middle(geometry, board.Edges[a.EdgeIndex]),
            RobberAction a => geometry.TileCenter(board.Map.Values[a.TargetTileIndex]),
            _ => null,
        };

        private static Vector2 Middle(BoardLayout geometry, Edge edge)
        {
            var points = geometry.RoadPoints(edge);
            return (points.left + points.right) / 2;
        }

        /// <summary>
        /// The label of a port of a type, preferring one the player has a building at (GameScreen.PortPosition); null if the
        /// board has none
        /// </summary>
        internal static Vector2? PortPosition(Board board, BoardLayout geometry, int player, Port.TradeType type)
        {
            Port? best = null;
            foreach (Port port in board.Ports.Where(p => p.Type == type))
            {
                best ??= port;
                Tile land = board.Adjacency.GetTile(board.Map.GetTile(port.AnchorTileX, port.AnchorTileY), port.AnchorDirection)!;
                (Intersection top, Intersection bottom) = board.Adjacency.GetIntersections(board.Adjacency.GetEdge(land, port.AnchorDirection.Mirror())!);
                if (new[] { top, bottom }.Any(i => board.HasBuilding(i.Index) && board.GetBuildingOwner(i.Index) == player))
                {
                    best = port;
                    break;
                }
            }
            return best == null ? null : geometry.TileCenter(best.AnchorTileX, best.AnchorTileY);
        }
    }
}
