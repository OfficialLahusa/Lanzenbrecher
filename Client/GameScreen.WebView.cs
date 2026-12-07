using Client.Logging;
using Common;
using Common.Actions;
using SFML.Graphics;
using SFML.System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;
using Tile = Common.Tile;

namespace Client
{
    /// <summary>
    /// The web client's view of a frame: everything the client draws from, as JSON (the board in map coordinates with the
    /// map view's center and size, the HUD's texts, counts and switches), so the web client can draw the same picture. The
    /// scripted screenshot writes it next to the PNG (--export-view), which is how the two are compared.
    /// </summary>
    public partial class GameScreen
    {
        /// <summary>
        /// Where the scripted screenshot also writes the frame's view, or null
        /// </summary>
        public string? ExportViewPath { get; set; }

        public void ExportView(string path)
        {
            File.WriteAllText(path, BuildView().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            // The match as a snapshot beside it (SCENE.snapshot.json), from which the server's WebView builds its view of the
            // same game, for the test that the two agree
            Simulation.SnapshotEvent snapshot = new(State, [.. History], [.. Redo], [.. Seats], _sim.Game.Playback, _sim.Game.AgentSettings);
            string snapshotPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path) + ".snapshot.json");
            File.WriteAllText(snapshotPath, Simulation.Protocol.Serialize(snapshot));
        }

        private static JsonArray Point(Vector2f p) => [Math.Round(p.X, 3), Math.Round(p.Y, 3)];

        private static JsonArray Rgba(Color c) => [c.R, c.G, c.B, c.A];

        private JsonObject BuildView()
        {
            return new JsonObject
            {
                ["version"] = 1,
                ["stateVersion"] = _stateVersion,
                ["display"] = new JsonArray(_window.Size.X, _window.Size.Y),
                ["uiScale"] = GUIImpl.UIScale,
                ["mode"] = _mode.ToString().ToLowerInvariant(),
                ["mapView"] = new JsonObject { ["center"] = Point(_mapView.Center), ["size"] = Point(_mapView.Size) },
                ["board"] = BoardView(),
                ["topBar"] = TopBarView(),
                ["seats"] = SeatsView(),
                ["banner"] = BannerView(),
                ["log"] = LogView(),
                ["bank"] = BankView(),
                ["actions"] = ActionsView(),
                ["roll"] = RollView(),
                // How often each total from 2 to 12 came, and whether a click on the dice pinned their chart (DrawRollChart)
                ["rollCounts"] = new JsonArray([.. Enumerable.Range(2, 11).Select(t => (JsonNode)(int)_rollDistribution[t])]),
                ["rollChartPinned"] = _rollChartPinned,
                ["hand"] = HandView(),
                // The human's moves and an open offer as the server sends them, and this screen's own input
                ["legal"] = HumanToAct is int human ? Simulation.WebMoves.Legal(State, human) : null,
                ["pendingTrade"] = State.Turn.PendingTrade is TradeOffer offer ? Simulation.WebView.TradeView(offer) : null,
                ["ui"] = InputView(),
                ["end"] = State.HasEnded ? Simulation.WebView.EndView(State, IsHuman(State.Turn.PlayerIndex) ? "a human" : SeatName(State.Turn.PlayerIndex)) : null,
            };
        }

