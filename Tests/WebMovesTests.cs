using Common;
using Common.Actions;
using Simulation;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The web client's moves (Simulation.WebMoves): every legal move has a description the page can send that finds it
    /// again, a description finds nothing the position doesn't allow, and over the server a player's page plays its own
    /// moves while other pages can't
    /// </summary>
    public class WebMovesTests
    {
        private static JsonObject Cards(CardSet<ResourceCardType> cards)
        {
            JsonObject json = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) json[type.ToString()] = cards.Get(type);
            return json;
        }

        // The description the page sends for a move (null for moves the page doesn't make yet: its own offers)
        private static JsonObject? Describe(Action action) => action switch
        {
            RollAction => new() { ["kind"] = "roll" },
            EndTurnAction => new() { ["kind"] = "end" },
            BuyDevelopmentCardAction => new() { ["kind"] = "buy" },
            KnightAction => new() { ["kind"] = "knight" },
            RoadBuildingAction => new() { ["kind"] = "roadBuilding" },
            FirstInitialSettlementAction a => new() { ["kind"] = "settlement", ["index"] = a.IntersectionIndex },
            SecondInitialSettlementAction a => new() { ["kind"] = "settlement", ["index"] = a.IntersectionIndex },
            SettlementAction a => new() { ["kind"] = "settlement", ["index"] = a.IntersectionIndex },
            CityAction a => new() { ["kind"] = "city", ["index"] = a.IntersectionIndex },
            FirstInitialRoadAction a => new() { ["kind"] = "road", ["index"] = a.EdgeIndex },
            SecondInitialRoadAction a => new() { ["kind"] = "road", ["index"] = a.EdgeIndex },
            RoadAction a => new() { ["kind"] = "road", ["index"] = a.EdgeIndex },
            RobberAction a => new() { ["kind"] = "robber", ["index"] = a.TargetTileIndex, ["victim"] = a.TargetPlayerIndex },
            YearOfPlentyAction a => new() { ["kind"] = "plenty", ["first"] = a.FirstChoice.ToString(), ["second"] = a.SecondChoice?.ToString() },
            MonopolyAction a => new() { ["kind"] = "monopoly", ["type"] = a.ChosenType.ToString() },
            RespondToTradeAction a => new() { ["kind"] = "respond", ["accept"] = a.Accept },
            DiscardAction a => new() { ["kind"] = "discard", ["cards"] = Cards(a.SelectedCards) },
            _ when WebMoves.TradeOf(action) is (ResourceCardType give, ResourceCardType get, _) => new() { ["kind"] = "trade", ["give"] = give.ToString(), ["get"] = get.ToString() },
            _ => null
        };

        [Fact]
        public void EveryLegalMoveHasADescriptionThatFindsIt()
        {
            HashSet<Type> seen = [];
            foreach (int seed in new[] { 1, 2, 3 })
            {
                TestUtil.Seed(seed);
                GameState state = TestUtil.NewGame();
                TestUtil.PlayRandomGame(state, beforeApply: (s, _) =>
                {
                    int player = TestUtil.ActingPlayer(s);
                    foreach (Action legal in LegalActionProvider.GetActionsForState(s, (sbyte)player))
                    {
                        if (Describe(legal) is not JsonObject description) continue;
                        Action? found = WebMoves.Find(s, player, description);
                        Assert.NotNull(found);
                        Assert.True(found!.IsValidFor(s), $"{legal.GetType().Name} found an invalid move");
                        // A bank trade finds the best rate for its pair, the rest the very move
                        if (WebMoves.TradeOf(legal) is (ResourceCardType give, ResourceCardType get, int ratio))
                            Assert.True(WebMoves.TradeOf(found) is var t && t?.give == give && t?.get == get && t?.ratio <= ratio);
                        else
                            Assert.True(legal.IsSameDecision(found), $"{legal.GetType().Name} found {found.GetType().Name}");
                        seen.Add(legal.GetType());
                    }
                });
            }
            // The kinds of moves a game has were all checked (random games make no offers, so the answers have a test of their own)
            foreach (Type type in new[] { typeof(RollAction), typeof(EndTurnAction), typeof(SettlementAction), typeof(RoadAction), typeof(CityAction),
                typeof(RobberAction), typeof(DiscardAction), typeof(BuyDevelopmentCardAction), typeof(KnightAction), typeof(FourToOneTradeAction),
                typeof(FirstInitialSettlementAction), typeof(SecondInitialRoadAction) })
                Assert.True(seen.Contains(type), $"no {type.Name} came up in the games");
        }

        [Fact]
        public void AnAnswerToAnOfferIsFoundByItsDescription()
        {
            (GameState state, sbyte active) = FreeTradeTests.MainPhase(seed: 2);
            sbyte partner = FreeTradeTests.Seat(active, 1);
            state.Players[active].ResourceCards = FreeTradeTests.Cards((ResourceCardType.Lumber, 2));
            state.Players[partner].ResourceCards = FreeTradeTests.Cards((ResourceCardType.Ore, 2));
            FreeTradeTests.Play(state, new OfferTradeAction(active, FreeTradeTests.Cards((ResourceCardType.Lumber, 1)), FreeTradeTests.Cards((ResourceCardType.Ore, 1)), FreeTradeTests.To(partner)));
            foreach (bool accept in new[] { true, false })
            {
                Action? found = WebMoves.Find(state, partner, new JsonObject { ["kind"] = "respond", ["accept"] = accept });
                Assert.True(found is RespondToTradeAction r && r.Accept == accept && found.IsValidFor(state));
            }
            // Only the one asked answers, and the view lists that the answer is due and that it may accept
            Assert.Null(WebMoves.Find(state, FreeTradeTests.Seat(active, 2), new JsonObject { ["kind"] = "respond", ["accept"] = true }));
            Assert.True((bool)WebMoves.Legal(state, partner)["respond"]!);
            Assert.True((bool)WebMoves.Legal(state, partner)["accept"]!);

            // Without the asked cards it may only reject (the page's Accept button is off then)
            (GameState poor, sbyte offerer) = FreeTradeTests.MainPhase(seed: 2);
            sbyte asked = FreeTradeTests.Seat(offerer, 1);
            poor.Players[offerer].ResourceCards = FreeTradeTests.Cards((ResourceCardType.Lumber, 2));
            poor.Players[asked].ResourceCards = FreeTradeTests.Cards((ResourceCardType.Wool, 1));
            FreeTradeTests.Play(poor, new OfferTradeAction(offerer, FreeTradeTests.Cards((ResourceCardType.Lumber, 1)), FreeTradeTests.Cards((ResourceCardType.Ore, 1)), FreeTradeTests.To(asked)));
            Assert.True((bool)WebMoves.Legal(poor, asked)["respond"]!);
            Assert.False((bool)WebMoves.Legal(poor, asked)["accept"]!);
            Assert.Null(WebMoves.Find(poor, asked, new JsonObject { ["kind"] = "respond", ["accept"] = true }));
            Assert.NotNull(WebMoves.Find(poor, asked, new JsonObject { ["kind"] = "respond", ["accept"] = false }));
        }

        [Fact]
        public void ADescriptionFindsNothingThePositionDoesNotAllow()
        {
            TestUtil.Seed(4);
            GameState state = TestUtil.NewGame();
            int player = TestUtil.ActingPlayer(state);
            int legalSpot = LegalActionProvider.GetActionsForState(state, (sbyte)player).OfType<FirstInitialSettlementAction>().First().IntersectionIndex;
            Assert.NotNull(WebMoves.Find(state, player, new JsonObject { ["kind"] = "settlement", ["index"] = legalSpot }));

            // Another seat, a road before the settlement, a roll in the setup, a city without a settlement, an unknown kind
            Assert.Null(WebMoves.Find(state, (player + 1) % 4, new JsonObject { ["kind"] = "settlement", ["index"] = legalSpot }));
            Assert.Null(WebMoves.Find(state, player, new JsonObject { ["kind"] = "road", ["index"] = 0 }));
            Assert.Null(WebMoves.Find(state, player, new JsonObject { ["kind"] = "roll" }));
            Assert.Null(WebMoves.Find(state, player, new JsonObject { ["kind"] = "city", ["index"] = legalSpot }));
            Assert.Null(WebMoves.Find(state, player, new JsonObject { ["kind"] = "teleport" }));

            // Into the game, until a discard is due: the wrong number of cards, cards not in hand
            Assert.True(TestUtil.PlayUntil(state, s => s.Turn.MustDiscard));
            int discarding = TestUtil.ActingPlayer(state);
            CardSet<ResourceCardType> hand = state.Players[discarding].ResourceCards;
            uint required = hand.Count() / 2;
            JsonObject Discard(Func<ResourceCardType, uint> count) => new()
            {
                ["kind"] = "discard",
                ["cards"] = new JsonObject(CardTypeExtensions.ResourceTypes.Select(t => KeyValuePair.Create(t.ToString(), (JsonNode?)count(t)))),
            };
            uint left = required;
            Dictionary<ResourceCardType, uint> right = [];
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes)
            {
                right[type] = Math.Min(left, hand.Get(type));
                left -= right[type];
            }
            Assert.NotNull(WebMoves.Find(state, discarding, Discard(t => right[t])));
            Assert.Null(WebMoves.Find(state, discarding, Discard(t => t == CardTypeExtensions.ResourceTypes.First(r => right[r] > 0) ? right[t] - 1 : right[t])));
            Assert.Null(WebMoves.Find(state, discarding, Discard(t => hand.Get(t) + 1)));
            Assert.ThrowsAny<FormatException>(() => WebMoves.Find(state, discarding, new JsonObject { ["kind"] = "monopoly", ["type"] = "Unknown" }));
        }

        [Fact]
        public void TheYearOfPlentyPairsAreTheLegalOnes()
        {
            // Every position where Year of Plenty may be played lists exactly its legal pairs (the second card null where
            // the bank holds a single card), so the page offers no pair the bank can't pay
            int checkedPositions = 0;
            foreach (int seed in new[] { 1, 2, 3, 4, 5, 6, 7, 8 })
            {
                TestUtil.Seed(seed);
                GameState state = TestUtil.NewGame();
                TestUtil.PlayRandomGame(state, beforeApply: (s, _) =>
                {
                    int player = TestUtil.ActingPlayer(s);
                    List<string> legal = LegalActionProvider.GetActionsForState(s, (sbyte)player).OfType<YearOfPlentyAction>()
                        .Select(a => $"{a.FirstChoice}/{a.SecondChoice}").Order().ToList();
                    List<string> listed = WebMoves.Legal(s, player)["plenty"]!.AsArray()
                        .Select(pair => $"{(string)pair![0]!}/{(string?)pair[1]}").Order().ToList();
                    Assert.Equal(legal, listed);
                    if (legal.Count > 0) checkedPositions++;
                });
            }
            Assert.True(checkedPositions > 0, "Year of Plenty came up in no game");
        }

        [Fact]
        public void WithOneCardLeftInTheBankYearOfPlentyListsThatCardAlone()
        {
            // Random games never empty the bank this far, so the single card's listing has a position of its own
            TestUtil.Seed(120);
            GameState state = TestUtil.EmptyNormalTurn(0);
            state.DevelopmentBank.Remove(DevelopmentCardType.YearOfPlenty, 1);
            state.Players[0].DevelopmentCards.Add(DevelopmentCardType.YearOfPlenty, 1);
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) state.ResourceBank.Remove(type, state.ResourceBank.Get(type));
            state.ResourceBank.Add(ResourceCardType.Grain, 1);

            JsonArray pairs = WebMoves.Legal(state, 0)["plenty"]!.AsArray();
            Assert.Equal("[[\"Grain\",null]]", pairs.ToJsonString());
            // The page sends the pair as listed, and it finds the move
            Action? found = WebMoves.Find(state, 0, new JsonObject { ["kind"] = "plenty", ["first"] = "Grain", ["second"] = null });
            Assert.True(found is YearOfPlentyAction { FirstChoice: ResourceCardType.Grain, SecondChoice: null });
        }

        [Fact]
        public void TheListedPlacementsAreTheLegalOnesWhereTheyLie()
        {
            TestUtil.Seed(6);
            GameState state = TestUtil.NewGame();
            int player = TestUtil.ActingPlayer(state);
            JsonObject legal = WebMoves.Legal(state, player);
            BoardLayout geometry = new(state.Board);
            List<int> spots = LegalActionProvider.GetActionsForState(state, (sbyte)player).OfType<FirstInitialSettlementAction>().Select(a => a.IntersectionIndex).ToList();
            JsonArray placements = legal["placements"]!.AsArray();
            Assert.Equal(spots, placements.Select(p => (int)p!["index"]!));
            foreach (JsonNode? placement in placements)
            {
                System.Numerics.Vector2 center = geometry.IntersectionCenter(state.Board.Intersections[(int)placement!["index"]!]);
                Assert.Equal(Math.Round(center.X, 3), (double)placement["center"]![0]!);
                Assert.Equal(Math.Round(center.Y, 3), (double)placement["center"]![1]!);
                Assert.True((bool)placement["setup"]!);
            }
            Assert.False((bool)legal["roll"]!);
        }

        #region Over the server
        private static readonly SessionInfo Admin = new("admin", "Admin", Role.Admin, null);

        private static async Task<JsonNode> Receive(ClientWebSocket socket)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            using MemoryStream message = new();
            byte[] buffer = new byte[64 * 1024];
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, timeout.Token);
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            JsonNode received = JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!;
            // As the page does: a view is acknowledged, or the server sends no next one
            if ((string?)received["type"] == "view")
                await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type": "seen"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
            return received;
        }

        private static async Task<ClientWebSocket> Open(SimulationServer server, Hello hello)
        {
            ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{server.Port}");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}{Protocol.WebPath}"), CancellationToken.None);
            await Send(socket, Protocol.Serialize(hello));
            return socket;
        }

        private static Task Send(ClientWebSocket socket, string text) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

        private static string Move(JsonObject move) => new JsonObject { ["type"] = "move", ["move"] = move.DeepClone() }.ToJsonString();

        [Fact]
        public async Task APageWhoseTokenIsRevokedMovesNoMore()
        {
            // The server reads a closed page's last messages until the page answers its close, but plays none of them: a move
            // sent after the revocation's close never reaches the match
            Utils.Random.SeedCurrentThread(1);
            using Match match = new(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human]);
            await using SimulationServer server = await SimulationServer.StartAsync(match, new ServerConfig { Port = 0, AllowAnonymousSpectators = true });
            (TokenInfo info, string token) = server.CreateToken(Role.Player, 0, "Ann");
            using ClientWebSocket player = await Open(server, new Hello("Ann", token, Role.Player, 0, null));
            JsonNode view = (await Receive(player))["view"]!;
            int spot = (int)view["legal"]!["placements"]![0]!["index"]!;
            Assert.True(server.RevokeToken(info.Id));
            JsonNode closed = await Receive(player);
            while ((string?)closed["type"] != nameof(ClosedEvent)) closed = await Receive(player);
            Assert.Equal(WebSocketMessageType.Close, (await player.ReceiveAsync(new byte[1024], CancellationToken.None)).MessageType);
            // The move after the server's close, then the close answered
            await Send(player, Move(new JsonObject { ["kind"] = "settlement", ["index"] = spot }));
            await Task.Delay(500);
            await player.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            Assert.Empty(match.Record.History);
        }

        [Fact]
        public async Task APlayersPagePlaysItsOwnMovesAndNoOtherPageCan()
        {
            Utils.Random.SeedCurrentThread(1);
            using Match match = new(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human]);
            ServerConfig config = new() { Port = 0, Tokens = [new TokenEntry(ServerConfig.HashToken("seat1-secret"), Role.Player, 0)], AllowAnonymousSpectators = true };
            await using SimulationServer server = await SimulationServer.StartAsync(match, config);
            using ClientWebSocket player = await Open(server, new Hello("Ann", "seat1-secret", Role.Player, 0, null));
            using ClientWebSocket watcher = await Open(server, new Hello("Bob", null, Role.Spectator, null, null));
            JsonNode view = (await Receive(player))["view"]!;
            await Receive(watcher);

            // Seat 1 places its first settlement on a spot its view lists
            int spot = (int)view["legal"]!["placements"]![0]!["index"]!;
            JsonObject settle = new() { ["kind"] = "settlement", ["index"] = spot };
            // A watcher's move is refused by the web endpoint itself, never handed to the match (whose own refusal would read
            // differently)
            await Send(watcher, Move(settle));
            JsonNode refusal = await Receive(watcher);
            Assert.Equal("error", (string?)refusal["type"]);
            Assert.Equal("That move isn't possible now.", (string?)refusal["message"]);
            Assert.Empty(match.Record.History);

            await Send(player, Move(settle));
            JsonNode next = await Receive(player);
            while ((string?)next["type"] == "view" && next["view"]!["board"]!["buildings"]!.AsArray().Count == 0) next = await Receive(player);
            Assert.Equal("view", (string?)next["type"]);
            Assert.Equal(spot, match.Record.State.Board.Intersections.Single(i => match.Record.State.Board.GetBuilding(i.Index) != Intersection.BuildingType.None).Index);

            // The road comes next: another settlement now is refused, and so is a malformed description
            await Send(player, Move(settle));
            Assert.Equal("error", (string?)(await Receive(player))["type"]);
            await Send(player, Move(new JsonObject { ["kind"] = "monopoly", ["type"] = "Gold" }));
            Assert.Equal("error", (string?)(await Receive(player))["type"]);
            Assert.Single(match.Record.History);
        }
        #endregion
    }
}
