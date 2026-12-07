using Common;
using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The web client's view as the server builds it (Simulation.WebView) against the view the C# client wrote of the same
    /// game (Fixtures/Web, written by Client --scene NAME --seed 7 --export-view, with the match's snapshot beside it): the
    /// main scene in Orange's turn and the endgame scene after the game: the server's view of each game has to be the
    /// client's, part for part
    /// </summary>
    public class WebViewTests
    {
        private static JsonNode ClientView(string scene = "main") => JsonNode.Parse(File.ReadAllText(TestUtil.FixturePath("Web", $"{scene}.view.json")))!;

        private static ClientGame SceneGame(string scene = "main")
        {
            ClientGame game = new();
            game.Apply(Protocol.DeserializeEvent(File.ReadAllText(TestUtil.FixturePath("Web", $"{scene}.snapshot.json"))));
            return game;
        }

        // Orange is the human at this screen (Play mode), on turn in the main scene. After the game the client shows
        // everything (its Viewer is null once the game has ended): the server has to find that itself from the position.
        private static JsonObject ServerView(ClientGame game, string scene = "main", int? viewer = 3) =>
            WebView.Build(game, new WebViewer(Viewer: viewer, HumanSeat: 3, Network: "Local game"));

        private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

        [Theory]
        [InlineData("main", "seats")]
        [InlineData("main", "banner")]
        [InlineData("main", "log")]
        [InlineData("main", "bank")]
        [InlineData("main", "actions")]
        [InlineData("main", "roll")]
        [InlineData("main", "hand")]
        [InlineData("main", "legal")]
        [InlineData("main", "end")]
        [InlineData("endgame", "seats")]
        [InlineData("endgame", "banner")]
        [InlineData("endgame", "log")]
        [InlineData("endgame", "bank")]
        [InlineData("endgame", "roll")]
        [InlineData("endgame", "hand")]
        [InlineData("endgame", "end")]
        public void TheServersViewIsTheClients(string scene, string part)
        {
            // Through text both ways, so numbers compare as the JSON they are sent as
            JsonNode server = JsonNode.Parse(ServerView(SceneGame(scene), scene).ToJsonString())!;
            Assert.Equal(Text(ClientView(scene)[part]), Text(server[part]));
        }

        [Theory]
        [InlineData("main")]
        [InlineData("endgame")]
        public void TheServersBoardIsTheClients(string scene)
        {
            JsonObject client = ClientView(scene)["board"]!.AsObject();
            JsonObject server = JsonNode.Parse(ServerView(SceneGame(scene), scene).ToJsonString())!["board"]!.AsObject();
            // Everything but the age of the roll's rings, which each client times itself
            foreach ((string key, JsonNode? value) in client)
            {
                if (key == "rollAge") continue;
                Assert.Equal(Text(value), Text(server[key]));
            }
            Assert.Equal(client.Count - 1, server.Count);
        }

        [Fact]
        public void ThePartsTheTestComparesAreThere()
        {
            JsonNode client = ClientView();
            // The scene has the pieces each part's comparison stands on, so an empty part can't pass for an equal one
            Assert.Equal(9, client["board"]!["roads"]!.AsArray().Count);
            Assert.Equal(8, client["board"]!["buildings"]!.AsArray().Count);
            Assert.Equal(2, client["board"]!["rolled"]!.AsArray().Count);
            Assert.True(client["log"]!["lines"]!.AsArray().Count > 200);
            Assert.Equal("You", (string)client["seats"]![3]!["name"]!);
            // Blue's 8 cards, part of them tracked from public moves, shown only as a count (ShowTrackedCards is off)
            Assert.Equal(8u, (uint)client["seats"]![0]!["hand"]!["count"]!);
            Assert.False((bool)client["seats"]![0]!["hand"]!["shown"]!);
            Assert.Equal("Your turn", (string)client["banner"]!["headline"]!);
            Assert.True(client["legal"]!["placements"]!.AsArray().Count == 0 && (bool)client["legal"]!["end"]!);
            JsonNode end = ClientView("endgame")["end"]!;
            Assert.Equal(4, end["rows"]!.AsArray().Count);
            Assert.True((int)end["rows"]![0]!["total"]! >= 10);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(0)]
        [InlineData(BeliefTracker.Public)]
        [InlineData(null)]
        public void AfterTheGameEveryoneSeesEverything(int? viewer)
        {
            // A player of any seat and a spectator alike: every hand, every development card and every point in the panels and
            // the log, as the client shows them once the game is over
            JsonNode server = JsonNode.Parse(ServerView(SceneGame("endgame"), "endgame", viewer).ToJsonString())!;
            JsonNode client = ClientView("endgame");
            foreach (string part in new[] { "seats", "log", "hand", "end" }) Assert.Equal(Text(client[part]), Text(server[part]));
            Assert.All(server["seats"]!.AsArray(), seat => Assert.True((bool)seat!["hand"]!["shown"]!));
        }

        [Fact]
        public void ARoomsMembersAreNamedOnTheirSeatsAndAsTheWinner()
        {
            // A room's view names the members who play the human seats; the viewer's own seat and the bots' read as before
            ClientGame game = SceneGame();
            string?[] names = [null, null, null, "Ola"];
            JsonArray seats = WebView.Build(game, new WebViewer(Viewer: 1, HumanSeat: 1, SeatNames: names))["seats"]!.AsArray();
            Assert.Equal("Ola", (string)seats[3]!["who"]!);
            Assert.Equal(Seats.Name(game.Seats[0]), (string)seats[0]!["who"]!);
            seats = WebView.Build(game, new WebViewer(Viewer: 3, HumanSeat: 3, SeatNames: names))["seats"]!.AsArray();
            Assert.Equal("Orange, human", (string)seats[3]!["who"]!);
            // A seat a bot took over from its member reads as the bot
            SeatKind[] standIn = (SeatKind[])game.Seats.Clone();
            standIn[3] = SeatKind.PIMCEasy;
            game.Apply(new SeatsEvent(standIn));
            seats = WebView.Build(game, new WebViewer(Viewer: 1, HumanSeat: 1, SeatNames: names))["seats"]!.AsArray();
            Assert.Equal(Seats.Name(SeatKind.PIMCEasy), (string)seats[3]!["who"]!);

            // The winner as played by its member, and by "a human" where no name is known (a local game, the server's match)
            ClientGame end = SceneGame("endgame");
            int winner = end.Record.State.Turn.PlayerIndex;
            SeatKind[] kinds = (SeatKind[])end.Seats.Clone();
            kinds[winner] = SeatKind.Human;
            end.Apply(new SeatsEvent(kinds));
            string?[] endNames = new string?[4];
            endNames[winner] = "Ola";
            Assert.Equal("Ola", (string)WebView.Build(end, new WebViewer(Viewer: null, SeatNames: endNames))["end"]!["playedBy"]!);
            Assert.Equal("a human", (string)WebView.Build(end, new WebViewer(Viewer: null))["end"]!["playedBy"]!);
        }

        [Fact]
        public void TheViewCountsThePositionsItWasBuiltFrom()
        {
            // A new number with every change of position, which is when the page drops the human's input as the client does
            ClientGame game = SceneGame();
            int first = (int)WebView.Build(game, new WebViewer(3))["stateVersion"]!;
            GameState state = game.Record.State;
            Common.Actions.Action move = Common.Actions.LegalActionProvider.GetActionsForState(state, (sbyte)WebView.ActingPlayer(state))[0];
            game.Apply(new AppliedEvent(HistoryEntry.Of(move), IsRedo: false));
            int second = (int)WebView.Build(game, new WebViewer(3))["stateVersion"]!;
            Assert.True(second > first);
            // Events that move nothing keep the number
            game.Apply(new EvaluationEvent([0.25f, 0.25f, 0.25f, 0.25f], []));
            game.Apply(new ThinkingEvent(0, true));
            Assert.Equal(second, (int)WebView.Build(game, new WebViewer(3))["stateVersion"]!);
        }

        [Fact]
        public void APlayerSeesItsOwnHandInFullAndTheOthersAsCounts()
        {
            // Another seat's view of the same game: its own hand in full, the others only as counts, with at most the cards
            // the seat could follow from public moves (a stolen card stays unknown to a third seat)
            ClientGame game = SceneGame();
            JsonObject view = WebView.Build(game, new WebViewer(Viewer: 1, HumanSeat: 1));
            JsonArray seats = view["seats"]!.AsArray();
            GameState state = game.Record.State;
            for (int seat = 0; seat < 4; seat++)
            {
                JsonNode hand = seats[seat]!["hand"]!;
                Assert.Equal(seat == 1, (bool)hand["shown"]!);
                Assert.Equal(seat == 1, (bool)seats[seat]!["development"]!["shown"]!);
                Assert.Equal(state.Players[seat].ResourceCards.Count(), (uint)hand["count"]!);
                if (seat == 1) Assert.Equal(0u, (uint)hand["cards"]!["Unknown"]!);
                // No known type beyond the seat's real cards
                foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes)
                    Assert.True((uint)hand["cards"]![type.ToString()]! <= state.Players[seat].ResourceCards.Get(type));
            }
            Assert.Equal(1, (int)view["hand"]!["seat"]!);
            Assert.Equal("Red, human", (string)seats[1]!["who"]!);
        }

        [Fact]
        public void TheRollsRingsAreTheTilesThatPaidAndOnlyUntilTheTurnEnds()
        {
            // A game up to a roll that isn't a seven, with at least two tiles of the rolled number
            TestUtil.Seed(9);
            GameState state = TestUtil.NewGame();
            List<Common.Actions.Action> played = [];
            int Tiles(GameState s, int number) => s.Board.Map.Values.Count(t => t.HasYield() && t.Number == number);
            Assert.True(TestUtil.PlayUntil(state, s => played.Count > 0 && played[^1] is Common.Actions.RollAction { History.RollResult.Total: var total } && total != 7
                && Tiles(s, total) >= 2, played));
            int rolled = ((Common.Actions.RollAction)played[^1]).History!.RollResult.Total;
            GameRecord record = new(new GameState(state));
            record.Reset(new GameState(state), played.Select(HistoryEntry.Of));

            // The robber on one of them: that one paid nothing and has no ring, the other ones do
            Tile blocked = state.Board.Map.Values.First(t => t.HasYield() && t.Number == rolled);
            record.State.Board.Robber = blocked;
            List<int> rings = WebView.RolledTiles(record);
            List<int> paying = Enumerable.Range(0, state.Board.Map.Length)
                .Where(i => state.Board.Map.Values[i].Number == rolled && state.Board.Map.Values[i].HasYield() && !state.Board.Map.Values[i].Equals(blocked)).ToList();
            Assert.Equal(paying, rings);
            Assert.NotEmpty(rings);

            // Once the turn ends the rings are gone
            Assert.True(TestUtil.PlayUntil(state, s => played[^1] is Common.Actions.EndTurnAction, played));
            record.Reset(new GameState(state), played.Select(HistoryEntry.Of));
            Assert.Empty(WebView.RolledTiles(record));
        }
    }
}