        /// <summary>
        /// The human's input on this screen: the build mode, the open dialog with its choices, the ghosts' pulse
        /// </summary>
        private JsonObject InputView()
        {
            JsonObject discard = [];
            ResourceCardType[] types = [.. CardTypeExtensions.ResourceTypes];
            for (int i = 0; i < types.Length; i++) discard[types[i].ToString()] = _discardSelection[i];
            // Cards counted per resource in ResourceTypes order, by name
            JsonObject Cards(int[] counts)
            {
                JsonObject cards = [];
                for (int i = 0; i < types.Length; i++) cards[types[i].ToString()] = counts[i];
                return cards;
            }
            return new JsonObject
            {
                ["buildMode"] = _buildMode == BuildMode.None ? null : _buildMode.ToString().ToLowerInvariant(),
                ["dialog"] = _dialog switch
                {
                    Dialog.Discard => "discard",
                    Dialog.Victim => "victim",
                    Dialog.Trade => "trade",
                    Dialog.Offer => "offer",
                    Dialog.DevelopmentCard => "development",
                    Dialog.YearOfPlenty => "plenty",
                    Dialog.Monopoly => "monopoly",
                    Dialog.NewGame => "newgame",
                    _ => null
                },
                ["discard"] = discard,
                ["victimTile"] = _victimTile,
                ["tradeGive"] = _tradeGive?.ToString(),
                ["tradeGet"] = _tradeGet?.ToString(),
                ["plentyFirst"] = _plentyFirst?.ToString(),
                ["plentySecond"] = _plentySecond?.ToString(),
                ["pulseTime"] = _overlay.PulseTime,
                ["endDismissed"] = _endScreenDismissed,
                // The offer being put together (its cards and the seats addressed) and a counteroffer from the answering side
                ["offerGive"] = Cards(_offerGive),
                ["offerGet"] = Cards(_offerGet),
                ["offerTo"] = new JsonArray([.. Enumerable.Range(0, PLAYER_COUNT).Where(s => (_offerTo & (1 << s)) != 0).Select(s => (JsonNode)s)]),
                ["counter"] = _countering ? new JsonObject { ["give"] = Cards(_counterGive), ["get"] = Cards(_counterGet) } : null,
                // A fixed mouse (--mouse, device pixels) and how far each stack of the hand is lifted, for hover states
                ["mouse"] = GUIImpl.MouseOverride is Vector2i mouse ? new JsonArray(mouse.X, mouse.Y) : null,
                ["stackHover"] = StackHoverView(),
            };
        }

