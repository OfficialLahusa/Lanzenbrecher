using Common;
using Common.Actions;
using System.Numerics;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;
using Tile = Common.Tile;

namespace Simulation
{
    /// <summary>
    /// Who looks at the game in the web client and how: the seat whose hidden information the screen shows (null everything,
    /// -1 nobody's, as the C# client's Viewer), the mode, Spectate mode's chosen view, the seat a human plays here (its moves
    /// count as the human's), and the top bar's text about the connection
    /// </summary>
    public sealed record WebViewer(int? Viewer, string Mode = "play", int? SpectateObserver = null, int? HumanSeat = null,
        string Network = "Online", byte[]? NetworkDot = null, string?[]? SeatNames = null);

    /// <summary>
    /// The web client's view of a game: everything it draws from, as JSON in the same form the C# client writes with
    /// --export-view (GameScreen.ExportView), built from a client's copy of the match (ClientGame) by the C# client's rules
    /// for what a viewer may see. The server sends it to each browser after every change.
    /// </summary>
    public static class WebView
    {
        private const int Players = 4;

        private static JsonArray Point(Vector2 p) => [Math.Round(p.X, 3), Math.Round(p.Y, 3)];

        private static JsonArray Rgba(byte r, byte g, byte b, byte a = 255) => [r, g, b, a];

        public static int ActingPlayer(GameState state) => Match.ActingPlayerOf(state);

        public static JsonObject Build(ClientGame game, WebViewer who)
        {
            GameState state = game.Record.State;
            // Once the game has ended the screen shows everything, to players and spectators alike (GameScreen.Viewer)
            if (state.HasEnded) who = who with { Viewer = null };
            int? observer = ShownObserver(state, who);
            // The position as the shown observer knows it: the full one, or its view from the trackers (a seat's own record
            // follows its view already)
            GameState shown = observer is int seen && game.Beliefs is RecordBeliefs beliefs && !state.HasEnded ? beliefs.View(state, seen) : state;
            int? human = HumanToAct(game, who);

            return new JsonObject
            {
                ["version"] = 1,
                // A new number for every change of position, when the page drops the human's input (GameScreen._stateVersion)
                ["stateVersion"] = game.Version,
                ["mode"] = who.Mode,
                ["board"] = BoardView(state.Board, RolledTiles(game.Record)),
                ["topBar"] = new JsonObject { ["network"] = who.Network, ["networkDot"] = who.NetworkDot is byte[] dot ? Rgba(dot[0], dot[1], dot[2], dot[3]) : Rgba(111, 128, 168) },
                ["seats"] = SeatsView(game, who, state, shown, observer),
                ["banner"] = BannerView(game, who, state, human),
                // The log hides what the shown observer doesn't know (EventLog.Viewer)
                ["log"] = new JsonObject { ["round"] = state.Turn.RoundCounter, ["lines"] = LogView(game, observer is int o ? Math.Max(o, BeliefTracker.Public) : null) },
                ["bank"] = BankView(state),
                ["actions"] = ActionsView(state, who, human),
                ["roll"] = RollView(game, state, who),
                // How often each total from 2 to 12 was rolled this game, for the dice's chart (GameScreen._rollDistribution)
                ["rollCounts"] = RollCounts(game.Record),
                // Every seat the game waits on (several while sevens are discarded): a room gives each the turn's grace
                ["waitingOn"] = new JsonArray([.. Enumerable.Range(0, state.Players.Length).Where(p => !state.HasEnded && state.CanPlayerAct(p)).Select(p => (JsonNode)p)]),
                // The history's length and what its latest moves do on screen, as the shown observer may know it (WebEffects)
                ["history"] = game.Record.History.Count,
                ["effects"] = WebEffects.Latest(game.Record, observer is int seenBy ? Math.Max(seenBy, BeliefTracker.Public) : null),
                ["hand"] = HandView(state, who),
                // The human's moves now (WebMoves), and an open trade offer, which everyone sees
                ["legal"] = human is int p ? WebMoves.Legal(state, p) : null,
                ["pendingTrade"] = state.Turn.PendingTrade is TradeOffer offer ? TradeView(offer) : null,
                ["end"] = state.HasEnded ? EndView(state, game.Seats[state.Turn.PlayerIndex] == SeatKind.Human ? who.SeatNames?[state.Turn.PlayerIndex] ?? "a human" : Simulation.Seats.Name(game.Seats[state.Turn.PlayerIndex])) : null,
            };
        }

