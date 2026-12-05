using Common;
using Common.Actions;
using Simulation;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The server's side of the web client (SimulationServer: wwwroot and /web): the page served and revalidated, the
    /// connection open only to the page's own origin, the same tokens as the match's clients, and views of the game as each
    /// session may see it
    /// </summary>
    public class WebServerTests
    {
        private static readonly SessionInfo Admin = new("admin", "Admin", Role.Admin, null);

        private static Match NewMatch()
        {
            Utils.Random.SeedCurrentThread(1);
            return new Match(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human]);
        }

        private static ServerConfig Config(bool anonymous = true) => new()
        {
            Port = 0,
            Tokens = [new TokenEntry(ServerConfig.HashToken("seat2-secret"), Role.Player, 2)],
            AllowAnonymousSpectators = anonymous,
        };

        private static Uri WebUri(SimulationServer server) => new($"ws://127.0.0.1:{server.Port}{Protocol.WebPath}");

        private static string OwnOrigin(SimulationServer server) => $"http://127.0.0.1:{server.Port}";

        private static async Task<ClientWebSocket> Open(SimulationServer server, string? origin, Hello hello)
        {
            ClientWebSocket socket = new();
            if (origin != null) socket.Options.SetRequestHeader("Origin", origin);
            await socket.ConnectAsync(WebUri(server), CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes(Protocol.Serialize(hello)), WebSocketMessageType.Text, true, CancellationToken.None);
            return socket;
        }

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
            return JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!;
        }

        // The next view, skipping none: the server sends one after the snapshot and one per burst of changes
        private static async Task<JsonNode> NextView(ClientWebSocket socket)
        {
            JsonNode message = await Receive(socket);
            Assert.Equal("view", (string?)message["type"]);
            return message["view"]!;
        }

        private static void Play(Match match, Random random, int moves)
        {
            for (int i = 0; i < moves && !match.Record.State.HasEnded; i++)
            {
                GameState state = match.Record.State;
                List<Action> legal = LegalActionProvider.GetActionsForState(state, (sbyte)WebView.ActingPlayer(state));
                match.Handle(Admin, new PlayMove(legal[random.Next(legal.Count)]));
            }
        }

        [Fact]
        public async Task PagesFromElsewhereAndClientsWithoutAnOriginCannotConnect()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            foreach (string? origin in new[] { "https://evil.example", $"http://127.0.0.1:{server.Port + 1}", "null", null })
            {
                using ClientWebSocket socket = new();
                if (origin != null) socket.Options.SetRequestHeader("Origin", origin);
                await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(WebUri(server), CancellationToken.None));
            }
        }

        [Fact]
        public async Task TheMatchsOwnPathStillRefusesThePage()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", OwnOrigin(server));
            await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(server.Uri, CancellationToken.None));
        }

        [Fact]
        public async Task ThePageGetsAViewOfTheGameAndAnotherAfterEachChange()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            JsonNode first = await NextView(socket);
            Assert.Equal(49, first["board"]!["tiles"]!.AsArray().Count);
            Assert.Equal(4, first["seats"]!.AsArray().Count);
            Assert.Equal("Watching online", (string?)first["topBar"]!["network"]);
            int lines = first["log"]!["lines"]!.AsArray().Count;

            // A move comes as a new view with its line in the log and its piece on the board (other events, like the
            // agents' evaluations for watchers, may bring views of their own before it)
            Play(match, new Random(3), 1);
            JsonNode second = await NextView(socket);
            for (int i = 0; i < 20 && second["board"]!["buildings"]!.AsArray().Count == 0; i++) second = await NextView(socket);
            Assert.True(second["log"]!["lines"]!.AsArray().Count > lines);
            Assert.Single(second["board"]!["buildings"]!.AsArray());
        }

        [Fact]
        public async Task APlayersPageSeesItsOwnHandAndTheOthersOnlyAsCounts()
        {
            using Match match = NewMatch();
            // Through the setup, so every hand holds cards
            Play(match, new Random(5), 16);
            Assert.All(match.Record.State.Players, p => Assert.True(p.ResourceCards.Count() > 0));
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Ann", "seat2-secret", Role.Player, 2, null));
            JsonNode view = await NextView(socket);

            GameState state = match.Record.State;
            // What seat 3 knows: its own hand, of the others only the cards public moves showed (the second settlement's
            // yields), the rest unknown. The page gets exactly that, as a remote client of the seat does, never more.
            GameState seatView = match.Beliefs.View(state, 2);
            Assert.Contains(Enumerable.Range(0, 4), seat => seat != 2 && seatView.Players[seat].ResourceCards.Get(ResourceCardType.Unknown) > 0
                || seat != 2 && seatView.Players[seat].ResourceCards.Count() > 0);
            JsonArray seats = view["seats"]!.AsArray();
            for (int seat = 0; seat < 4; seat++)
            {
                JsonNode hand = seats[seat]!["hand"]!;
                Assert.Equal(seat == 2, (bool)hand["shown"]!);
                Assert.Equal(state.Players[seat].ResourceCards.Count(), (uint)hand["count"]!);
                foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes.Append(ResourceCardType.Unknown))
                    Assert.Equal(seatView.Players[seat].ResourceCards.Get(type), (uint)hand["cards"]![type.ToString()]!);
                if (seat == 2) Assert.Equal(0u, (uint)hand["cards"]!["Unknown"]!);
            }
            Assert.Equal(2, (int)view["hand"]!["seat"]!);
            Assert.Equal("You", (string?)seats[2]!["name"]);
            Assert.Equal("Online as seat 3", (string?)view["topBar"]!["network"]);
        }

        [Fact]
        public async Task WithoutATokenThePageIsRefusedWhereWatchingNeedsOne()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config(anonymous: false));
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            JsonNode message = await Receive(socket);
            Assert.Equal(nameof(ErrorEvent), (string?)message["type"]);
            Assert.Contains("token", (string?)message["message"]);
        }

        [Fact]
        public async Task TheServerServesThePageRevalidatedAtEveryLoad()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using HttpClient http = new();
            foreach (string path in new[] { "/", "/src/main.js", "/res/atlas.png", "/res/Open_Sans/static/OpenSans-Bold.ttf" })
            {
                using HttpResponseMessage response = await http.GetAsync($"{OwnOrigin(server)}{path}");
                Assert.True(response.IsSuccessStatusCode, path);
                Assert.True(response.Headers.CacheControl?.NoCache, path);
            }
            string page = await http.GetStringAsync($"{OwnOrigin(server)}/");
            Assert.Contains("<canvas id=\"screen\">", page);
        }
    }
}
