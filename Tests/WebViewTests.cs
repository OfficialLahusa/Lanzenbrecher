using Common;
using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The web client's view as the server builds it (Simulation.WebView) against the view the C# client wrote of the same
    /// game (Fixtures/Web: the main scene at seed 7, written by Client --scene main --export-view, with the match's snapshot
    /// beside it): the server's view of that game has to be the client's, part for part
    /// </summary>
    public class WebViewTests
    {
        private static JsonNode ClientView() => JsonNode.Parse(File.ReadAllText(TestUtil.FixturePath("Web", "main.view.json")))!;

        private static ClientGame SceneGame()
        {
            ClientGame game = new();
            game.Apply(Protocol.DeserializeEvent(File.ReadAllText(TestUtil.FixturePath("Web", "main.snapshot.json"))));
            return game;
        }

        // Orange is the human at this screen and on turn (Play mode)
        private static JsonObject ServerView(ClientGame game) => WebView.Build(game, new WebViewer(Viewer: 3, HumanSeat: 3, Network: "Local game"));

        private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

        [Theory]
        [InlineData("seats")]
        [InlineData("banner")]
        [InlineData("log")]
        [InlineData("bank")]
        [InlineData("actions")]
        [InlineData("roll")]
        [InlineData("hand")]
        public void TheServersViewIsTheClients(string part)
        {
            // Through text both ways, so numbers compare as the JSON they are sent as
            JsonNode server = JsonNode.Parse(ServerView(SceneGame()).ToJsonString())!;
            Assert.Equal(Text(ClientView()[part]), Text(server[part]));
        }

        [Fact]
        public void TheServersBoardIsTheClients()
        {
            JsonObject client = ClientView()["board"]!.AsObject();
            JsonObject server = JsonNode.Parse(ServerView(SceneGame()).ToJsonString())!["board"]!.AsObject();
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