        /// <summary>
        /// The hand's stacks' hover by card type, counted as DrawHandPanel counts them
        /// </summary>
        private JsonObject StackHoverView()
        {
            JsonObject hover = [];
            int index = 0;
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) hover[type.ToString()] = _stackHover[index++];
            foreach (DevelopmentCardType type in CardSet<DevelopmentCardType>.Values) hover[type.ToString()] = _stackHover[index++];
            return hover;
        }

        private JsonObject BoardView()
        {
            Board board = State.Board;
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
                        ["center"] = Point(_renderer.GetTileCenter(x, y)),
                    });
                }
            }

            // A port: its tile, the angles of the two corners its bridges start from, its type
            JsonArray ports = [];
            foreach (Port port in board.Ports)
            {
                (Direction.Corner left, Direction.Corner right) = port.AnchorDirection.GetAdjacentCorners();
                ports.Add(new JsonObject
                {
                    ["type"] = port.Type.ToString(),
                    ["center"] = Point(_renderer.GetTileCenter(port.AnchorTileX, port.AnchorTileY)),
                    ["leftAngle"] = left.ToAngle(),
                    ["rightAngle"] = right.ToAngle(),
                });
            }

            // A road's six points as BoardRenderer.AppendRoad builds them: the edge's ends, each moved half a border inward
            // and outward along the neighboring edges, so roads meet in points
            JsonArray roads = [];
            float half = _renderer.BorderWidth / 2;
            foreach (Edge edge in board.Edges)
            {
                if (board.GetRoad(edge.Index) == Edge.BuildingType.None) continue;
                (Tile anchor, Direction.Tile anchorDir) = _renderer.GetEdgeAnchor(edge);
                (Direction.Corner leftCorner, Direction.Corner rightCorner) = anchorDir.GetAdjacentCorners();
                Vector2f center = _renderer.GetTileCenter(anchor);
                Vector2f left = center + _renderer.SideLength * ClientUtils.EulerAngleToVec2f(leftCorner.ToAngle());
                Vector2f right = center + _renderer.SideLength * ClientUtils.EulerAngleToVec2f(rightCorner.ToAngle());
                roads.Add(new JsonObject
                {
                    ["owner"] = board.GetRoadOwner(edge.Index),
                    ["left"] = Point(left),
                    ["right"] = Point(right),
                    ["leftInset"] = Point(left + ClientUtils.EulerAngleToVec2f(leftCorner.Mirror().ToAngle()) * half),
                    ["rightInset"] = Point(right + ClientUtils.EulerAngleToVec2f(rightCorner.Mirror().ToAngle()) * half),
                    ["leftOutset"] = Point(left + ClientUtils.EulerAngleToVec2f(leftCorner.Rotate(1).ToAngle()) * half),
                    ["rightOutset"] = Point(right + ClientUtils.EulerAngleToVec2f(rightCorner.Rotate(-1).ToAngle()) * half),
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
                    ["center"] = Point(_renderer.GetIntersectionCenter(intersection, board)),
                });
            }

            JsonArray rolled = [];
            foreach (int tileIdx in _overlay.RolledTiles) rolled.Add(Point(_renderer.GetTileCenter(board.Map.Values[tileIdx])));

            return new JsonObject
            {
                ["sideLength"] = _renderer.SideLength,
                ["borderWidth"] = _renderer.BorderWidth,
                ["width"] = board.Map.Width,
                ["height"] = board.Map.Height,
                ["tiles"] = tiles,
                ["ports"] = ports,
                ["roads"] = roads,
                ["buildings"] = buildings,
                ["robber"] = board.Robber != null ? Point(_renderer.GetTileCenter(board.Robber)) : null,
                ["rolled"] = rolled,
                ["rollAge"] = _overlay.RollAge == float.MaxValue ? null : _overlay.RollAge,
            };
        }

        private JsonObject TopBarView()
        {
            Color dot = _sim switch
            {
                Simulation.RemoteSimulation or Simulation.RoomSimulation => _sim.IsConnected ? new Color(80, 220, 120) : new Color(255, 96, 96),
                _ when _hostServer != null => new Color(80, 220, 120),
                _ => UI.Theme.TextFaint
            };
            return new JsonObject { ["network"] = NetworkStatus, ["networkDot"] = Rgba(dot) };
        }

        private JsonArray SeatsView()
        {
            int acting = ActingPlayer;
            int? viewer = Viewer;
            JsonArray seats = [];
            for (int seat = 0; seat < PLAYER_COUNT; seat++)
            {
                PlayerState player = State.Players[seat];
                PlayerState shown = Shown.Players[seat];
                (bool fullHand, bool tracked) = HandShown(seat);
                bool hiddenVisible = ShownObserver == null || ShownObserver == seat;
                string who = viewer == seat ? $"{UI.Theme.PlayerName(seat)}, human" : SeatName(seat);
                if (_mode == InteractionMode.Spectate && IsHuman(seat)) who = "Human (stand-in agent)";

                JsonObject resources = [];
                foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes.Append(ResourceCardType.Unknown))
                    resources[type.ToString()] = shown.ResourceCards.Get(type);
                JsonArray development = [];
                foreach (DevelopmentCardType type in CardSet<DevelopmentCardType>.Values)
                {
                    uint count = shown.DevelopmentCards.Get(type);
                    if (count > 0) development.Add(new JsonObject { ["type"] = type.ToString(), ["count"] = count, ["new"] = shown.NewDevelopmentCards.Get(type) });
                }

                seats.Add(new JsonObject
                {
                    ["name"] = viewer == seat ? "You" : UI.Theme.PlayerName(seat),
                    ["who"] = who,
                    ["tag"] = SeatTag(seat, seat == acting),
                    ["acting"] = seat == acting,
                    ["selected"] = _mode == InteractionMode.Edit && seat == _editPlayer,
                    ["victoryPoints"] = player.VictoryPoints.Total - (hiddenVisible ? 0 : player.VictoryPoints.DevelopmentCardPoints),
                    ["victoryPointGoal"] = State.Settings.VictoryPoints,
                    ["hand"] = new JsonObject { ["count"] = shown.ResourceCards.Count(), ["shown"] = fullHand || tracked, ["cards"] = resources },
                    ["development"] = new JsonObject { ["count"] = shown.DevelopmentCards.Count(), ["shown"] = fullHand, ["cards"] = development },
                    ["knights"] = shown.PlayedKnights,
                    ["largestArmy"] = shown.VictoryPoints.LargestArmyPoints > 0,
                    ["roadLength"] = shown.LongestRoadLength,
                    ["longestRoad"] = shown.VictoryPoints.LongestRoadPoints > 0,
                    ["winChance"] = _mode != InteractionMode.Play && WinChances() is float[] chances ? chances[seat] : null,
                });
            }
            return seats;
        }

        private JsonObject BannerView()
        {
            (string headline, string detail, int colorSeat, string? chip) = BannerContent();
            return new JsonObject
            {
                ["headline"] = headline,
                ["detail"] = detail,
                ["colorSeat"] = colorSeat,
                ["chip"] = chip,
                ["thinking"] = _sim.Game.ThinkingSeat != null,
            };
        }

        private JsonObject LogView()
        {
            // The log's lines as the viewer sees them: separators, and lines of colored pieces (plain lines wrap)
            EventLog.Viewer = ShownObserver is int shown ? Math.Max(shown, -1) : null;
            JsonArray lines = [];
            foreach (ILogEntry entry in _eventLog.Entries)
            {
                switch (entry)
                {
                    case SeparatorEntry:
                        lines.Add(new JsonObject { ["separator"] = true });
                        break;
                    case RoundEntry round:
                        // A separator, the round as a plain wrapped line, a separator
                        lines.Add(new JsonObject { ["separator"] = true });
                        lines.Add(new JsonObject { ["wrapped"] = round.GetText(), ["color"] = Rgba(UI.Theme.TextSoft) });
                        lines.Add(new JsonObject { ["separator"] = true });
                        break;
                    case SentenceEntry sentence:
                        JsonArray segments = [];
                        foreach ((string text, Color color) in sentence.VisibleSegments) segments.Add(new JsonArray(text, Rgba(color)));
                        lines.Add(new JsonObject { ["segments"] = segments });
                        break;
                    case ColoredStrEntry colored:
                        lines.Add(new JsonObject { ["wrapped"] = colored.GetText(), ["color"] = Rgba(colored.Color) });
                        break;
                    default:
                        lines.Add(new JsonObject { ["wrapped"] = entry.GetText(), ["color"] = Rgba(UI.Theme.TextSoft) });
                        break;
                }
            }
            return new JsonObject { ["round"] = State.Turn.RoundCounter, ["lines"] = lines };
        }

        private JsonObject BankView()
        {
            JsonObject resources = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) resources[type.ToString()] = State.ResourceBank.Get(type);
            return new JsonObject { ["resources"] = resources, ["development"] = State.DevelopmentBank.Count() };
        }

        private JsonObject ActionsView()
        {
            int? human = HumanToAct;
            int player = human ?? (Viewer is int viewing && viewing >= 0 ? viewing : 0);
            JsonArray buttons =
            [
                new JsonObject { ["available"] = human is int a && HasLegal<RoadAction>(a) && !PlacingFreeRoads(a), ["active"] = _buildMode == BuildMode.Road },
                new JsonObject { ["available"] = human is int b && HasLegal<SettlementAction>(b), ["active"] = _buildMode == BuildMode.Settlement },
                new JsonObject { ["available"] = human is int c && HasLegal<CityAction>(c), ["active"] = _buildMode == BuildMode.City },
                new JsonObject { ["available"] = human is int d && HasLegal<BuyDevelopmentCardAction>(d), ["active"] = false },
            ];
            return new JsonObject
            {
                ["player"] = player,
                ["build"] = buttons,
                ["canTrade"] = human is int t && (HasTrades(t) || CanOffer(t)),
                ["canPlayDevelopment"] = human is int dv && HasDevelopmentMoves(dv),
                ["canEnd"] = human is int e && HasLegal<EndTurnAction>(e),
                ["mustRoll"] = human is int r && HasLegal<RollAction>(r),
            };
        }

        private JsonObject RollView()
        {
            // As DrawRollLabel decides whether to show the label
            bool anyRoll = History.Any(h => h.Action is RollAction);
            int roller = History.Select(h => h.Action).OfType<RollAction>().LastOrDefault()?.PlayerIndex ?? -1;
            bool label = !(State.Turn.RoundCounter == 0 && !anyRoll) && !(State.Turn.MustRoll && !anyRoll) && roller >= 0;
            return new JsonObject
            {
                ["who"] = label ? (Viewer == roller ? "You" : UI.Theme.PlayerName(roller)) : null,
                ["total"] = State.Turn.LastRoll.Total,
                ["dice"] = new JsonArray(_diceWidget.RollResult.First, _diceWidget.RollResult.Second),
                ["diceActive"] = _diceWidget.Active,
            };
        }

        private JsonObject? HandView()
        {
            if (_mode != InteractionMode.Play || _curtainFor != null || Viewer is not int seat || seat < 0) return null;
            PlayerState player = State.Players[seat];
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
