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
            WebHosts = ["lanzenbrecher.test"],
        };

        private static Uri WebUri(SimulationServer server) => new($"ws://127.0.0.1:{server.Port}{Protocol.WebPath}");

        private static string OwnOrigin(SimulationServer server) => $"http://127.0.0.1:{server.Port}";

        private static async Task<ClientWebSocket> Open(SimulationServer server, string? origin, Hello hello, string? host = null)
        {
            ClientWebSocket socket = new();
            if (origin != null) socket.Options.SetRequestHeader("Origin", origin);
            if (host != null) socket.Options.SetRequestHeader("Host", host);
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
            JsonNode received = JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!;
            // As the page does: a view is acknowledged, or the server sends no next one
            if ((string?)received["type"] == "view")
                await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type": "seen"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
            return received;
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
        public async Task AWatchersPageSeesNoHand()
        {
            using Match match = NewMatch();
            Play(match, new Random(5), 16);
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            JsonNode view = await NextView(socket);
            // Every hand only as its count and nobody's development cards, as in the client of a spectator
            foreach (JsonNode? seat in view["seats"]!.AsArray())
            {
                Assert.False((bool)seat!["hand"]!["shown"]!);
                Assert.False((bool)seat["development"]!["shown"]!);
            }
            Assert.Null(view["legal"]);
        }

        [Fact]
        public async Task EventsThatChangeNothingBringNoViewAndTheMatchsErrorsReachThePage()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            await NextView(socket);

            // An agent's search and evaluation (shown nowhere on the page), then an error of the match for everyone
            match.Notify(new SearchEvent(0, 1000, [1], [1f], [[0.5f]]), Match.Watchers);
            match.Notify(new EvaluationEvent([0.25f, 0.25f, 0.25f, 0.25f], [1f]), Match.Watchers);
            match.Notify(new ErrorEvent("The agent of seat 1 failed"), null);
            JsonNode error = await Receive(socket);
            Assert.Equal("error", (string?)error["type"]);
            Assert.Equal("The agent of seat 1 failed", (string?)error["message"]);
            await Task.Delay(300);

            // The next view is the move's
            Play(match, new Random(3), 1);
            JsonNode view = await NextView(socket);
            Assert.Single(view["board"]!["buildings"]!.AsArray());
        }

        [Fact]
        public async Task MessagesThatArentMovesAreRefusedAndTheConnectionStays()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Ann", "seat2-secret", Role.Player, 2, null));
            JsonNode first = await NextView(socket);
            foreach (string text in new[] { "[]", "5", "\"move\"", "null", "{\"type\":5}", "{\"type\":[]}", "{\"type\":\"move\"}", "{\"type\":\"move\",\"move\":5}", "{\"type\":\"move\",\"move\":{\"kind\":[]}}", "{\"type\":\"move\",\"type\":\"move\"}", "{" })
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
                JsonNode reply = await Receive(socket);
                Assert.Equal("error", (string?)reply["type"]);
            }
            // Still connected: a change of the game still comes as a view
            Play(match, new Random(3), 1);
            JsonNode view = await NextView(socket);
            Assert.True((int)view["stateVersion"]! > (int)first["stateVersion"]!);
        }

        [Fact]
        public async Task WhenTheServerStopsThePageIsToldWhy()
        {
            using Match match = NewMatch();
            SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            await NextView(socket);
            Task stopping = server.DisposeAsync().AsTask();
            // A page that still sends while the server closes (its word for a view, a click) gets the reason all the same: the
            // server reads on until the page answers its close, instead of leaving that unread and resetting the connection
            for (int i = 0; i < 30; i++)
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type": "seen"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(5);
            }
            await Task.Delay(100);
            JsonNode closed = await Receive(socket);
            Assert.Equal(nameof(ClosedEvent), (string?)closed["type"]);
            Assert.Equal("The server stopped", (string?)closed["reason"]);
            // The close answered, as a browser does
            Assert.Equal(WebSocketMessageType.Close, (await socket.ReceiveAsync(new byte[1024], CancellationToken.None)).MessageType);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await stopping;
        }

        [Fact]
        public async Task OnlyPagesUnderAnAddressLocalhostOrAListedNameCanConnect()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            // A name that only points here for the moment (DNS rebinding): its page's Origin matches its Host, and still no
            foreach (string name in new[] { "evil.example", "lanzenbrecher.test.evil.example", "evil.lanzenbrecher.test", "localhost.evil.example" })
            {
                using ClientWebSocket refused = new();
                refused.Options.SetRequestHeader("Origin", $"http://{name}:{server.Port}");
                refused.Options.SetRequestHeader("Host", $"{name}:{server.Port}");
                await Assert.ThrowsAnyAsync<WebSocketException>(() => refused.ConnectAsync(WebUri(server), CancellationToken.None));
            }
            // This machine's names and addresses, and the names the configuration lists
            foreach (string name in new[] { "localhost", "LOCALHOST", "127.0.0.1", "[::1]", "lanzenbrecher.test", "Lanzenbrecher.Test" })
            {
                using ClientWebSocket socket = await Open(server, $"http://{name}:{server.Port}", new Hello("Page", null, Role.Spectator, null, null), $"{name}:{server.Port}");
                Assert.Equal("view", (string?)(await Receive(socket))["type"]);
            }
        }

        [Fact]
        public async Task APageThatDoesntReadHoldsBackItsViewsInsteadOfQueueingThem()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config());
            using ClientWebSocket socket = await Open(server, OwnOrigin(server), new Hello("Page", null, Role.Spectator, null, null));
            // The snapshot's view first, so every later move counts one up from its number (moves played before the server
            // took the hello would be in the snapshot)
            int first = (int)(await NextView(socket))["stateVersion"]!;
            int playedBefore = match.Record.History.Count;
            // Then the page reads nothing while the game goes on: the views it can't take wait as events, never more than one
            // queued to send (every view carries the whole log, a queue of them grew without end)
            Random random = new(11);
            int longest = 0;
            for (int i = 0; i < 400 && !match.Record.State.HasEnded; i++)
            {
                Play(match, random, 1);
                if (i % 4 == 0) await Task.Delay(5);
                longest = Math.Max(longest, server.LongestSendQueue);
            }
            Assert.True(longest <= 1, $"{longest} messages queued");
            // Once it reads again, the latest position comes
            int latest = first + match.Record.History.Count - playedBefore;
            JsonNode view = await NextView(socket);
            for (int i = 0; i < 50 && (int)view["stateVersion"]! != latest; i++) view = await NextView(socket);
            Assert.Equal(latest, (int)view["stateVersion"]!);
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
            foreach (string path in new[] { "/", "/src/main.js", "/res/atlas.png", "/res/Open_Sans/static/OpenSans-Bold.ttf", "/icons/icon-32.png",
                "/icons/icon-192.png", "/icons/apple-touch-icon.png", "/img/board.webp", "/img/emblem.png" })
            {
                using HttpResponseMessage response = await http.GetAsync($"{OwnOrigin(server)}{path}");
                Assert.True(response.IsSuccessStatusCode, path);
                Assert.True(response.Headers.CacheControl?.NoCache, path);
            }
            string page = await http.GetStringAsync($"{OwnOrigin(server)}/");
            Assert.Contains("<canvas id=\"screen\">", page);
            // Its icon, by a path relative to the page (from a room's link such as /K7QX4 that is /icons/ as well)
            Assert.Contains("<link rel=\"icon\" type=\"image/png\" sizes=\"32x32\" href=\"icons/icon-32.png\">", page);
            using HttpResponseMessage icon = await http.GetAsync($"{OwnOrigin(server)}/icons/icon-32.png");
            Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
            // The landing page's board and emblem behind the rooms and the admins' page, as their own types
            using HttpResponseMessage board = await http.GetAsync($"{OwnOrigin(server)}/img/board.webp");
            Assert.Equal("image/webp", board.Content.Headers.ContentType?.MediaType);
            using HttpResponseMessage emblem = await http.GetAsync($"{OwnOrigin(server)}/img/emblem.png");
            Assert.Equal("image/png", emblem.Content.Headers.ContentType?.MediaType);
        }
    }
}