        /// <summary>
        /// The end of a game: the winner, the rounds, who played the winner, and every seat's points by where they came from,
        /// highest first (GameScreen.DrawEndScreen)
        /// </summary>
        public static JsonObject EndView(GameState state, string winnerPlayedBy)
        {
            JsonArray rows = [];
            foreach (int seat in Enumerable.Range(0, state.Players.Length).OrderByDescending(s => state.Players[s].VictoryPoints.Total))
            {
                VictoryPointTracker vp = state.Players[seat].VictoryPoints;
                rows.Add(new JsonObject
                {
                    ["seat"] = seat,
                    ["total"] = vp.Total,
                    ["settlements"] = vp.SettlementPoints,
                    ["cities"] = vp.CityPoints / 2,
                    ["victoryPointCards"] = vp.DevelopmentCardPoints,
                    ["longestRoad"] = vp.LongestRoadPoints > 0,
                    ["largestArmy"] = vp.LargestArmyPoints > 0,
                });
            }
            return new JsonObject { ["winner"] = state.Turn.PlayerIndex, ["rounds"] = state.Turn.RoundCounter, ["playedBy"] = winnerPlayedBy, ["rows"] = rows };
        }

        private static JsonObject Cards(CardSet<ResourceCardType> cards)
        {
            JsonObject json = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) json[type.ToString()] = cards.Get(type);
            return json;
        }

        /// <summary>
        /// An open trade offer: who offers what for what, each seat's answer so far, who answers next
        /// </summary>
        public static JsonObject TradeView(TradeOffer offer) => new()
        {
            ["offerer"] = offer.Offerer,
            ["give"] = Cards(offer.Give),
            ["get"] = Cards(offer.Get),
            ["responses"] = new JsonArray([.. offer.Responses.Select(r => (JsonNode)r.ToString())]),
            ["next"] = offer.NextResponder,
            // The counteroffers, in the offerer's terms: what it would give and get
            ["counters"] = new JsonArray([.. offer.Counters.Select(c => (JsonNode)new JsonObject { ["player"] = (int)c.Player, ["give"] = Cards(c.Give), ["get"] = Cards(c.Get) })]),
        };

        /// <summary>
        /// Whose knowledge the panels show (GameScreen.ShownObserver): in Play mode the viewer's, in Spectate mode its chosen
        /// view, in Edit mode everything
        /// </summary>
        private static int? ShownObserver(GameState state, WebViewer who) => who.Mode switch
        {
            "play" => who.Viewer is int viewer ? Math.Max(viewer, BeliefTracker.Public) : null,
            "spectate" => who.SpectateObserver,
            _ => null
        };

        private static int? HumanToAct(ClientGame game, WebViewer who)
        {
            if (who.Mode != "play" || game.ThinkingSeat != null) return null;
            int acting = ActingPlayer(game.Record.State);
            return acting >= 0 && acting == who.HumanSeat && game.Seats[acting] == SeatKind.Human ? acting : null;
        }

        /// <summary>
        /// The tiles that paid out at the turn's roll, ringed until the turn ends or an edit or undo comes (GameScreen.ShowRollEffects):
        /// the tiles with the rolled number the robber doesn't block, none after a seven
        /// </summary>
        public static List<int> RolledTiles(GameRecord record)
        {
            for (int i = record.History.Count - 1; i >= 0; i--)
            {
                switch (record.History[i].Action)
                {
                    case null:
                    case EndTurnAction:
                        return [];
                    case RollAction roll when roll.History != null:
                        Board board = record.State.Board;
                        int total = roll.History.RollResult.Total;
                        return Enumerable.Range(0, board.Map.Length).Where(t => board.Map.Values[t].HasYield() && board.Map.Values[t].Number == total
                            && !board.HasRobber(board.Map.Values[t])).ToList();
                }
            }
            return [];
        }

        public static JsonObject BoardView(Board board, IEnumerable<int> rolled)
        {
            BoardLayout geometry = new(board);
            JsonArray tiles = [];
            for (int x = 0; x < board.Map.Width; x++)
            {
                for (int y = 0; y < board.Map.Height; y++)
                {
                    Tile tile = board.Map.GetTile(x, y);
                    tiles.Add(new JsonObject
                    {
                        ["x"] = x,
                        ["y"] = y,
                        ["type"] = tile.Type.ToString(),
                        ["number"] = tile.HasYield() ? tile.Number : null,
                        ["pips"] = tile.HasYield() ? tile.YieldPoints : 0,
                        ["center"] = Point(geometry.TileCenter(x, y)),
                    });
                }
            }

            JsonArray ports = [];
            foreach (Port port in board.Ports)
            {
                (float left, float right) = BoardLayout.PortAngles(port);
                ports.Add(new JsonObject
                {
                    ["type"] = port.Type.ToString(),
                    ["center"] = Point(geometry.TileCenter(port.AnchorTileX, port.AnchorTileY)),
                    ["leftAngle"] = left,
                    ["rightAngle"] = right,
                });
            }

            JsonArray roads = [];
            foreach (Edge edge in board.Edges)
            {
                if (board.GetRoad(edge.Index) == Edge.BuildingType.None) continue;
                var p = geometry.RoadPoints(edge);
                roads.Add(new JsonObject
                {
                    ["owner"] = board.GetRoadOwner(edge.Index),
                    ["left"] = Point(p.left),
                    ["right"] = Point(p.right),
                    ["leftInset"] = Point(p.leftInset),
                    ["rightInset"] = Point(p.rightInset),
                    ["leftOutset"] = Point(p.leftOutset),
                    ["rightOutset"] = Point(p.rightOutset),
                });
            }

            JsonArray buildings = [];
            foreach (Intersection intersection in board.Intersections)
            {
                Intersection.BuildingType building = board.GetBuilding(intersection.Index);
                if (building is not (Intersection.BuildingType.Settlement or Intersection.BuildingType.City)) continue;
                buildings.Add(new JsonObject
                {
                    ["type"] = building.ToString(),
                    ["owner"] = board.GetBuildingOwner(intersection.Index),
                    ["center"] = Point(geometry.IntersectionCenter(intersection)),
                });
            }

            return new JsonObject
            {
                ["sideLength"] = geometry.SideLength,
                ["borderWidth"] = geometry.BorderWidth,
                ["width"] = board.Map.Width,
                ["height"] = board.Map.Height,
                ["tiles"] = tiles,
                ["ports"] = ports,
                ["roads"] = roads,
                ["buildings"] = buildings,
                ["robber"] = board.Robber != null ? Point(geometry.TileCenter(board.Robber)) : null,
                ["rolled"] = new JsonArray([.. rolled.Select(t => (JsonNode)Point(geometry.TileCenter(board.Map.Values[t])))]),
            };
        }

        private static string? SeatTag(ClientGame game, GameState state, int seat, bool isActing)
        {
            if (state.HasEnded) return seat == state.Turn.PlayerIndex ? "WINNER" : null;
            if (!isActing) return null;
            if (state.Turn.MustDiscard) return "DISCARDING";
            if (game.ThinkingSeat == seat) return "THINKING";
            return "ON TURN";
        }

        private static JsonArray SeatsView(ClientGame game, WebViewer who, GameState state, GameState shown, int? observer)
        {
            int acting = ActingPlayer(state);
            JsonArray seats = [];
            for (int seat = 0; seat < Players; seat++)
            {
                PlayerState player = state.Players[seat];
                PlayerState view = shown.Players[seat];
                // How a hand is shown: every card, the confirmed cards and the unknown ones, or only its size
                bool fullHand = observer == null || observer == seat;
                bool tracked = !fullHand && observer >= 0 && (who.Mode == "spectate" || state.Settings.ShowTrackedCards);
                bool hiddenVisible = observer == null || observer == seat;
                // A room's human seat by its member's name, any other by who plays it
                string seatName = game.Seats[seat] == SeatKind.Human && who.SeatNames?[seat] is string member ? member : Simulation.Seats.Name(game.Seats[seat]);
                string whoText = who.Viewer == seat ? $"{GameLog.PlayerName(seat)}, human" : seatName;
                if (who.Mode == "spectate" && game.Seats[seat] == SeatKind.Human) whoText = "Human (stand-in agent)";

                JsonObject resources = [];
                foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes.Append(ResourceCardType.Unknown))
                    resources[type.ToString()] = view.ResourceCards.Get(type);
                JsonArray development = [];
                foreach (DevelopmentCardType type in CardSet<DevelopmentCardType>.Values)
                {
                    uint count = view.DevelopmentCards.Get(type);
                    if (count > 0) development.Add(new JsonObject { ["type"] = type.ToString(), ["count"] = count, ["new"] = view.NewDevelopmentCards.Get(type) });
                }

                seats.Add(new JsonObject
                {
                    ["name"] = who.Viewer == seat ? "You" : GameLog.PlayerName(seat),
                    ["who"] = whoText,
                    ["tag"] = SeatTag(game, state, seat, seat == acting),
                    ["acting"] = seat == acting,
                    ["selected"] = false,
                    ["victoryPoints"] = player.VictoryPoints.Total - (hiddenVisible ? 0 : player.VictoryPoints.DevelopmentCardPoints),
                    ["victoryPointGoal"] = state.Settings.VictoryPoints,
                    ["hand"] = new JsonObject { ["count"] = view.ResourceCards.Count(), ["shown"] = fullHand || tracked, ["cards"] = resources },
                    ["development"] = new JsonObject { ["count"] = view.DevelopmentCards.Count(), ["shown"] = fullHand, ["cards"] = development },
                    ["knights"] = view.PlayedKnights,
                    ["largestArmy"] = view.VictoryPoints.LargestArmyPoints > 0,
                    ["roadLength"] = view.LongestRoadLength,
                    ["longestRoad"] = view.VictoryPoints.LongestRoadPoints > 0,
                    ["winChance"] = null,
                });
            }
            return seats;
        }

        /// <summary>
        /// The prompt for a human on turn (GameScreen.HumanPrompt), without the client's open dialog or build mode, which the
        /// web client adds itself
        /// </summary>
        public static string HumanPrompt(GameState state, int player)
        {
            List<Action> legal = state.HasEnded ? [] : LegalActionProvider.GetActionsForState(state, (sbyte)player);
            if (legal.Any(a => a is FirstInitialSettlementAction)) return "Place your first settlement";
            if (legal.Any(a => a is SecondInitialSettlementAction)) return "Place your second settlement";
            if (legal.Any(a => a is FirstInitialRoadAction or SecondInitialRoadAction)) return "Place a road next to it";
            if (legal.Any(a => a is DiscardAction)) return $"Discard {state.Players[player].ResourceCards.Count() / 2} cards";
            if (legal.Any(a => a is RobberAction)) return "Move the robber: pick a tile";
            if (state.Players[player].BuildingStock.FreeRoads > 0)
                return $"Place {state.Players[player].BuildingStock.FreeRoads} free road" + (state.Players[player].BuildingStock.FreeRoads > 1 ? "s" : "");
            if (legal.Any(a => a is RespondToTradeAction)) return "Answer the trade offer";
            if (legal.Any(a => a is ConfirmTradeAction or CancelTradeAction)) return "Pick a trade partner or withdraw the offer";
            if (legal.Any(a => a is RollAction)) return "Roll the dice";
            return "Build, trade or end your turn";
        }

        private static JsonObject BannerView(ClientGame game, WebViewer who, GameState state, int? human)
        {
            int acting = ActingPlayer(state);
            string headline, detail = "";
            int colorSeat = Math.Max(0, acting);
            if (state.HasEnded)
            {
                colorSeat = state.Turn.PlayerIndex;
                headline = $"{GameLog.PlayerName(colorSeat)} won the game";
                detail = $" with {state.Players[colorSeat].VictoryPoints.Total} victory points";
            }
            else if (human is int player)
            {
                headline = "Your turn";
                detail = " | " + HumanPrompt(state, player);
            }
            else if (game.ThinkingSeat is int thinking)
            {
                headline = $"{GameLog.PlayerName(thinking)} is thinking";
                string agent = game.Seats[thinking] == SeatKind.Human ? Simulation.Seats.Name(SeatKind.MCTSMedium) : Simulation.Seats.Name(game.Seats[thinking]);
                detail = $" ({agent})";
            }
            else if (who.Mode == "spectate" && game.Playback.Paused)
            {
                headline = "Paused";
                detail = acting >= 0 ? $", {GameLog.PlayerName(acting)} to move" : "";
            }
            else
            {
                headline = acting >= 0 ? $"{GameLog.PlayerName(acting)}'s turn" : "";
            }
            return new JsonObject
            {
                ["headline"] = headline,
                ["detail"] = detail,
                ["colorSeat"] = colorSeat,
                ["chip"] = null,
                ["thinking"] = game.ThinkingSeat != null,
            };
        }

        private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpper(text[0]) + text[1..];

        /// <summary>
        /// The log's lines as a viewer sees them (GameScreen.RebuildLogAndRollDistribution): the history replayed from its
        /// start, each move's sentences, an edit as one line. A history that doesn't replay gives the log's start and a line
        /// saying so, as in the client, instead of failing the whole view.
        /// </summary>
        public static JsonArray LogView(ClientGame game, int? viewer)
        {
            GameLog log = new();
            List<LogLine> lines = log.Start();
            string? failure = null;
            try
            {
                GameRecord record = game.Record;
                GameState replay;
                if (record.Start is GameState start) replay = new GameState(start);
                else
                {
                    replay = new GameState(record.State);
                    for (int i = record.History.Count - 1; i >= 0; i--)
                    {
                        if (record.History[i].Action is Action action) action.Clone().Revert(replay);
                        else replay = record.History[i].Edit!.Before;
                    }
                }
                foreach (HistoryEntry entry in record.History)
                {
                    if (entry.Action is Action action)
                    {
                        Action copy = action.Clone();
                        copy.Apply(replay);
                        lines.AddRange(log.Lines(copy, replay));
                    }
                    else
                    {
                        replay = entry.Edit!.After;
                        lines.Add(new LogLine(LogLineKind.Sentence, [new LogPiece("Edit: ", LogTone.Muted), new LogPiece(Capitalized(entry.Edit.Description), LogTone.Plain)]));
                    }
                }
            }
            catch (Exception e)
            {
                lines = new GameLog().Start();
                failure = $"Could not rebuild the log of this game: {e.Message}";
            }

            JsonArray json = [];
            foreach (LogLine line in lines)
            {
                switch (line.Kind)
                {
                    case LogLineKind.Separator:
                        json.Add(new JsonObject { ["separator"] = true });
                        break;
                    case LogLineKind.Round:
                        json.Add(new JsonObject { ["separator"] = true });
                        json.Add(new JsonObject { ["wrapped"] = $"Round {line.Round}", ["color"] = Rgba(201, 214, 245) });
                        json.Add(new JsonObject { ["separator"] = true });
                        break;
                    default:
                        JsonArray segments = [];
                        foreach (LogPiece piece in line.VisibleTo(viewer)) segments.Add(new JsonArray(piece.Text, ToneColor(piece)));
                        json.Add(new JsonObject { ["segments"] = segments });
                        break;
                }
            }
            if (failure != null) json.Add(new JsonObject { ["wrapped"] = failure, ["color"] = Rgba(255, 0, 0) });
            return json;
        }

        // The C# client's colors of the tones (Theme.TextSoft, TextMuted, PlayerTextColor)
        private static JsonArray ToneColor(LogPiece piece) => piece.Tone switch
        {
            LogTone.Muted => Rgba(159, 176, 216),
            LogTone.Player => piece.Player switch
            {
                0 => Rgba(111, 140, 255),
                1 => Rgba(255, 96, 96),
                2 => Rgba(62, 240, 62),
                3 => Rgba(254, 168, 1),
                _ => Rgba(255, 255, 255),
            },
            _ => Rgba(201, 214, 245),
        };

        private static JsonObject BankView(GameState state)
        {
            JsonObject resources = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) resources[type.ToString()] = state.ResourceBank.Get(type);
            return new JsonObject { ["resources"] = resources, ["development"] = state.DevelopmentBank.Count() };
        }

        private static JsonObject ActionsView(GameState state, WebViewer who, int? human)
        {
            List<Action> legal = human is int p && !state.HasEnded ? LegalActionProvider.GetActionsForState(state, (sbyte)p) : [];
            bool Has<T>() where T : Action => legal.Any(a => a is T);
            int player = human ?? (who.Viewer is int viewing && viewing >= 0 ? viewing : 0);
            bool freeRoads = human is int f && state.Players[f].BuildingStock.FreeRoads > 0;
            return new JsonObject
            {
                ["player"] = player,
                ["build"] = new JsonArray(
                    new JsonObject { ["available"] = Has<RoadAction>() && !freeRoads, ["active"] = false },
                    new JsonObject { ["available"] = Has<SettlementAction>(), ["active"] = false },
                    new JsonObject { ["available"] = Has<CityAction>(), ["active"] = false },
                    new JsonObject { ["available"] = Has<BuyDevelopmentCardAction>(), ["active"] = false }),
                ["canTrade"] = human is int t && (legal.Any(a => a is FourToOneTradeAction or ThreeToOneTradeAction or TwoToOneTradeAction)
                    || OfferTradeAction.IsTurnValid(state, t) && state.Players[t].ResourceCards.Count() > 0),
                ["canPlayDevelopment"] = legal.Any(a => a is KnightAction or RoadBuildingAction or YearOfPlentyAction or MonopolyAction),
                ["canEnd"] = Has<EndTurnAction>(),
                ["mustRoll"] = Has<RollAction>(),
            };
        }

        private static JsonArray RollCounts(GameRecord record)
        {
            int[] counts = new int[11];
            foreach (RollAction roll in record.History.Select(h => h.Action).OfType<RollAction>())
                if (roll.History is RollAction.RollActionHistory outcome) counts[outcome.RollResult.Total - 2]++;
            return new JsonArray([.. counts.Select(c => (JsonNode)c)]);
        }

        private static JsonObject RollView(ClientGame game, GameState state, WebViewer who)
        {
            IReadOnlyList<HistoryEntry> history = game.Record.History;
            bool anyRoll = history.Any(h => h.Action is RollAction);
            int roller = history.Select(h => h.Action).OfType<RollAction>().LastOrDefault()?.PlayerIndex ?? -1;
            bool label = !(state.Turn.RoundCounter == 0 && !anyRoll) && !(state.Turn.MustRoll && !anyRoll) && roller >= 0;
            return new JsonObject
            {
                ["who"] = label ? (who.Viewer == roller ? "You" : GameLog.PlayerName(roller)) : null,
                ["total"] = state.Turn.LastRoll.Total,
                ["dice"] = new JsonArray(state.Turn.LastRoll.First, state.Turn.LastRoll.Second),
                ["diceActive"] = state.Turn.MustRoll,
            };
        }

        private static JsonObject? HandView(GameState state, WebViewer who)
        {
            if (who.Mode != "play" || who.Viewer is not int seat || seat < 0) return null;
            PlayerState player = state.Players[seat];
            JsonObject resources = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) resources[type.ToString()] = player.ResourceCards.Get(type);
            JsonArray development = [];
            foreach (DevelopmentCardType type in CardSet<DevelopmentCardType>.Values)
            {
                uint count = player.DevelopmentCards.Get(type);
                if (count > 0) development.Add(new JsonObject { ["type"] = type.ToString(), ["count"] = count, ["new"] = player.NewDevelopmentCards.Get(type) });
            }
            BuildingStock stock = player.BuildingStock;
            return new JsonObject
            {
                ["seat"] = seat,
                ["cards"] = resources,
                ["development"] = development,
                ["stock"] = new JsonObject { ["roads"] = stock.RemainingRoads, ["settlements"] = stock.RemainingSettlements, ["cities"] = stock.RemainingCities },
            };
        }
    }
}
