using Common;
using Simulation;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The public rooms on a running server (RoomHost behind SimulationServer): rooms opened and joined by code, the lobby's
    /// views and commands, the game's views per seat, the limits, the page under a room's link with its preview, the scripts
    /// under a versioned path, signing in through a fake Discord, the Discord activity's origin, and the visitor's address
    /// behind a local proxy
    /// </summary>
    public class RoomServerTests
    {
        private const string ClientId = "1234567890";

        private static Match NewMatch()
        {
            Utils.Random.SeedCurrentThread(1);
            return new Match(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human]);
        }

        private static ServerConfig Config(int maxRooms = 4, int perAddress = 2, bool discord = false, bool proxy = false) => new()
        {
            Port = 0,
            WebHosts = ["play.lanzenbrecher.test"],
            Tokens = [new TokenEntry(ServerConfig.HashToken("admin-secret"), Role.Admin, null), new TokenEntry(ServerConfig.HashToken("seat-secret"), Role.Player, 1)],
            MaxFailedLogins = 3,
            BehindLocalProxy = proxy,
            Rooms = new RoomsConfig
            {
                MaxRooms = maxRooms,
                MaxRoomsPerAddress = perAddress,
                DefaultBots = SeatKind.PIMCEasy,
                PublicUrl = "https://play.lanzenbrecher.test",
                // The match log only where a test names its folder (a configuration file would put it beside the file)
                MatchLog = null,
                Discord = discord ? new DiscordConfig { ClientId = ClientId, ClientSecret = "app-secret", BotToken = "bot-token", ApiBase = "https://discord.test/api" } : null,
            },
        };

        private static async Task<SimulationServer> Start(Match match, ServerConfig config, DiscordAuthTests.FakeDiscord? discord = null, RoomRules? rules = null,
            Func<SeatKind[], Match>? newMatch = null, string? configPath = null, string? matchLog = null, TimeSpan? checkpoint = null, TimeSpan? tick = null,
            TimeSpan? publicList = null, (long page, long client)? maxChars = null)
        {
            return await SimulationServer.StartAsync(match, config, configPath, new RoomHostOptions
            {
                DiscordHandler = discord,
                Rules = rules,
                TickInterval = tick ?? TimeSpan.FromMilliseconds(50),
                NewMatch = newMatch,
                MatchLogDirectory = matchLog,
                CheckpointInterval = checkpoint,
                PublicListCache = publicList ?? TimeSpan.Zero,
                MaxQueuedChars = maxChars,
            });
        }

        private static string Origin(SimulationServer server) => $"http://127.0.0.1:{server.Port}";

        // A connection once the server has given back a slot that just closed: tried again for up to five seconds
        private static async Task<ClientWebSocket> ConnectSoon(SimulationServer server, JsonObject hello)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    return await Connect(server, hello);
                }
                catch (WebSocketException) when (i < 100)
                {
                    await Task.Delay(50);
                }
            }
        }

        // A secret as a page makes one (letters, digits, - and _), whatever the name
        private static string Secret(string who) => $"secret-of-{Convert.ToHexString(Encoding.UTF8.GetBytes(who))}-0123456789";

        private static async Task<ClientWebSocket> Connect(SimulationServer server, JsonObject hello, string? origin = null, string path = "/room", Dictionary<string, string>? headers = null)
        {
            ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", origin ?? Origin(server));
            foreach ((string name, string value) in headers ?? []) socket.Options.SetRequestHeader(name, value);
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}{path}"), CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
            return socket;
        }

        private static JsonObject Guest(string who, string? room = null, bool create = false)
        {
            JsonObject hello = new() { ["type"] = "hello", ["name"] = who, ["secret"] = Secret(who) };
            if (room != null) hello["room"] = room;
            if (create) hello["create"] = true;
            return hello;
        }

        private static async Task Send(ClientWebSocket socket, JsonObject message) =>
            await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

        private static async Task<JsonNode?> Receive(ClientWebSocket socket, TimeSpan? wait = null, bool ack = true)
        {
            using CancellationTokenSource timeout = new(wait ?? TimeSpan.FromSeconds(20));
            using MemoryStream message = new();
            byte[] buffer = new byte[64 * 1024];
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // The close answered, as a browser does, so the server gives the connection back at once
                    if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    return null;
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            JsonNode? received = JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()));
            // As the page does: every view of the room or the game is acknowledged, or the server sends no next one
            if (ack && (string?)received?["type"] is "view" or "room")
                await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type": "seen"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
            return received;
        }

        // The next message of a type, passing over others (room views come with every change in the room)
        private static async Task<JsonNode> Expect(ClientWebSocket socket, string type, Func<JsonNode, bool>? until = null)
        {
            for (int i = 0; i < 200; i++)
            {
                JsonNode message = await Receive(socket) ?? throw new Xunit.Sdk.XunitException($"Closed while waiting for {type}.");
                if ((string?)message["type"] != type) continue;
                JsonNode body = message[type] ?? message;
                if (until == null || until(body)) return body;
            }
            throw new Xunit.Sdk.XunitException($"No {type} came.");
        }

        // The message the server refuses a hello with (it closes the connection after it)
        private static async Task<string> Refusal(ClientWebSocket socket)
        {
            JsonNode message = await Receive(socket) ?? throw new Xunit.Sdk.XunitException("Closed without a reason.");
            Assert.Equal("ErrorEvent", (string?)message["type"]);
            Assert.Null(await Receive(socket));
            socket.Dispose();
            return (string)message["message"]!;
        }

        private static string?[] SeatNames(JsonNode room) => room["seats"]!.AsArray().Select(s => s == null ? null : (string?)s["name"]).ToArray();

        [Fact]
        public async Task APageOpensARoomAndOthersJoinItByItsCode()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            JsonNode joined = await Expect(ada, "joined");
            string code = (string)joined["code"]!;
            Assert.Equal(code, RoomCodes.Normalize(code));
            JsonNode room = await Expect(ada, "room");
            Assert.Equal(code, (string?)room["code"]);
            Assert.Equal($"https://play.lanzenbrecher.test/{code}", (string?)room["link"]);
            Assert.Equal("lobby", (string?)room["phase"]);
            Assert.Equal((string?)joined["member"], (string?)room["you"]);
            Assert.Equal((string?)room["you"], (string?)room["host"]);
            Assert.Equal(["Ada", null, null, null], SeatNames(room));
            Assert.Equal("easy", (string?)room["bots"]);

            // In either case, as typed from a link someone read out
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code.ToLowerInvariant()));
            JsonNode boRoom = await Expect(bo, "room");
            Assert.Equal(["Ada", "Bo", null, null], SeatNames(boRoom));
            Assert.NotEqual((string?)boRoom["you"], (string?)boRoom["host"]);
            Assert.Equal(["Ada", "Bo", null, null], SeatNames(await Expect(ada, "room", r => r["seats"]![1] != null)));

            // A lobby command from a page, and a refused one coming back as a note
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "seat", ["seat"] = 3 });
            Assert.Equal(["Ada", null, null, "Bo"], SeatNames(await Expect(ada, "room", r => r["seats"]![3] != null)));
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "bots", ["level"] = "hard" });
            Assert.Equal("Only the host can do that.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "bots", ["level"] = "hard" });
            Assert.Equal("hard", (string?)(await Expect(bo, "room", r => (string?)r["bots"] == "hard"))["bots"]);
        }

        [Fact]
        public async Task AReloadComesBackToTheSameSeat()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            string member = (string)(await Expect(bo, "joined"))["member"]!;
            bo.Abort();
            bo.Dispose();
            Assert.False((bool)(await Expect(ada, "room", r => r["seats"]![1]?["connected"]?.GetValue<bool>() == false))["seats"]![1]!["connected"]!);

            using ClientWebSocket again = await Connect(server, Guest("Bo", room: code));
            Assert.Equal(member, (string?)(await Expect(again, "joined"))["member"]);
            Assert.Equal(["Ada", "Bo", null, null], SeatNames(await Expect(again, "room")));
        }

        [Theory]
        [InlineData("""{"type": "hello", "name": "X", "secret": "short", "create": true}""")]
        [InlineData("""{"type": "hello", "name": "X", "create": true}""")]
        [InlineData("""{"type": "hello", "name": "X", "secret": "secret-of-x-0123456789"}""")]
        [InlineData("""{"type": "hello", "name": "X", "secret": "secret-of-x-0123456789", "room": "K7QX0"}""")]
        [InlineData("""{"type": "hello", "name": "X", "secret": "secret-of-x-0123456789", "room": 5}""")]
        [InlineData("""{"type": "hello", "discord": {"accessToken": "t", "instanceId": "i-1"}}""")]
        [InlineData("""{"type": "move"}""")]
        [InlineData("""[1, 2]""")]
        [InlineData("""hello""")]
        public async Task HellosThatArentOneAreRefused(string hello)
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", Origin(server));
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.NotEmpty(await Refusal(socket));
        }

        [Fact]
        public async Task WrongCodesCountAsFailedLoginsAndLockTheAddressOut()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            string wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];

            Assert.Equal("There is no game with this code.", await Refusal(await Connect(server, Guest("Eve", room: wrong))));
            await Refusal(await Connect(server, Guest("Eve", room: wrong)));
            await Refusal(await Connect(server, Guest("Eve", room: wrong)));
            // Locked out now, even with the right code
            Assert.StartsWith("Too many failed logins", await Refusal(await Connect(server, Guest("Eve", room: code))));
        }

        [Fact]
        public async Task TheServerOpensOnlySoManyRoomsAndSoManyPerAddress()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(maxRooms: 3, perAddress: 2));
            List<ClientWebSocket> pages = [];
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    pages.Add(await Connect(server, Guest($"P{i}", create: true)));
                    await Expect(pages[^1], "joined");
                }
                Assert.Equal("You have 2 games open already.", await Refusal(await Connect(server, Guest("P2", create: true))));

                // The total counts everyone's: a page from behind a proxy has its own address
                await using SimulationServer proxied = await Start(NewMatch(), Config(maxRooms: 2, perAddress: 5, proxy: true));
                for (int i = 0; i < 2; i++)
                {
                    pages.Add(await Connect(proxied, Guest($"Q{i}", create: true), Origin(proxied), headers: new() { ["X-Forwarded-For"] = $"203.0.113.{i + 1}" }));
                    await Expect(pages[^1], "joined");
                }
                Assert.Equal("All tables are taken right now. Try again in a while.",
                    await Refusal(await Connect(proxied, Guest("Q9", create: true), Origin(proxied), headers: new() { ["X-Forwarded-For"] = "203.0.113.9" })));
            }
            finally
            {
                foreach (ClientWebSocket page in pages) page.Dispose();
            }
        }

        // The refusal a hello gets, as it comes (the reason, and what else the server says with it)
        private static async Task<JsonNode> RefusalOf(ClientWebSocket socket)
        {
            JsonNode message = await Receive(socket) ?? throw new Xunit.Sdk.XunitException("Closed without a reason.");
            Assert.Equal("ErrorEvent", (string?)message["type"]);
            Assert.Null(await Receive(socket));
            socket.Dispose();
            return message;
        }

        [Fact]
        public async Task AGuestHostsOneGameAtATimeAndChoosesToCloseItOrGoBackToIt()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(maxRooms: 4, perAddress: 3));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string first = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: first));
            await Expect(bo, "joined");

            // A second game: refused with the first one's code, which the page and the client offer to close or go back to
            JsonNode refused = await RefusalOf(await Connect(server, Guest("Ada", create: true)));
            Assert.Equal($"You already host game {first}. Go back to it, or close it to open a new one.", (string?)refused["message"]);
            Assert.Equal(first, (string?)refused["hosting"]);
            // Naming another game closes nothing
            JsonObject wrong = Guest("Ada", create: true);
            wrong["replace"] = "ZZZZZ";
            Assert.Equal(first, (string?)(await RefusalOf(await Connect(server, wrong)))["hosting"]);
            Assert.Equal(1, server.Rooms!.Count);
            // Someone who is only in her game opens one of their own, from the same address
            using ClientWebSocket boOwn = await Connect(server, Guest("Bo", create: true));
            string bos = (string)(await Expect(boOwn, "joined"))["code"]!;
            // Going back: her game by its code, as before
            using (ClientWebSocket back = await Connect(server, Guest("Ada", room: first)))
                Assert.Equal(first, (string?)(await Expect(back, "joined"))["code"]);

            // Closing it for a new one: everyone in it is told why, and she is in the new one, which she hosts
            JsonObject replace = Guest("Ada", create: true);
            replace["replace"] = first.ToLowerInvariant();
            using ClientWebSocket fresh = await Connect(server, replace);
            string second = (string)(await Expect(fresh, "joined"))["code"]!;
            Assert.NotEqual(first, second);
            foreach (ClientWebSocket inFirst in new[] { ada, bo })
                Assert.Equal("The host closed this game to open a new one.", (string?)(await Expect(inFirst, "ClosedEvent"))["reason"]);
            Assert.Equal(2, server.Rooms.Count);
            Assert.Equal(second, (string?)(await RefusalOf(await Connect(server, Guest("Ada", create: true))))["hosting"]);

            // The client is asked the same: the code with its refusal, and its hello closes the game it names
            Uri uri = new($"ws://127.0.0.1:{server.Port}/room");
            RoomRefusedException asked = await Assert.ThrowsAsync<RoomRefusedException>(() => RoomSimulation.ConnectAsync(uri, new RoomHello("Ada", Secret("Ada"), null)));
            Assert.Equal(second, asked.Hosting);
            using (RoomSimulation client = await RoomSimulation.ConnectAsync(uri, new RoomHello("Ada", Secret("Ada"), null, second)))
                Assert.NotEqual(second, client.Code);
            Assert.Equal("The host closed this game to open a new one.", (string?)(await Expect(fresh, "ClosedEvent"))["reason"]);
            // A refusal for any other reason names no game
            Assert.Null((await Assert.ThrowsAsync<RoomRefusedException>(() => RoomSimulation.ConnectAsync(uri, new RoomHello("Cy", Secret("Cy"), "ZZZZZ")))).Hosting);

            // An admin's game she came to host doesn't count: the first who comes into one hosts it
            (HttpStatusCode status, JsonNode made) = await Admin(http, HttpMethod.Post, "/api/admin/rooms/create", new JsonObject());
            Assert.Equal(HttpStatusCode.OK, status);
            using ClientWebSocket dee = await Connect(server, Guest("Dee", room: (string)made["code"]!));
            await Expect(dee, "joined");
            JsonNode deesRoom = await Expect(dee, "room");
            Assert.Equal((string?)deesRoom["you"], (string?)deesRoom["host"]);
            using ClientWebSocket deeOwn = await Connect(server, Guest("Dee", create: true));
            await Expect(deeOwn, "joined");
            GC.KeepAlive(bos);
        }

        [Fact]
        public async Task TheGameStartsWithBotsInTheEmptySeatsAndEachPageSeesItsOwnSeat()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "seat", ["seat"] = 2 });
            await Expect(ada, "room", r => r["seats"]![2] != null);
            using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
            await Expect(cy, "joined");
            await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 1);

            // Only the host starts
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "start" });
            Assert.Equal("Only the host can do that.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            Assert.Equal("playing", (string?)(await Expect(cy, "room", r => (string?)r["phase"] == "playing"))["phase"]);

            // Each player's view is of their own seat, the watcher's of nobody's, and the bots play the empty seats
            JsonNode adaView = await Expect(ada, "view");
            JsonNode boView = await Expect(bo, "view");
            JsonNode cyView = await Expect(cy, "view");
            Assert.NotNull(adaView["hand"]);
            Assert.NotNull(boView["hand"]);
            Assert.Null(cyView["hand"]);
            Assert.Equal(2, (int?)boView["actions"]!["player"]);
            Assert.NotNull(adaView["legal"]);
            Assert.Null(boView["legal"]);
            Assert.Equal($"Game #{code}", (string?)adaView["topBar"]!["network"]);
            // The watcher's chip says it watches: it follows nobody's seat, not as the player of one
            Assert.Equal($"Watching game #{code}", (string?)cyView["topBar"]!["network"]);
            // The seats are named by their members, for players and watchers alike; one's own seat reads as before
            Assert.Equal("Bo", (string?)adaView["seats"]![2]!["who"]);
            Assert.Equal("Blue, human", (string?)adaView["seats"]![0]!["who"]);
            Assert.Equal(["Ada", Seats.Name(SeatKind.PIMCEasy), "Bo", Seats.Name(SeatKind.PIMCEasy)], cyView["seats"]!.AsArray().Select(s => (string?)s!["who"]));
            Match game = server.Rooms!.MatchOf(code)!;
            Assert.NotSame(match, game);
            Assert.Equal([SeatKind.Human, SeatKind.PIMCEasy, SeatKind.Human, SeatKind.PIMCEasy], game.Seats);

            // A watcher's move is refused by the server itself, the first player's is played
            JsonNode settlement = adaView["legal"]!["placements"]!.AsArray().First(p => (string?)p!["kind"] == "settlement")!;
            await Send(cy, new JsonObject { ["type"] = "move", ["move"] = new JsonObject { ["kind"] = "settlement", ["index"] = settlement["index"]!.DeepClone() } });
            Assert.Equal("That move isn't possible now.", (string?)(await Expect(cy, "error"))["message"]);
            int before = game.Record.History.Count;
            await Send(ada, new JsonObject { ["type"] = "move", ["move"] = new JsonObject { ["kind"] = "settlement", ["index"] = settlement["index"]!.DeepClone() } });
            await Expect(bo, "view", v => v["board"]!["buildings"]!.AsArray().Count > 0);
            Assert.True(game.Record.History.Count > before);

            // The lobby comes back only once the game has ended
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "lobby" });
            Assert.Equal("The game hasn't ended yet.", (string?)(await Expect(ada, "error"))["message"]);
        }

        [Fact]
        public async Task ABotStandsInForAPlayerWhoLeftAndTheSeatComesBack()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), rules: new RoomRules(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300)));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(bo, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            Assert.Equal(SeatKind.Human, game.Seats[1]);

            bo.Abort();
            bo.Dispose();
            await WaitFor(() => game.Seats[1] == SeatKind.PIMCEasy);
            using ClientWebSocket back = await Connect(server, Guest("Bo", room: code));
            await Expect(back, "joined");
            await WaitFor(() => game.Seats[1] == SeatKind.Human);
            Assert.Equal(1, (int?)(await Expect(back, "view"))["actions"]!["player"]);
        }

        [Fact]
        public async Task TheGameWaitsOnAPlayerWhoLeftOnlyBrieflyAndTheOthersSeeHowLong()
        {
            // Ada's seat acts first: gone, a bot takes it after the turn's grace, while Bo, gone too, keeps the game's
            using Match match = NewMatch();
            RoomRules rules = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)) { TurnGrace = TimeSpan.FromMilliseconds(300) };
            await using SimulationServer server = await Start(match, Config(), rules: rules);
            ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
            await Expect(cy, "joined");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(cy, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            Assert.Equal(0, game.ActingPlayer);

            ada.Abort();
            ada.Dispose();
            bo.Abort();
            bo.Dispose();
            await WaitFor(() => game.Seats[0] == SeatKind.PIMCEasy);
            Assert.Equal(SeatKind.Human, game.Seats[1]);

            // The watcher's room view says who is gone, since when, and the graces, so the page counts down
            JsonNode room = await Expect(cy, "room", r => r["seats"]![1]?["connected"] is JsonNode c && !(bool)c);
            Assert.Equal(0.3, (double)room["graces"]!["turn"]!, 3);
            Assert.Equal(30, (double)room["graces"]!["game"]!, 3);
            double goneFor = (double)room["seats"]![1]!["goneFor"]!;
            Assert.InRange(goneFor, 0, 10);
            Assert.Null(room["seats"]![2]!["goneFor"]);
            // And that a bot plays Ada's seat (taken after the turn's grace, kept until she returns), not the seat of Cy, who stayed
            room = await Expect(cy, "room", r => r["seats"]![0]?["botPlays"] is JsonNode b && (bool)b);
            Assert.False((bool)room["seats"]![2]!["botPlays"]!);
        }

        [Fact]
        public async Task ARoomNobodyIsInClosesAfterItsIdleTime()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config() with { Rooms = Config().Rooms! with { IdleMinutes = 0 } },
                rules: new RoomRules(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)));
            ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            ada.Abort();
            ada.Dispose();
            await WaitFor(() => server.Rooms.MatchOf(code) == null && server.Rooms.Count == 0);
            Assert.Equal("There is no game with this code.", await Refusal(await Connect(server, Guest("Ada", room: code))));
        }

        private static async Task WaitFor(Func<bool> condition)
        {
            for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
            Assert.True(condition());
        }

        [Fact]
        public async Task ARoomsLinkServesThePageWithAPreviewAndTheScriptsComeFromAVersionedPath()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("<b>Ada</b>", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };

            HttpResponseMessage page = await http.GetAsync($"/{code.ToLowerInvariant()}");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            string html = await page.Content.ReadAsStringAsync();
            Assert.Contains($"<meta property=\"og:title\" content=\"Join game {code} of Lanzenbrecher\">", html);
            Assert.Contains($"<meta property=\"og:url\" content=\"https://play.lanzenbrecher.test/{code}\">", html);
            // The names stay out of the preview, and nothing from a page reaches the HTML unescaped
            Assert.DoesNotContain("Ada", html);
            JsonNode config = PageConfig(html);
            Assert.Equal(code, (string?)config["room"]);
            Assert.True((bool)config["rooms"]!);
            Assert.Null(config["discordClientId"]);

            // A code nobody has: the page all the same, which tells the visitor once it connects. Its preview is the same but
            // for the code, so a script can't find the open games over plain requests past the lockout for wrong codes
            string other = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];
            string otherHtml = await http.GetStringAsync($"/{other}");
            Assert.Equal(other, (string?)PageConfig(otherHtml)["room"]);
            Assert.Equal(html.Replace(code, "CODE"), otherHtml.Replace(other, "CODE"));
            // Paths that aren't codes are no room
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/K7QX0")).StatusCode);

            // The front page names no room. The scripts come from a path of this build, cached for good, and not from another
            string front = await http.GetStringAsync("/");
            Assert.Null(PageConfig(front)["room"]);
            string build = (string)PageConfig(front)["build"]!;
            Assert.Matches("^[0-9a-f]{12}$", build);
            Assert.Contains($"src=\"/v/{build}/src/main.js\"", front);
            HttpResponseMessage script = await http.GetAsync($"/v/{build}/src/main.js");
            Assert.Equal(HttpStatusCode.OK, script.StatusCode);
            Assert.Contains("immutable", script.Headers.CacheControl!.ToString());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/v/000000000000/src/main.js")).StatusCode);
            // The page itself is never cached
            Assert.True((await http.GetAsync("/")).Headers.CacheControl!.NoCache);
        }

        private static JsonNode PageConfig(string html)
        {
            const string open = "<script type=\"application/json\" id=\"lanzenbrecher-config\">";
            int start = html.IndexOf(open, StringComparison.Ordinal);
            Assert.True(start >= 0, "no configuration in the page");
            start += open.Length;
            string json = html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)];
            Assert.DoesNotContain("<", json);
            return JsonNode.Parse(json)!;
        }

        [Fact]
        public async Task DiscordUsersOfOneInstanceShareARoomThatBrowserGuestsJoinByCode()
        {
            DiscordAuthTests.FakeDiscord fake = new();
            fake.Answers["POST /api/oauth2/token"] = (HttpStatusCode.OK, """{"access_token": "token-of-nelly"}""");
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "111", "username": "nelly", "global_name": "Nelly"}""");
            fake.Answers["GET /api/applications/1234567890/activity-instances/i-77"] = (HttpStatusCode.OK,
                """{"application_id": "1234567890", "instance_id": "i-77", "users": ["111", "222"]}""");
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(discord: true), fake);
            string discordOrigin = $"https://{ClientId}.discordsays.com";

            // The page trades its code for a token through the server, which keeps the app's secret
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            HttpRequestMessage exchange = new(HttpMethod.Post, "/.proxy/api/discord/token") { Content = new StringContent("""{"code": "abc123"}""", Encoding.UTF8, "application/json") };
            exchange.Headers.Add("Origin", discordOrigin);
            HttpResponseMessage answer = await http.SendAsync(exchange);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("token-of-nelly", (string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["access_token"]);
            // Not for pages from elsewhere
            HttpRequestMessage foreign = new(HttpMethod.Post, "/api/discord/token") { Content = new StringContent("""{"code": "abc123"}""", Encoding.UTF8, "application/json") };
            foreign.Headers.Add("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(foreign)).StatusCode);

            JsonObject DiscordHello(string token) => new() { ["type"] = "hello", ["discord"] = new JsonObject { ["accessToken"] = token, ["instanceId"] = "i-77" } };
            using ClientWebSocket nelly = await Connect(server, DiscordHello("token-of-nelly"), discordOrigin, "/.proxy/room");
            string code = (string)(await Expect(nelly, "joined"))["code"]!;
            JsonNode room = await Expect(nelly, "room");
            Assert.True((bool)room["discord"]!);
            Assert.Equal(["Nelly", null, null, null], SeatNames(room));
            Assert.True((bool)room["seats"]![0]!["discord"]!);

            // The second user of the instance comes to the same room
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "222", "username": "otto", "global_name": null}""");
            using ClientWebSocket otto = await Connect(server, DiscordHello("token-of-otto"), discordOrigin, "/room");
            Assert.Equal(code, (string?)(await Expect(otto, "joined"))["code"]);
            Assert.Equal(["Nelly", "otto", null, null], SeatNames(await Expect(otto, "room")));

            // Someone Discord doesn't list in the instance is refused, and so is a token Discord doesn't know
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "333", "username": "mallory"}""");
            Assert.Equal("Discord doesn't list you in this activity.", await Refusal(await Connect(server, DiscordHello("token-of-mallory"), discordOrigin)));
            fake.Answers.Remove("GET /api/users/@me");
            Assert.Equal("Discord didn't confirm who you are.", await Refusal(await Connect(server, DiscordHello("token-unknown"), discordOrigin)));

            // A friend without Discord joins the same room by its link
            using ClientWebSocket guest = await Connect(server, Guest("Gus", room: code));
            JsonNode shared = await Expect(guest, "room");
            Assert.Equal(["Nelly", "otto", "Gus", null], SeatNames(shared));
            Assert.False((bool)shared["seats"]![2]!["discord"]!);
            Assert.True((bool)shared["discord"]!);
            // The server never sent the user's token anywhere but to Discord, and the secrets only there
            Assert.All(fake.Requests, r => Assert.StartsWith("https://discord.test/api/", r.request.RequestUri!.ToString()));
        }

        [Fact]
        public async Task ALinksCodeBringsANewActivityInstanceIntoItsGame()
        {
            // A Discord link to a game (discord.com/activities/APP?custom_id=CODE) launches the activity wherever it is clicked,
            // in an instance of its own: its users come to that game while it is open, otherwise to a game of their own
            DiscordAuthTests.FakeDiscord fake = new();
            foreach ((string instance, string users) in new[] { ("i-88", "\"111\", \"222\""), ("i-99", "\"333\""), ("i-66", "\"444\", \"555\""), ("i-55", "\"666\""), ("i-44", "\"777\"") })
                fake.Answers[$"GET /api/applications/1234567890/activity-instances/{instance}"] = (HttpStatusCode.OK,
                    $$"""{"application_id": "1234567890", "instance_id": "{{instance}}", "users": [{{users}}]}""");
            void User(string id, string name) => fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, $$"""{"id": "{{id}}", "username": "{{name}}"}""");
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(discord: true), fake);
            string discordOrigin = $"https://{ClientId}.discordsays.com";
            static JsonObject Hello(string instance, string? room = null)
            {
                JsonObject discord = new() { ["accessToken"] = "token", ["instanceId"] = instance };
                if (room != null) discord["room"] = room;
                return new JsonObject { ["type"] = "hello", ["discord"] = discord };
            }

            // A game opened in a browser, shared as a Discord link
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;

            // The link's code (in either case) brings the instance's first user into that game, and the instance's next users
            // follow without it
            User("111", "nelly");
            using ClientWebSocket nelly = await Connect(server, Hello("i-88", code.ToLowerInvariant()), discordOrigin);
            Assert.Equal(code, (string?)(await Expect(nelly, "joined"))["code"]);
            User("222", "otto");
            using ClientWebSocket otto = await Connect(server, Hello("i-88"), discordOrigin);
            Assert.Equal(code, (string?)(await Expect(otto, "joined"))["code"]);
            Assert.Equal(["Ada", "nelly", "otto", null], SeatNames(await Expect(otto, "room")));

            // The code of no open game, or no code at all: the instance gets a game of its own
            User("333", "cy");
            string gone = code == "22222" ? "33333" : "22222";
            using ClientWebSocket cy = await Connect(server, Hello("i-99", gone), discordOrigin);
            string own = (string)(await Expect(cy, "joined"))["code"]!;
            Assert.NotEqual(code, own);
            Assert.NotEqual(gone, own);

            // A locked game takes nobody by its link, and the instance stays free for a game of its own
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "lock" });
            await Expect(ada, "room", r => (bool)r["locked"]!);
            User("444", "dora");
            Assert.Equal("This game is locked.", await Refusal(await Connect(server, Hello("i-66", code), discordOrigin)));
            User("555", "eli");
            using ClientWebSocket eli = await Connect(server, Hello("i-66"), discordOrigin);
            string eliRoom = (string)(await Expect(eli, "joined"))["code"]!;
            Assert.NotEqual(code, eliRoom);
            Assert.NotEqual(own, eliRoom);

            // Once the game closes, the instances it took in are free again: a newcomer of i-88 opens a game of its own
            Assert.True(server.Rooms!.CloseRoom(code));
            User("111", "nelly");
            using ClientWebSocket again = await Connect(server, Hello("i-88"), discordOrigin);
            string fresh = (string)(await Expect(again, "joined"))["code"]!;
            Assert.NotEqual(code, fresh);

            // New games paused by an admin: a new instance opens no game, but a link still brings it into an open one
            Assert.Null(server.Rooms.ChangeSettings(new JsonObject { ["paused"] = true }));
            User("666", "fay");
            Assert.Equal("Maintenance mode: new games are paused for now. Please try again later.", await Refusal(await Connect(server, Hello("i-55"), discordOrigin)));
            User("777", "gil");
            using ClientWebSocket gil = await Connect(server, Hello("i-44", own), discordOrigin);
            Assert.Equal(own, (string?)(await Expect(gil, "joined"))["code"]);
        }

        [Fact]
        public async Task TheActivitysOriginIsLetInOnlyWithDiscordConfigured()
        {
            string discordOrigin = $"https://{ClientId}.discordsays.com";
            using (Match match = NewMatch())
            await using (SimulationServer server = await Start(match, Config()))
            {
                using ClientWebSocket socket = new();
                socket.Options.SetRequestHeader("Origin", discordOrigin);
                await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
            }
            using (Match match = NewMatch())
            await using (SimulationServer server = await Start(match, Config(discord: true), new DiscordAuthTests.FakeDiscord()))
            {
                foreach (string origin in new[] { "https://evil.example", "https://1234567890.discordsays.com.evil.example", "https://999.discordsays.com", "null" })
                {
                    using ClientWebSocket socket = new();
                    socket.Options.SetRequestHeader("Origin", origin);
                    await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
                }
                // Let in: refused by the room host itself, which wants a Discord sign-in from the activity's pages
                Assert.Equal("Inside Discord, everyone signs in through Discord.", await Refusal(await Connect(server, Guest("Ada", create: true), discordOrigin)));
            }
        }

        [Fact]
        public async Task BehindALocalProxyTheVisitorsAddressAndSchemeComeFromItsHeaders()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(proxy: true));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            string wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];

            // One visitor's wrong codes lock out that visitor, not everyone behind the proxy
            Dictionary<string, string> eve = new() { ["X-Forwarded-For"] = "198.51.100.7" };
            for (int i = 0; i < 3; i++) await Refusal(await Connect(server, Guest("Eve", room: wrong), headers: eve));
            Assert.StartsWith("Too many failed logins", await Refusal(await Connect(server, Guest("Eve", room: code), headers: eve)));
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code), headers: new() { ["X-Forwarded-For"] = "198.51.100.8" });
            await Expect(bo, "joined");

            // The page came over HTTPS to the proxy: its origin is https, which the forwarded scheme makes the server's own
            using ClientWebSocket secure = await Connect(server, Guest("Sy", room: code), "https://play.lanzenbrecher.test",
                headers: new() { ["X-Forwarded-Proto"] = "https", ["Host"] = "play.lanzenbrecher.test" });
            await Expect(secure, "joined");
        }

        [Fact]
        public async Task WithoutAProxyTheForwardedHeadersAreIgnored()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(proxy: false));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            string wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];
            // Claiming other addresses doesn't escape the lockout
            for (int i = 0; i < 3; i++) await Refusal(await Connect(server, Guest("Eve", room: wrong), headers: new() { ["X-Forwarded-For"] = $"198.51.100.{i}" }));
            Assert.StartsWith("Too many failed logins", await Refusal(await Connect(server, Guest("Eve", room: code), headers: new() { ["X-Forwarded-For"] = "198.51.100.99" })));
            // Nor does a claimed scheme make a foreign origin the server's own
            using ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", "https://play.lanzenbrecher.test");
            socket.Options.SetRequestHeader("Host", "play.lanzenbrecher.test");
            socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
        }

        private static HttpRequestMessage AdminRequest(HttpMethod method, string path, string? token, Dictionary<string, string>? headers = null)
        {
            HttpRequestMessage request = new(method, path);
            if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            foreach ((string name, string value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
            return request;
        }

        [Fact]
        public async Task AdminsSeeEveryRoomWithItsMembersAndItsGame()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string first = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: first));
            await Expect(bo, "joined");
            using ClientWebSocket cy = await Connect(server, Guest("Cy", create: true));
            string second = (string)(await Expect(cy, "joined"))["code"]!;
            await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(cy, "view");

            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            HttpResponseMessage answer = await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret"));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            JsonArray rooms = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["rooms"]!.AsArray();
            Assert.Equal([first, second], rooms.Select(r => (string?)r!["code"]));
            JsonNode lobby = rooms[0]!, playing = rooms[1]!;
            Assert.Equal("lobby", (string?)lobby["phase"]);
            Assert.Equal(["Ada", "Bo"], lobby["members"]!.AsArray().Select(m => (string?)m!["name"]));
            Assert.Equal([0, 1], lobby["members"]!.AsArray().Select(m => (int?)m!["seat"]));
            Assert.All(lobby["members"]!.AsArray(), m => Assert.True((bool)m!["connected"]!));
            Assert.Null(lobby["game"]);
            Assert.Equal("playing", (string?)playing["phase"]);
            Assert.Equal(0, (int?)playing["game"]!["round"]);
            Assert.Equal(4, playing["game"]!["points"]!.AsArray().Count);
            Assert.Equal(["Human", "MCTS Easy", "MCTS Easy", "MCTS Easy"], playing["game"]!["seats"]!.AsArray().Select(s => (string?)s));
            // How the server process fares: its memory, the GC's heap and what it holds, how long it runs
            JsonNode stats = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["server"]!;
            Assert.True((double)stats["memoryMB"]! > 0);
            Assert.True((double)stats["gcCommittedMB"]! >= (double)stats["gcHeapMB"]! * 0.5);
            Assert.True((double)stats["uptimeMinutes"]! >= 0);
            Assert.NotNull(stats["serverGC"]);
            // And the .NET it runs on, as the admins' page shows it
            Assert.Equal(Environment.Version.ToString(), (string?)stats["runtime"]);

            // An admin closes a room: its pages are told, and it is gone
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(AdminRequest(HttpMethod.Post, $"/api/admin/rooms/{second}/close", "admin-secret"))).StatusCode);
            JsonNode closed = (await Receive(cy) is JsonNode m && (string?)m["type"] == "ClosedEvent" ? m : await Expect(cy, "ClosedEvent"));
            Assert.Equal("An admin closed this game.", (string?)closed["reason"]);
            Assert.Null(server.Rooms!.MatchOf(second));
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(AdminRequest(HttpMethod.Post, $"/api/admin/rooms/{second}/close", "admin-secret"))).StatusCode);
            Assert.Single(JsonNode.Parse(await (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret"))).Content.ReadAsStringAsync())!["rooms"]!.AsArray());
        }

        // An admin's request with an optional JSON body: the status and the answer
        private static async Task<(HttpStatusCode status, JsonNode answer)> Admin(HttpClient http, HttpMethod method, string path, JsonNode? body = null)
        {
            HttpRequestMessage request = AdminRequest(method, path, "admin-secret");
            if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await http.SendAsync(request);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
        }

        private static string?[] Levels(JsonNode? levels) => levels!.AsArray().Select(l => (string?)l).ToArray();

        [Fact]
        public async Task AdminsSwitchBotLevelsOffAndPauseNewGames()
        {
            string path = Path.Combine(Path.GetTempPath(), $"lanzenbrecher-rooms-{Guid.NewGuid():N}.json");
            try
            {
                using Match match = NewMatch();
                ServerConfig config = Config();
                config = config with { Rooms = config.Rooms! with { DefaultBots = SeatKind.PIMCHard } };
                await using SimulationServer server = await Start(match, config, configPath: path);
                using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };

                // At first every level is on and nothing paused
                JsonNode settings = (await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["settings"]!;
                Assert.False((bool)settings["paused"]!);
                Assert.Equal(["easy", "medium", "hard"], Levels(settings["botLevels"]));
                using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
                string code = (string)(await Expect(ada, "joined"))["code"]!;
                Assert.Equal("hard", (string?)(await Expect(ada, "room"))["bots"]);

                // Hard switched off: the lobby moves to the highest level still on, offers only those, and the host can't
                // choose hard again
                (HttpStatusCode status, JsonNode answer) = await Admin(http, HttpMethod.Post, "/api/admin/rooms/settings", new JsonObject { ["botLevels"] = new JsonArray("easy", "medium") });
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(["easy", "medium"], Levels(answer["settings"]!["botLevels"]));
                JsonNode room = await Expect(ada, "room", r => (string?)r["bots"] == "medium");
                Assert.Equal(["easy", "medium"], Levels(room["botLevels"]));
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "bots", ["level"] = "hard" });
                Assert.Equal("That bot level is switched off right now.", (string?)(await Expect(ada, "error"))["message"]);
                // A new room gets the nearest level that is on instead of the default
                using (ClientWebSocket dora = await Connect(server, Guest("Dora", create: true)))
                    Assert.Equal("medium", (string?)(await Expect(dora, "room"))["bots"]);
                // One level always stays on, and only known ones
                foreach (JsonNode levels in new JsonNode[] { new JsonArray(), new JsonArray("easy", "impossible"), JsonValue.Create("easy") })
                    Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/settings", new JsonObject { ["botLevels"] = levels })).status);
                Assert.Equal(["easy", "medium"], Levels((await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["settings"]!["botLevels"]));

                // Paused (maintenance mode): no new rooms and no new games, while an open room still takes newcomers. The
                // page says so before anyone tries
                Assert.False((bool)PageConfig(await http.GetStringAsync("/"))["maintenance"]!);
                Assert.Equal(HttpStatusCode.OK, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/settings", new JsonObject { ["paused"] = true })).status);
                await Expect(ada, "room", r => (bool)r["paused"]!);
                Assert.True((bool)PageConfig(await http.GetStringAsync("/"))["maintenance"]!);
                Assert.True((bool)PageConfig(await http.GetStringAsync($"/{code}"))["maintenance"]!);
                const string Paused = "Maintenance mode: new games are paused for now. Please try again later.";
                Assert.Equal(Paused, await Refusal(await Connect(server, Guest("Bo", create: true))));
                using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
                Assert.Equal(code, (string?)(await Expect(cy, "joined"))["code"]);
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
                Assert.Equal(Paused, (string?)(await Expect(ada, "error"))["message"]);
                Assert.Null(server.Rooms!.MatchOf(code));

                // Both are saved with the server's configuration, so a restart keeps them
                RoomsConfig saved = ServerConfig.Load(path).Rooms!;
                Assert.True(saved.Paused);
                Assert.Equal([SeatKind.PIMCEasy, SeatKind.PIMCMedium], saved.BotLevels);

                // Resumed: the game starts, its bots on the level that is on
                Assert.Equal(HttpStatusCode.OK, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/settings", new JsonObject { ["paused"] = false })).status);
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
                await Expect(ada, "view");
                Assert.Equal([SeatKind.Human, SeatKind.Human, SeatKind.PIMCMedium, SeatKind.PIMCMedium], server.Rooms!.MatchOf(code)!.Seats);
                Assert.False(ServerConfig.Load(path).Rooms!.Paused);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public async Task AdminsCloseAllLobbiesOrAllRooms()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "joined");
            using ClientWebSocket cy = await Connect(server, Guest("Cy", create: true));
            string playing = (string)(await Expect(cy, "joined"))["code"]!;
            await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(cy, "view");

            // The lobbies only: the running game stays
            (HttpStatusCode status, JsonNode answer) = await Admin(http, HttpMethod.Post, "/api/admin/rooms/close", new JsonObject { ["which"] = "lobbies" });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(1, (int)answer["closed"]!);
            Assert.Equal("An admin closed this game.", (string?)(await Expect(ada, "ClosedEvent"))["reason"]);
            Assert.Equal([playing], (await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["rooms"]!.AsArray().Select(r => (string?)r!["code"]));

            // Then everything
            Assert.Equal(1, (int)(await Admin(http, HttpMethod.Post, "/api/admin/rooms/close", new JsonObject { ["which"] = "all" })).answer["closed"]!);
            Assert.Equal("An admin closed this game.", (string?)(await Expect(cy, "ClosedEvent"))["reason"]);
            Assert.Empty((await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["rooms"]!.AsArray());
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/close", new JsonObject { ["which"] = "some" })).status);
        }

        [Fact]
        public async Task OnlyAdminsFromThisMachineSeeTheRooms()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(proxy: true));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "seat-secret"))).StatusCode);
            // A page from elsewhere, even with the token
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret", new() { ["Origin"] = "https://evil.example" }))).StatusCode);
            // From another computer behind the proxy: not without AllowRemoteAdmins
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret", new() { ["X-Forwarded-For"] = "203.0.113.5" }))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret"))).StatusCode);

            // Wrong tokens lock the address out, the right one included
            Dictionary<string, string> eve = new() { ["X-Forwarded-For"] = "198.51.100.66" };
            for (int i = 0; i < 3; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", $"guess-{i}", eve))).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret", eve))).StatusCode);

            await using SimulationServer remote = await Start(NewMatch(), Config(proxy: true) with { AllowRemoteAdmins = true });
            using HttpClient remoteHttp = new() { BaseAddress = new Uri(Origin(remote)) };
            Assert.Equal(HttpStatusCode.OK, (await remoteHttp.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/rooms", "admin-secret", new() { ["X-Forwarded-For"] = "203.0.113.5" }))).StatusCode);
        }

        [Fact]
        public async Task TheAdminPageIsServed()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            string html = await http.GetStringAsync("/admin");
            string build = (string)PageConfig(html)["build"]!;
            Assert.Contains($"src=\"/v/{build}/src/admin.js\"", html);
        }

        [Fact]
        public async Task ARemovedMemberIsToldAndCantComeBack()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            string boId = (string)(await Expect(bo, "joined"))["member"]!;
            await Expect(ada, "room", r => r["seats"]![1] != null);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "kick", ["member"] = boId });
            Assert.Equal("The host removed you from this game.", (string?)(await Expect(bo, "ClosedEvent"))["reason"]);
            Assert.Null(await Receive(bo));
            Assert.Equal([null, null, null], SeatNames(await Expect(ada, "room", r => r["seats"]![1] == null))[1..]);
            Assert.Equal("The host removed you from this game.", await Refusal(await Connect(server, Guest("Bo", room: code))));
        }

        [Fact]
        public async Task APageStillSendingWhenItIsRemovedIsToldWhy()
        {
            // The server reads on after its close until the page answers it: what the page sent meanwhile, left unread, would
            // make the server's side reset the connection, and the page would lose the reason with it
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            for (int round = 0; round < 5; round++)
            {
                using ClientWebSocket bo = await Connect(server, Guest($"Bo{round}", room: code));
                string boId = (string)(await Expect(bo, "joined"))["member"]!;
                await Expect(ada, "room", r => r["seats"]!.AsArray().Any(s => (string?)s?["member"] == boId));
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "kick", ["member"] = boId });
                for (int i = 0; i < 30; i++)
                {
                    await Send(bo, new JsonObject { ["type"] = "seen" });
                    await Task.Delay(5);
                }
                await Task.Delay(100);
                Assert.Equal("The host removed you from this game.", (string?)(await Expect(bo, "ClosedEvent"))["reason"]);
                Assert.Null(await Receive(bo));
            }
        }

        [Fact]
        public async Task APageThatLeavesGetsTheServersAnswerToItsClose()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "room");
            await ada.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            // Whatever was on its way, then the server's own close: a finished handshake, not a dropped connection
            while (await Receive(ada, ack: false) != null) { }
            Assert.Equal(WebSocketState.Closed, ada.State);
        }

        [Fact]
        public async Task APageThatTakesNoViewGetsNoMoreUntilItDoes()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            // The first view of the room, not acknowledged
            JsonNode first = (await Receive(ada, ack: false))!;
            Assert.Equal("room", (string?)first["type"]);
            Assert.Equal(["Ada", null, null, null], SeatNames(first["room"]!));

            // Three others come: nothing more for the page meanwhile
            List<ClientWebSocket> others = [];
            foreach (string name in new[] { "Bo", "Cy", "Di" })
            {
                others.Add(await Connect(server, Guest(name, room: code)));
                await Expect(others[^1], "joined");
            }
            Task<JsonNode?> next = Receive(ada, ack: false);
            Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(1000)));

            // Once it says it took the view, the latest one comes, with everyone in it
            await Send(ada, new JsonObject { ["type"] = "seen" });
            JsonNode latest = (await next)!;
            Assert.Equal("room", (string?)latest["type"]);
            Assert.Equal(["Ada", "Bo", "Cy", "Di"], SeatNames(latest["room"]!));
            foreach (ClientWebSocket other in others) other.Dispose();
        }

        [Fact]
        public void TheBuildIsNamedByTheFilesContent()
        {
            string root = Path.Combine(Path.GetTempPath(), $"lanzenbrecher-webpage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(root, "src"));
            try
            {
                File.WriteAllText(Path.Combine(root, "index.html"), "<html><head></head><body><script type=\"module\" src=\"src/main.js\"></script></body></html>");
                File.WriteAllText(Path.Combine(root, "src", "main.js"), "console.log(1);");
                string first = WebPage.Load(root).Build;
                Assert.Equal(first, WebPage.Load(root).Build);
                // The same size and name, other bytes
                File.WriteAllText(Path.Combine(root, "src", "main.js"), "console.log(2);");
                string second = WebPage.Load(root).Build;
                Assert.NotEqual(first, second);
                // Another name, same bytes
                File.Move(Path.Combine(root, "src", "main.js"), Path.Combine(root, "src", "main2.js"));
                Assert.NotEqual(second, WebPage.Load(root).Build);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public async Task AnEmptyLobbyClosesAfterTheGraceAndAGameWaitsForItsPlayers()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), rules: new RoomRules(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)));
            ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "joined");
            ada.Abort();
            ada.Dispose();
            // Long before the idle time of five minutes: a lobby nobody is in holds no table
            await WaitFor(() => server.Rooms!.Count == 0);

            // A game nobody is in for a moment stays, for its players to come back
            ClientWebSocket bo = await Connect(server, Guest("Bo", create: true));
            string game = (string)(await Expect(bo, "joined"))["code"]!;
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(bo, "view");
            bo.Abort();
            bo.Dispose();
            await Task.Delay(1000);
            Assert.NotNull(server.Rooms!.MatchOf(game));
        }

        [Fact]
        public async Task OneAddressOpensOnlySoManyPagesAndOneMemberOnlySoManyTabs()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config() with { Rooms = Config().Rooms! with { MaxConnectionsPerAddress = 4 } });
            List<ClientWebSocket> pages = [];
            try
            {
                pages.Add(await Connect(server, Guest("Ada", create: true)));
                string code = (string)(await Expect(pages[0], "joined"))["code"]!;
                for (int i = 0; i < 2; i++)
                {
                    pages.Add(await Connect(server, Guest("Ada", room: code)));
                    await Expect(pages[^1], "joined");
                }
                Assert.Equal("You have this game open in too many tabs.", await Refusal(await Connect(server, Guest("Ada", room: code))));
                // The refused tab's connection is given back just after it closed
                pages.Add(await ConnectSoon(server, Guest("Bo", room: code)));
                await Expect(pages[^1], "joined");
                // The fifth connection from the address isn't taken at all
                using ClientWebSocket fifth = new();
                fifth.Options.SetRequestHeader("Origin", Origin(server));
                await Assert.ThrowsAnyAsync<WebSocketException>(() => fifth.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
                // Once one closes, the address may open another
                pages[^1].Abort();
                pages[^1].Dispose();
                pages.RemoveAt(pages.Count - 1);
                ClientWebSocket again = await ConnectSoon(server, Guest("Bo", room: code));
                pages.Add(again);
                await Expect(again, "joined");
            }
            finally
            {
                foreach (ClientWebSocket page in pages) page.Dispose();
            }
        }

        [Fact]
        public async Task APageThatFloodsTheServerWithMessagesIsClosed()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "joined");
            // Thousands of messages without reading the answers
            int sent = 0;
            try
            {
                for (; sent < 5000; sent++)
                    await ada.SendAsync(Encoding.UTF8.GetBytes("x"), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // Closed by the server meanwhile
            }
            int received = 0;
            try
            {
                while (await Receive(ada) != null) received++;
            }
            catch (WebSocketException)
            {
                // Closed
            }
            Assert.True(received < 300, $"{received} answers to {sent} messages before the page was closed");
        }

        [Fact]
        public async Task AGameThatCantStartLeavesTheRoomInTheLobby()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), newMatch: _ => throw new InvalidOperationException("No value net."));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Expect(ada, "room");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            // Without the reason, which may name the server's files: that goes to its log
            Assert.Equal("The game couldn't start. Try again in a moment.", (string?)(await Expect(ada, "error"))["message"]);
            Assert.Equal("lobby", (string?)(await Expect(ada, "room"))["phase"]);
            Assert.Null(server.Rooms!.MatchOf(code));
        }

        [Fact]
        public async Task ActivityPagesSignInThroughDiscordAndDontShareTheProxysLockout()
        {
            DiscordAuthTests.FakeDiscord fake = new();
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "111", "username": "nelly"}""");
            fake.Answers["GET /api/applications/1234567890/activity-instances/i-77"] = (HttpStatusCode.OK,
                """{"application_id": "1234567890", "instance_id": "i-77", "users": ["111"]}""");
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(discord: true), fake);
            string discordOrigin = $"https://{ClientId}.discordsays.com";
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            string wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];

            // From the activity's pages nobody joins as a guest, so nobody there can lock out the proxy's address (which
            // every user of the activity comes from)
            Assert.Equal("Inside Discord, everyone signs in through Discord.", await Refusal(await Connect(server, Guest("Eve", room: wrong), discordOrigin)));
            // The address locked out by a browser's wrong codes
            for (int i = 0; i < 3; i++) await Refusal(await Connect(server, Guest("Eve", room: wrong)));
            Assert.StartsWith("Too many failed logins", await Refusal(await Connect(server, Guest("Eve", room: code))));
            // A Discord user from the same address still gets in: Discord vouches for them
            JsonObject hello = new() { ["type"] = "hello", ["discord"] = new JsonObject { ["accessToken"] = "token-of-nelly", ["instanceId"] = "i-77" } };
            using ClientWebSocket nelly = await Connect(server, hello, discordOrigin);
            await Expect(nelly, "joined");
        }

        [Fact]
        public async Task AnIPv6AddressIsLockedOutWithItsNetwork()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(proxy: true));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            string wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];
            // Three addresses of one /64 count as one
            foreach (string address in new[] { "2001:db8:1:2::1", "2001:db8:1:2::2", "2001:db8:1:2:ffff::3" })
                await Refusal(await Connect(server, Guest("Eve", room: wrong), headers: new() { ["X-Forwarded-For"] = address }));
            Assert.StartsWith("Too many failed logins", await Refusal(await Connect(server, Guest("Eve", room: code), headers: new() { ["X-Forwarded-For"] = "2001:db8:1:2::99" })));
            using ClientWebSocket neighbour = await Connect(server, Guest("Bo", room: code), headers: new() { ["X-Forwarded-For"] = "2001:db8:1:3::1" });
            await Expect(neighbour, "joined");
        }

        [Fact]
        public async Task WithoutTheServersOwnMatchOnlyTheRoomsAreThere()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config() with { ServeMatch = false });
            foreach (string path in new[] { "/web", "/match" })
            {
                using ClientWebSocket socket = new();
                if (path == "/web") socket.Options.SetRequestHeader("Origin", Origin(server));
                await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}{path}"), CancellationToken.None));
            }
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "joined");
        }

        [Fact]
        public async Task TheMatchsOwnPathIsntTakenForARoomsLink()
        {
            // "/match" reads as a code, but the match's clients still connect there and a plain request gets the match's
            // answer, not the page
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}{Protocol.Path}"), CancellationToken.None);
            Assert.Equal(WebSocketState.Open, socket.State);
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using HttpResponseMessage answer = await http.GetAsync(Protocol.Path);
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        }

        #region Clients without a page
        // A client without a page (the C# client): it sends no Origin (browsers always do), says the protocol's version in
        // its hello, and gets the room's views and the match's own events for its seat
        private static async Task<ClientWebSocket> ConnectClient(SimulationServer server, JsonObject hello)
        {
            ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
            return socket;
        }

        private static JsonObject ClientHello(string who, string? room = null, bool create = false, int version = Protocol.Version)
        {
            JsonObject hello = Guest(who, room, create);
            hello["version"] = version;
            return hello;
        }

        // The client's next message of a type (the room's in lower case, the match's events by their class's name), passing
        // over others; it acknowledges nothing
        private static async Task<JsonNode> ExpectClient(ClientWebSocket socket, string type, Func<JsonNode, bool>? until = null)
        {
            for (int i = 0; i < 400; i++)
            {
                JsonNode message = await Receive(socket, ack: false) ?? throw new Xunit.Sdk.XunitException($"Closed while waiting for {type}.");
                if ((string?)message["type"] != type) continue;
                JsonNode body = message[type] ?? message;
                if (until == null || until(body)) return body;
            }
            throw new Xunit.Sdk.XunitException($"No {type} came.");
        }

        private static async Task<T> ExpectEvent<T>(ClientWebSocket socket, Func<T, bool>? until = null) where T : MatchEvent
        {
            for (int i = 0; i < 400; i++)
            {
                JsonNode message = await ExpectClient(socket, typeof(T).Name);
                if (Protocol.DeserializeEvent(message.ToJsonString()) is T e && (until == null || until(e))) return e;
            }
            throw new Xunit.Sdk.XunitException($"No {typeof(T).Name} came.");
        }

        [Fact]
        public void AClientsMoveCapHoldsTheLongestRealMovesWithRoomToSpare()
        {
            // An offer with every resource on both sides, two-digit counts, every seat asked: the longest move there is, and
            // a counteroffer alike
            CardSet<ResourceCardType> Full()
            {
                CardSet<ResourceCardType> cards = new();
                foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes) cards.Add(type, 19);
                return cards;
            }
            foreach (Common.Actions.Action move in new Common.Actions.Action[] { new Common.Actions.OfferTradeAction(3, Full(), Full(), 0b1111),
                new Common.Actions.CounterTradeAction(3, Full(), Full()) })
                Assert.InRange(Protocol.Serialize(new PlayMove(move)).Length, 200, RoomHost.MaxClientMoveLength / 3);
            // And no larger than it needs to be: crafted YAML twice this long took about 20 ms to read, at 64 KB about 2 s
            Assert.InRange(RoomHost.MaxClientMoveLength, 900, 1024);
        }

        private static Task SendCommand(ClientWebSocket socket, Command command) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(Protocol.Serialize(command)), WebSocketMessageType.Text, true, CancellationToken.None);

        [Fact]
        public async Task AClientWithoutAPageOpensARoomStartsItAndPlaysItsSeatThroughTheMatchsEvents()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            ClientWebSocket cli = await ConnectClient(server, ClientHello("Cli", create: true));
            JsonNode joined = await ExpectClient(cli, "joined");
            string code = (string)joined["code"]!;
            JsonNode room = await ExpectClient(cli, "room");
            Assert.Equal(["Cli", null, null, null], SeatNames(room));
            Assert.Equal((string?)room["you"], (string?)room["host"]);

            // A page joins the client's room by its code, the client starts the game with the room's own command
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await ExpectClient(cli, "room", r => r["seats"]![1] != null);
            await Send(cli, new JsonObject { ["type"] = "room", ["do"] = "start" });
            Assert.Equal("playing", (string?)(await ExpectClient(cli, "room", r => (string?)r["phase"] == "playing"))["phase"]);

            // The client's game: its session as the player of seat 1, the match's snapshot as that seat sees it, no page views
            WelcomeEvent welcome = await ExpectEvent<WelcomeEvent>(cli);
            Assert.Equal(Role.Player, welcome.Session.Role);
            Assert.Equal(0, welcome.Session.Seat);
            SnapshotEvent snapshot = await ExpectEvent<SnapshotEvent>(cli);
            Assert.NotNull(snapshot.Start);
            ClientGame game = new();
            game.Apply(welcome);
            game.Apply(snapshot);
            Match live = server.Rooms!.MatchOf(code)!;
            Assert.Equal([SeatKind.Human, SeatKind.Human, SeatKind.PIMCEasy, SeatKind.PIMCEasy], live.Seats);

            // A move of another seat and commands that aren't moves change nothing: the first the match refuses, the others the
            // room. Only the client's own seat's move is played
            List<Common.Actions.Action> legal = Common.Actions.LegalActionProvider.GetActionsForState(game.Record.State, 0);
            Common.Actions.FirstInitialSettlementAction settlement = legal.OfType<Common.Actions.FirstInitialSettlementAction>().First();
            await SendCommand(cli, new PlayMove(new Common.Actions.FirstInitialSettlementAction(1, settlement.IntersectionIndex)));
            await ExpectEvent<ErrorEvent>(cli);
            foreach (Command command in new Command[] { new UndoCommand(), new SetSeat(1, SeatKind.PIMCEasy), new SetPlayback(PlaybackState.Default), new RelayMove(settlement) })
            {
                await SendCommand(cli, command);
                Assert.Equal("Only moves of your seat.", (string?)(await ExpectClient(cli, "error"))["message"]);
            }
            // The match's other commands aren't even read (none of the protocol's larger texts, a position or an edit, is parsed
            // from the internet): one whose text wouldn't read as that command is refused alike. A move's text is read, and
            // one that doesn't read is invalid
            foreach (string text in new[] { """{"type": "LoadGame", "state": "[[[", "played": "", "redo": ""}""", """{"type": "ApplyEdit", "edit": "{"}""",
                """{"type": "NoSuchCommand"}""" })
            {
                await Send(cli, JsonNode.Parse(text)!.AsObject());
                Assert.Equal("Only moves of your seat.", (string?)(await ExpectClient(cli, "error"))["message"]);
            }
            await Send(cli, JsonNode.Parse("""{"type": "PlayMove", "action": "[[["}""")!.AsObject());
            Assert.Equal("Invalid message.", (string?)(await ExpectClient(cli, "error"))["message"]);
            // Nor a move's text longer than any real one, even one that would read as this legal move (reading crafted YAML
            // takes time that grows with its length)
            JsonObject padded = JsonNode.Parse(Protocol.Serialize(new PlayMove(settlement)))!.AsObject();
            padded["action"] = (string)padded["action"]! + "  Junk: " + new string('x', 1100) + "\n";
            await Send(cli, padded);
            Assert.Equal("Invalid message.", (string?)(await ExpectClient(cli, "error"))["message"]);
            Assert.Empty(live.Record.History);
            Assert.Equal([SeatKind.Human, SeatKind.Human, SeatKind.PIMCEasy, SeatKind.PIMCEasy], live.Seats);
            await SendCommand(cli, new PlayMove(settlement));
            AppliedEvent applied = await ExpectEvent<AppliedEvent>(cli);
            Assert.IsType<Common.Actions.FirstInitialSettlementAction>(applied.Entry.Action);
            Assert.Single(live.Record.History);
            // The page sees it in its own view
            await Expect(bo, "view", v => v["board"]!["buildings"]!.AsArray().Count > 0);

            // Its road, then a move legal for the second seat, whose turn it is then: still not the client's to make
            game.Apply(applied);
            Common.Actions.Action road = Common.Actions.LegalActionProvider.GetActionsForState(game.Record.State, 0).First();
            GameState after = new(game.Record.State);
            road.Clone().Apply(after);
            Common.Actions.Action theirs = Common.Actions.LegalActionProvider.GetActionsForState(after, 1).First();
            await SendCommand(cli, new PlayMove(road));
            await SendCommand(cli, new PlayMove(theirs));
            // Between the two exactly one move's event: the client gets its own session's events only (the page's session has
            // its own, with that seat's view)
            int moves = 0;
            for (string? type = null; type != nameof(ErrorEvent);)
            {
                JsonNode message = await Receive(cli, ack: false) ?? throw new Xunit.Sdk.XunitException("Closed.");
                type = (string?)message["type"];
                if (type == nameof(AppliedEvent)) moves++;
            }
            Assert.Equal(1, moves);
            Assert.True(theirs.IsValidFor(live.Record.State));
            Assert.Equal(2, live.Record.History.Count);

            // A client that drops comes back to its seat with the game so far
            cli.Abort();
            cli.Dispose();
            using ClientWebSocket again = await ConnectClient(server, ClientHello("Cli", room: code));
            Assert.Equal((string?)joined["member"], (string?)(await ExpectClient(again, "joined"))["member"]);
            Assert.Equal(0, (await ExpectEvent<WelcomeEvent>(again)).Session.Seat);
            Assert.Equal(2, (await ExpectEvent<SnapshotEvent>(again)).History.Count);
        }

        /// <summary>
        /// Whether a position shows nothing hidden: every development card in the hands and the bank unknown
        /// </summary>
        private static bool ShowsNoHiddenCard(GameState state) =>
            state.DevelopmentBank.Get(DevelopmentCardType.Unknown) == state.DevelopmentBank.Count()
            && state.Players.All(p => p.DevelopmentCards.Get(DevelopmentCardType.Unknown) == p.DevelopmentCards.Count()
                && p.NewDevelopmentCards.Get(DevelopmentCardType.Unknown) == p.NewDevelopmentCards.Count() && p.VictoryPoints.DevelopmentCardPoints == 0);

        [Fact]
        public async Task AClientWatchingARoomsGameGetsWhatTheTableShowsNotTheHands()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket cli = await ConnectClient(server, ClientHello("Cli", room: code));
            await ExpectClient(cli, "joined");
            await Send(cli, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 1);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 2);
            // Bots in every seat, as an admin starts it
            Assert.Equal((true, null), server.Rooms!.StartByAdmin(code));

            // The client watches from nobody's seat: the snapshot comes with the view of the history's start, as a seat's does
            WelcomeEvent welcome = await ExpectEvent<WelcomeEvent>(cli);
            Assert.Equal(Role.Spectator, welcome.Session.Role);
            Assert.Equal(BeliefTracker.Public, welcome.Session.Seat);
            SnapshotEvent first = await ExpectEvent<SnapshotEvent>(cli);
            Assert.NotNull(first.Start);
            Assert.True(ShowsNoHiddenCard(first.State));

            // A game well under way, with development cards in the hands: the client gets it as the table shows it to
            // everyone, every development card unknown and no stolen card or drawn card named
            TestUtil.Seed(21);
            GameState truth = TestUtil.NewGame();
            List<Common.Actions.Action> played = [];
            Assert.True(TestUtil.PlayUntil(truth, s => s.Players.Count(p => p.DevelopmentCards.Count() > 0) >= 2 && s.Players.Any(p => p.VictoryPoints.DevelopmentCardPoints > 0)
                && played.OfType<Common.Actions.RobberAction>().Any(r => r.History?.StolenCard is ResourceCardType stolen && stolen != ResourceCardType.Unknown), played));
            Assert.False(ShowsNoHiddenCard(truth));
            Match game = server.Rooms!.MatchOf(code)!;
            game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(truth), [.. played.Select(a => a.Clone())], []));
            SnapshotEvent loaded = await ExpectEvent<SnapshotEvent>(cli, e => e.History.Count == played.Count);
            Assert.True(ShowsNoHiddenCard(loaded.State));
            Assert.True(ShowsNoHiddenCard(loaded.Start!));
            // Exactly the view of nobody's seat, as the trackers of the whole history make it
            GameRecord record = new(new GameState(truth));
            record.Reset(new GameState(truth), played.Select(a => HistoryEntry.Of(a.Clone())), []);
            Assert.Equal(RecordBeliefs.Of(record).View(truth, BeliefTracker.Public), loaded.State);
            for (int seat = 0; seat < 4; seat++)
                Assert.Equal(truth.Players[seat].ResourceCards.Count(), loaded.State.Players[seat].ResourceCards.Count());
            foreach (HistoryEntry entry in loaded.History)
            {
                if (entry.Action is Common.Actions.RobberAction robber) Assert.Equal(ResourceCardType.Unknown, robber.History?.StolenCard ?? ResourceCardType.Unknown);
                if (entry.Action is Common.Actions.BuyDevelopmentCardAction buy) Assert.Equal(DevelopmentCardType.Unknown, buy.History?.DrawnType);
            }

            // The bots' next moves come as views too, never as the full game's
            for (int i = 0; i < 3; i++)
            {
                AppliedEvent applied = await ExpectEvent<AppliedEvent>(cli);
                Assert.NotNull(applied.View);
                if (!applied.View!.HasEnded) Assert.True(ShowsNoHiddenCard(applied.View));
            }
        }

        [Fact]
        public async Task AClientOfAnotherProtocolVersionIsRefusedWithTheReason()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            Assert.Equal(Protocol.VersionMismatch(Protocol.Version - 1, otherIsServer: false),
                await Refusal(await ConnectClient(server, ClientHello("Old", create: true, version: Protocol.Version - 1))));
            // A hello without a version is of version 0
            Assert.Equal(Protocol.VersionMismatch(0, otherIsServer: false), await Refusal(await ConnectClient(server, Guest("Bare", create: true))));
            Assert.Equal(0, server.Rooms!.Count);
            // Under a name that isn't the server's, a client is refused as a page is, and one under a known name is let in
            using ClientWebSocket foreign = new();
            foreign.Options.SetRequestHeader("Host", $"evil.example:{server.Port}");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => foreign.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
            using ClientWebSocket known = new();
            known.Options.SetRequestHeader("Host", $"play.lanzenbrecher.test:{server.Port}");
            await known.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None);
            await known.SendAsync(Encoding.UTF8.GetBytes(ClientHello("Known", create: true).ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
            await ExpectClient(known, "joined");
        }

        // The room simulation's events applied until a condition holds
        private static Task Until(RoomSimulation sim, Func<bool> condition) => WaitFor(() =>
        {
            sim.ProcessEvents();
            return condition();
        });

        [Fact]
        public async Task TheClientChatsWithThePagesAndAnOlderClientGetsNoChatItCantRead()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            Uri uri = new($"ws://127.0.0.1:{server.Port}/room");
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, Chat("Welcome"));
            await ChatLines(ada);

            // The client gets the recent lines after joining, then the page's, and its own reach the page
            using RoomSimulation sim = await RoomSimulation.ConnectAsync(uri, new RoomHello("Cli", Secret("Cli"), code));
            await Until(sim, () => sim.Chat.Count == 1);
            Assert.Equal(new ChatLine(ChatLine.Player, sim.Chat[0].Member, "Ada", 0, "Welcome", sim.Chat[0].At), sim.Chat[0]);
            int version = sim.ChatVersion;
            sim.SendChat("Hi from the client");
            JsonNode line = (await ChatLines(ada))[0]!;
            Assert.Equal("Cli", (string?)line["name"]);
            Assert.Equal(1, (int?)line["seat"]);
            await Until(sim, () => sim.Chat.Count == 2);
            Assert.True(sim.ChatVersion > version);
            Assert.Equal("Hi from the client", sim.Chat[1].Text);
            // A refusal comes as the client's error
            sim.SendChat("   ");
            await Until(sim, () => sim.Errors.Contains("Write something first."));

            // An announcement reaches the client as the server's line
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            Assert.Equal(HttpStatusCode.OK, (await Admin(http, HttpMethod.Post, "/api/admin/announce", new JsonObject { ["text"] = "Restart soon" })).status);
            await Until(sim, () => sim.Chat.Any(l => l.Kind == ChatLine.Announcement && l.Text == "Restart soon"));
            Assert.Equal(sim.Chat[^1], sim.LastAnnouncement);
            // A client coming in later has it among the recent lines, but not as news over its screen
            using RoomSimulation later = await RoomSimulation.ConnectAsync(uri, new RoomHello("Late", Secret("Late"), code));
            await Until(later, () => later.Chat.Any(l => l.Kind == ChatLine.Announcement));
            Assert.Null(later.LastAnnouncement);

            // A client from before the chat (its hello says nothing of it) gets none of it, so nothing it can't read
            using ClientWebSocket old = await ConnectClient(server, ClientHello("Old", room: code));
            await ExpectClient(old, "joined");
            await Send(ada, Chat("Can the old one read this?"));
            await ChatLines(ada);
            await ExpectClient(old, "room");
            try
            {
                for (int i = 0; i < 20; i++) Assert.NotEqual("chat", (string?)(await Receive(old, TimeSpan.FromMilliseconds(400), ack: false))?["type"]);
            }
            catch (OperationCanceledException)
            {
                // Nothing more came
            }
        }

        [Fact]
        public async Task TheClientsRoomSimulationOpensARoomFollowsItsLobbyAndPlaysItsGame()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            Uri uri = new($"ws://127.0.0.1:{server.Port}/room");

            // A code that leads nowhere is refused with the server's reason (and no game of its own to go back to)
            RoomRefusedException refused = await Assert.ThrowsAsync<RoomRefusedException>(() => RoomSimulation.ConnectAsync(uri, new RoomHello("Cli", Secret("Cli"), "ZZZZZ")));
            Assert.Equal("There is no game with this code.", refused.Message);
            Assert.Null(refused.Hosting);

            using RoomSimulation sim = await RoomSimulation.ConnectAsync(uri, new RoomHello("Cli", Secret("Cli"), null));
            Assert.Equal(sim.Code, RoomCodes.Normalize(sim.Code));
            Assert.Equal($"https://play.lanzenbrecher.test/{sim.Code}", sim.Link);
            Assert.True(sim.IsConnected);
            Assert.Equal($"Game #{sim.Code}", sim.Description);
            await Until(sim, () => sim.Room != null);
            Assert.True(sim.Room!.IsHost);
            Assert.Equal(0, sim.Room.MySeat);
            Assert.Null(sim.Session);

            // A page joins by the code, the client sees it in its lobby, a refused command comes back as an error
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: sim.Code));
            await Expect(bo, "joined");
            await Until(sim, () => sim.Room!.Seats[1]?.Name == "Bo");
            int version = sim.RoomVersion;
            sim.SendRoom("bots", level: "medium");
            await Until(sim, () => sim.Room!.Bots == "medium");
            Assert.True(sim.RoomVersion > version);
            sim.SendRoom("bots", level: "easy");
            await Until(sim, () => sim.Room!.Bots == "easy");
            sim.SendRoom("seat", seat: 1);
            await Until(sim, () => sim.Errors.Count > 0);
            Assert.Equal("That seat is taken.", sim.Errors[^1]);

            // The client starts the game, gets its seat's session and position, and plays its move
            sim.SendRoom("start");
            // The welcome first, the game's position right after it
            await Until(sim, () => sim.Session != null && sim.Room!.Playing && sim.Game.Version > 0);
            Assert.Equal(Role.Player, sim.Session!.Role);
            Assert.Equal(0, sim.Session.Seat);
            Assert.Equal([SeatKind.Human, SeatKind.Human, SeatKind.PIMCEasy, SeatKind.PIMCEasy], sim.Game.Seats);
            Common.Actions.Action settlement = Common.Actions.LegalActionProvider.GetActionsForState(sim.Game.Record.State, 0).OfType<Common.Actions.FirstInitialSettlementAction>().First();
            sim.Send(new PlayMove(settlement));
            await Until(sim, () => sim.Game.Record.History.Count == 1);
            Assert.Single(server.Rooms!.MatchOf(sim.Code)!.Record.History);

            // The lobby comes back only after the game
            sim.SendRoom("lobby");
            await Until(sim, () => sim.Errors[^1] == "The game hasn't ended yet.");

            // Leaving ends the connection; the page sees the client gone
            sim.Dispose();
            Assert.False(sim.IsConnected);
            await Expect(bo, "room", r => r["seats"]![0]?["connected"]?.GetValue<bool>() == false);
        }

        [Fact]
        public async Task APageCantSendTheMatchsCommandsAndGetsNoEvents()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            // A page that says it is a client is still a page: it has an Origin
            using ClientWebSocket ada = await Connect(server, ClientHello("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            JsonNode view = await Expect(ada, "view");
            JsonNode settlement = view["legal"]!["placements"]!.AsArray().First(p => (string?)p!["kind"] == "settlement")!;
            Match live = server.Rooms!.MatchOf(code)!;
            await SendCommand(ada, new PlayMove(new Common.Actions.FirstInitialSettlementAction(0, (int)settlement["index"]!)));
            Assert.Equal("Invalid message.", (string?)(await Expect(ada, "error"))["message"]);
            Assert.Empty(live.Record.History);
        }
        #endregion

        #region Chat and announcements
        private static JsonObject Chat(string text) => new() { ["type"] = "chat", ["text"] = text };

        // The next chat message's lines
        private static async Task<JsonArray> ChatLines(ClientWebSocket socket) => (await Expect(socket, "chat"))["messages"]!.AsArray();

        [Fact]
        public async Task MembersChatInTheLobbyAndTheGameAndNewcomersSeeTheRecentLines()
        {
            using TempFolder folder = new();
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), matchLog: folder.Path, checkpoint: TimeSpan.FromMilliseconds(50));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Expect(ada, "room", r => r["seats"]![1] != null);

            // In the lobby: everyone gets the line, with the name and seat of who said it
            await Send(ada, Chat("  Hello there\n"));
            foreach (ClientWebSocket socket in new[] { ada, bo })
            {
                JsonNode line = Assert.Single(await ChatLines(socket))!;
                Assert.Equal("player", (string?)line["kind"]);
                Assert.Equal("Ada", (string?)line["name"]);
                Assert.Equal(0, (int?)line["seat"]);
                Assert.Equal("Hello there", (string?)line["text"]);
                Assert.NotNull(line["member"]);
            }
            await Send(bo, Chat("Hi Ada"));
            Assert.Equal("Hi Ada", (string?)(await ChatLines(ada))[0]!["text"]);

            // Someone who comes later gets the recent lines right after joining, oldest first, marked as such
            using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
            await Expect(cy, "joined");
            JsonNode backlog = await Expect(cy, "chat");
            Assert.True((bool)backlog["backlog"]!);
            Assert.Equal(["Hello there", "Hi Ada"], backlog["messages"]!.AsArray().Select(l => (string?)l!["text"]));

            // During the game too (Cy took the third seat)
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(cy, "view");
            await Send(cy, Chat("gl hf"));
            JsonNode during = (await ChatLines(ada))[0]!;
            Assert.Equal("Cy", (string?)during["name"]);
            Assert.Equal(2, (int?)during["seat"]);

            // Refusals go to the sender only, as errors, and the connection stays
            await Send(bo, Chat(" "));
            Assert.Equal("Write something first.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(bo, Chat(new string('x', RoomChat.MaxLength + 1)));
            Assert.Equal($"A message has at most {RoomChat.MaxLength} characters.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(bo, Chat("still here"));
            Assert.Equal("still here", (string?)(await ChatLines(ada))[0]!["text"]);

            // Nothing of the chat goes to the match log: not into the game's summary, its players or its save file
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            string id = (string)(await Matches(http))["matches"]![0]!["id"]!;
            await WaitFor(() => Directory.GetFiles(folder.Path, $"{id}.yaml.gz", SearchOption.AllDirectories).Length == 1);
            foreach (string file in Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories))
            {
                byte[] bytes = await File.ReadAllBytesAsync(file);
                string text = file.EndsWith(".gz") ? await new StreamReader(new System.IO.Compression.GZipStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress)).ReadToEndAsync() : Encoding.UTF8.GetString(bytes);
                foreach (string said in new[] { "Hello there", "Hi Ada", "gl hf", "still here" }) Assert.DoesNotContain(said, text);
            }
        }

        [Fact]
        public async Task AdminsAnnounceToEveryRoom()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string first = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: first));
            await Expect(bo, "joined");
            using ClientWebSocket cy = await Connect(server, Guest("Cy", create: true));
            await Expect(cy, "joined");
            await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(cy, "view");

            (HttpStatusCode status, JsonNode answer) = await Admin(http, HttpMethod.Post, "/api/admin/announce", new JsonObject { ["text"] = " The server restarts\nat 2:00. " });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(2, (int?)answer["rooms"]);
            foreach (ClientWebSocket socket in new[] { ada, bo, cy })
            {
                JsonNode line = Assert.Single(await ChatLines(socket))!;
                Assert.Equal("announcement", (string?)line["kind"]);
                Assert.Equal("Server", (string?)line["name"]);
                Assert.Null(line["member"]);
                Assert.Equal("The server restarts at 2:00.", (string?)line["text"]);
            }
            // It stays among the recent lines for someone who joins later
            using ClientWebSocket dee = await Connect(server, Guest("Dee", room: first));
            await Expect(dee, "joined");
            Assert.Equal("announcement", (string?)(await ChatLines(dee))[0]!["kind"]);

            // Nothing to say, too much, no admin
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, "/api/admin/announce", new JsonObject { ["text"] = "  " })).status);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, "/api/admin/announce", new JsonObject { ["text"] = new string('x', RoomChat.MaxAnnouncementLength + 1) })).status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(AdminRequest(HttpMethod.Post, "/api/admin/announce", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Post, "/api/admin/announce", "seat-secret"))).StatusCode);
        }
        #endregion

        #region Memory
        [Fact]
        public async Task OnceAGameWentAndNoneRunsTheServerGivesMemoryBack()
        {
            using Match match = NewMatch();
            int trims = 0;
            await using SimulationServer server = await SimulationServer.StartAsync(match, Config(), null, new RoomHostOptions
            {
                TickInterval = TimeSpan.FromMilliseconds(50),
                Trim = () => Interlocked.Increment(ref trims),
                TrimInterval = TimeSpan.Zero,
            });
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string first = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", create: true));
            string second = (string)(await Expect(bo, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(bo, "view");
            // Lobbies and running games: nothing to give back
            await Task.Delay(300);
            Assert.Equal(0, Volatile.Read(ref trims));
            // One game goes, the other still runs: still nothing
            await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{first}/close");
            await Task.Delay(300);
            Assert.Equal(0, Volatile.Read(ref trims));
            // The last one goes: the memory goes back, once
            await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{second}/close");
            await WaitFor(() => Volatile.Read(ref trims) == 1);
            await Task.Delay(300);
            Assert.Equal(1, Volatile.Read(ref trims));
        }
        #endregion

        #region Admin games and public games
        [Fact]
        public async Task AnAdminOpensAGameWithoutPlayersWhichOutlivesTheLobbysGraceAndTheFirstWhoComesHostsIt()
        {
            using Match match = NewMatch();
            // A lobby nobody is in goes after 200 ms here
            await using SimulationServer server = await Start(match, Config(), rules: RoomRules.Default with { LobbyGrace = TimeSpan.FromMilliseconds(200) });
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };

            // Without an admin's token nothing opens
            HttpResponseMessage anonymous = await http.PostAsync("/api/admin/rooms/create", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.NotEqual(HttpStatusCode.OK, anonymous.StatusCode);
            // Nor with settings that aren't offered
            foreach (JsonObject wrong in new[] { new JsonObject { ["bots"] = "impossible" }, new JsonObject { ["map"] = new JsonObject { ["seed"] = -1 } },
                new JsonObject { ["decisionTime"] = 7 }, new JsonObject { ["public"] = "yes" }, new JsonObject { ["start"] = 1 } })
                Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/create", wrong)).status);
            Assert.Equal(0, server.Rooms!.Count);

            // A public lobby with the admin's map, bots and decision time, and nobody in it
            (HttpStatusCode status, JsonNode made) = await Admin(http, HttpMethod.Post, "/api/admin/rooms/create",
                new JsonObject { ["public"] = true, ["bots"] = "medium", ["map"] = new JsonObject { ["seed"] = 2026, ["centerDesert"] = true }, ["decisionTime"] = 30 });
            Assert.Equal(HttpStatusCode.OK, status);
            string code = (string)made["code"]!;
            Assert.Equal($"https://play.lanzenbrecher.test/{code}", (string?)made["link"]);
            // It outlives the lobby's grace, which closes a player's lobby once nobody is in it
            using (ClientWebSocket ada = await Connect(server, Guest("Ada", create: true)))
                await Expect(ada, "joined");
            await Task.Delay(1000);
            JsonNode listed = Assert.Single((await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["rooms"]!.AsArray())!;
            Assert.Equal(code, (string?)listed["code"]);
            Assert.True((bool)listed["admin"]!);
            Assert.True((bool)listed["public"]!);
            Assert.Empty(listed["members"]!.AsArray());
            Assert.Null(listed["host"]);

            // The first who comes hosts it, with the admin's settings
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            JsonNode room = await Expect(bo, "room");
            Assert.Equal((string?)room["you"], (string?)room["host"]);
            Assert.True((bool)room["public"]!);
            Assert.Equal("medium", (string?)room["bots"]);
            Assert.Equal(30, (int?)room["decisionTime"]);
            Assert.Equal(2026u, (uint?)room["map"]!["seed"]);
            Assert.True((bool)room["map"]!["centerDesert"]!);
        }

        [Fact]
        public async Task AnAdminStartsAGameWithBotsOnlyWhichAHostCannot()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };

            // Opened and started at once: every seat the room's bot, and the game runs
            (HttpStatusCode status, JsonNode made) = await Admin(http, HttpMethod.Post, "/api/admin/rooms/create", new JsonObject { ["bots"] = "easy", ["start"] = true });
            Assert.Equal(HttpStatusCode.OK, status);
            string code = (string)made["code"]!;
            Match game = server.Rooms!.MatchOf(code)!;
            Assert.Equal([SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy], game.Seats);
            await WaitFor(() => game.Record.History.Count > 0);
            // Once only, and only a room there is
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{code}/start")).status);
            Assert.Equal(HttpStatusCode.NotFound, (await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{(code == "22222" ? "33333" : "22222")}/start")).status);

            // A player's lobby where the host only watches: the host can't start it, an admin can
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string lobby = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["seats"]!.AsArray().All(s => s == null));
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            Assert.Equal("Somebody needs to take a seat first.", (string?)(await Expect(ada, "error"))["message"]);
            Assert.Equal(HttpStatusCode.OK, (await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{lobby}/start")).status);
            await Expect(ada, "room", r => (string?)r["phase"] == "playing");
            Assert.Equal([SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy], server.Rooms.MatchOf(lobby)!.Seats);
        }

        [Fact]
        public async Task PublicLobbiesAreListedWithoutNamesWhileANewcomerCanTakeASeat()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), publicList: TimeSpan.Zero);
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            async Task<JsonArray> Listed() => JsonNode.Parse(await http.GetStringAsync("/api/rooms/public"))!["games"]!.AsArray();

            using ClientWebSocket ada = await Connect(server, Guest("Adelheid", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            Assert.False((bool)(await Expect(ada, "room"))["public"]!);
            Assert.Empty(await Listed());

            // Only the host makes it public
            using ClientWebSocket bo = await Connect(server, Guest("Bonifaz", room: code));
            await Expect(bo, "joined");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = true });
            Assert.Equal("Only the host can do that.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = "yes" });
            Assert.Equal("Public is on or off.", (string?)(await Expect(ada, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = true });
            await Expect(bo, "room", r => (bool)r["public"]!);

            // Listed: its code, how many sit, the bots, the decision time and the map, never a name
            string text = await http.GetStringAsync("/api/rooms/public");
            Assert.DoesNotContain("Adelheid", text);
            Assert.DoesNotContain("Bonifaz", text);
            JsonNode game = Assert.Single(JsonNode.Parse(text)!["games"]!.AsArray())!;
            Assert.Equal(code, (string?)game["code"]);
            Assert.Equal(2, (int?)game["seated"]);
            Assert.Equal("easy", (string?)game["bots"]);
            Assert.Equal(0, (int?)game["decisionTime"]);
            Assert.NotNull(game["map"]!["seed"]);

            // Locked it isn't listed, unlocked it is again
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "lock" });
            await Expect(ada, "room", r => (bool)r["locked"]!);
            Assert.Empty(await Listed());
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "unlock" });
            await Expect(ada, "room", r => !(bool)r["locked"]!);
            Assert.Single(await Listed());

            // With every seat taken it isn't listed, with one free again it is
            using ClientWebSocket cy = await Connect(server, Guest("Cyprian", room: code));
            using ClientWebSocket dee = await Connect(server, Guest("Dietlinde", room: code));
            await Expect(dee, "room", r => r["seats"]!.AsArray().All(s => s != null));
            Assert.Empty(await Listed());
            await Send(dee, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["seats"]!.AsArray().Count(s => s != null) == 3);
            Assert.Equal(3, (int?)Assert.Single(await Listed())!["seated"]);

            // Neither once its game runs, nor once the host made it private again
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "room", r => (string?)r["phase"] == "playing");
            Assert.Empty(await Listed());
            using ClientWebSocket eve = await Connect(server, Guest("Eve", create: true));
            await Expect(eve, "joined");
            await Send(eve, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = true });
            await Expect(eve, "room", r => (bool)r["public"]!);
            Assert.Single(await Listed());
            await Send(eve, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = false });
            await Expect(eve, "room", r => !(bool)r["public"]!);
            Assert.Empty(await Listed());
        }

        [Fact]
        public async Task ThePublicListIsKeptForAWhileSoAskingOftenCostsLittle()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), publicList: TimeSpan.FromMinutes(10));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            HttpResponseMessage first = await http.GetAsync("/api/rooms/public");
            Assert.Equal("application/json", first.Content.Headers.ContentType?.MediaType);
            Assert.Empty(JsonNode.Parse(await first.Content.ReadAsStringAsync())!["games"]!.AsArray());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            await Expect(ada, "joined");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "public", ["on"] = true });
            await Expect(ada, "room", r => (bool)r["public"]!);
            // The list of a moment ago, not asked anew
            Assert.Empty(JsonNode.Parse(await http.GetStringAsync("/api/rooms/public"))!["games"]!.AsArray());
            // Only GET
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync("/api/rooms/public", new StringContent("{}"))).StatusCode);
        }
        #endregion

        #region Stale lobbies
        [Fact]
        public async Task ALobbyWithoutAGameWarnsThenClosesAndKeepingItOpenStartsTheClockOver()
        {
            using Match match = NewMatch();
            RoomRules rules = RoomRules.Default with { StaleAfter = TimeSpan.FromMilliseconds(900), StaleWarning = TimeSpan.FromMilliseconds(500) };
            await using SimulationServer server = await Start(match, Config(), rules: rules);
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            Assert.Null((await Expect(ada, "room"))["closesIn"]);

            // The notice comes with a view of the room, and keeping it open takes it away
            JsonNode warned = await Expect(ada, "room", r => r["closesIn"] != null);
            Assert.InRange((double)warned["closesIn"]!, 0, 0.5);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "keep" });
            await Expect(ada, "room", r => r["closesIn"] == null);

            // Left alone again it closes, with the reason
            JsonNode closed = await Expect(ada, "ClosedEvent");
            Assert.Equal("This game closed after a while without anything happening.", (string?)closed["reason"]);
            Assert.Null(server.Rooms!.MatchOf(code));
            Assert.Equal(0, server.Rooms.Count);
        }
        #endregion

        #region Decision time
        [Fact]
        public async Task APlayerOutOfTimeGetsTheRoomsBotUntilTheGameNoLongerWaitsOnThem()
        {
            using Match match = NewMatch();
            // A second of the decision time lasts 10 ms here
            await using SimulationServer server = await Start(match, Config(), rules: RoomRules.Default with { DecisionUnit = TimeSpan.FromMilliseconds(10) });
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            Assert.Equal(0, (int?)(await Expect(ada, "room"))["decisionTime"]);
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "time", ["seconds"] = 15 });
            Assert.Equal("Only the host can do that.", (string?)(await Expect(bo, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "time", ["seconds"] = 7 });
            Assert.Equal("There is no such decision time.", (string?)(await Expect(ada, "error"))["message"]);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "time", ["seconds"] = 15 });
            Assert.Equal(15, (int?)(await Expect(bo, "room", r => (int?)r["decisionTime"] == 15))["decisionTime"]);

            // Ada begins and doesn't move: after 15 "seconds" the bot places for her, then Bo's turn comes and her seat is hers
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            await WaitFor(() => game.Record.History.Any(e => e.Action is Common.Actions.FirstInitialSettlementAction { PlayerIndex: 0 }));
            await WaitFor(() => game.ActingPlayer != 0);
            await WaitFor(() => game.Seats[0] == SeatKind.Human);
            Assert.Contains(game.Record.History, e => e.Action is Common.Actions.FirstInitialRoadAction { PlayerIndex: 0 });
            // Bo, connected and on turn now, gets the same: the bot moves for him once his time is out
            await WaitFor(() => game.Record.History.Any(e => e.Action is Common.Actions.FirstInitialSettlementAction { PlayerIndex: 1 }));
        }

        [Fact]
        public async Task APlayerOutOfTimeInARoomOnlyEndsTheirTurn()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), rules: RoomRules.Default with { DecisionUnit = TimeSpan.FromMilliseconds(10) });
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "time", ["seconds"] = 15 });
            await Expect(ada, "room", r => (int?)r["decisionTime"] == 15);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Match game = server.Rooms!.MatchOf(code)!;

            // Ada's turn after the roll, with cards to build: once her time is out the room's bot only ends her turn, and
            // the seat is hers again
            TestUtil.Seed(31);
            GameState position = TestUtil.NewGame();
            Assert.True(TestUtil.PlayUntil(position, s => s.Turn.TypeOfRound == TurnState.RoundType.Normal && s.Turn.PlayerIndex == 0 && !s.Turn.MustRoll
                && !s.Turn.MustDiscard && !s.Turn.MustMoveRobber && s.Turn.PendingTrade == null && s.Players[0].ResourceCards.Count() >= 6));
            int loaded = 0;
            game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(position), [], []));
            await WaitFor(() => game.Record.History.Skip(loaded).Any(e => e.Action is Common.Actions.EndTurnAction { PlayerIndex: 0 }));
            List<Common.Actions.Action> hers = [.. game.Record.History.Skip(loaded).Select(e => e.Action).OfType<Common.Actions.Action>()
                .Where(a => a.PlayerIndex == 0).TakeWhile(a => a is not Common.Actions.EndTurnAction)];
            Assert.Empty(hers);
            await WaitFor(() => game.Seats[0] == SeatKind.Human);
        }

        [Fact]
        public async Task TheBotsWaitWhileNoPlayerIsThereAndAWatcherAloneDoesntKeepThemGoing()
        {
            using Match match = NewMatch();
            RoomRules rules = RoomRules.Default with { StaleAfter = TimeSpan.FromSeconds(3), StaleWarning = TimeSpan.FromSeconds(1.5) };
            await using SimulationServer server = await Start(match, Config(), rules: rules);
            ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 1);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            // A room's bots search through the server's gate, each search with a tree of its own
            Assert.NotNull(game.Gate);
            for (int seat = 1; seat < 4; seat++)
                if (game.AgentOf(seat) is Agents.MCTS.InformationSetMCTSAgent fair) Assert.False(fair.ReuseTree);
            // The bots' turn: a position where the seat after Ada's is on turn
            TestUtil.Seed(61);
            GameState position = TestUtil.NewGame();
            Assert.True(TestUtil.PlayUntil(position, s => s.Turn.TypeOfRound == TurnState.RoundType.Normal && s.Turn.PlayerIndex == 1 && s.Turn.MustRoll));
            game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(position), [], []));
            await WaitFor(() => game.Record.History.Count > 0);

            // Ada leaves: the game pauses although Bo watches, and nothing moves
            ada.Dispose();
            await WaitFor(() => game.Playback.Paused);
            int moves = game.Record.History.Count;
            await Task.Delay(800);
            Assert.Equal(moves, game.Record.History.Count);
            // She comes back: the bots play on
            using ClientWebSocket back = await Connect(server, Guest("Ada", room: code));
            await Expect(back, "joined");
            await WaitFor(() => !game.Playback.Paused && game.Record.History.Count > moves);

            // She leaves for good: Bo is told the game closes soon, and then it does, as a lobby nobody plays in would
            back.Dispose();
            await WaitFor(() => game.Playback.Paused);
            Assert.InRange((double)(await Expect(bo, "room", r => r["closesIn"] != null))["closesIn"]!, 0, 1.5);
            Assert.Equal("This game closed after a while without anything happening.", (string?)(await Expect(bo, "ClosedEvent"))["reason"]);
        }

        [Fact]
        public async Task WithoutADecisionTimeAConnectedPlayerIsWaitedFor()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), rules: RoomRules.Default with { DecisionUnit = TimeSpan.FromMilliseconds(10) });
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Match game = server.Rooms!.MatchOf(code)!;
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            Assert.Equal(SeatKind.Human, game.Seats[0]);
            Assert.Empty(game.Record.History);
        }
        #endregion

        #region Maps
        [Fact]
        public async Task AGamesMapIsTheSeedChosenBeforeOrInTheLobbyAndEveryoneSeesIt()
        {
            using TempFolder folder = new();
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), matchLog: folder.Path);
            // A seed and the desert in the center, chosen before the room opens
            JsonObject hello = Guest("Ada", create: true);
            hello["map"] = new JsonObject { ["seed"] = 4294967295u, ["centerDesert"] = true };
            using ClientWebSocket ada = await Connect(server, hello);
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            JsonNode room = await Expect(ada, "room");
            Assert.Equal(4294967295u, (uint)room["map"]!["seed"]!);
            Assert.True((bool)room["map"]!["centerDesert"]!);

            // The host changes it in the lobby, the others see it and can't change it
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "map", ["seed"] = 2026, ["centerDesert"] = false });
            JsonNode seen = await Expect(bo, "room", r => (uint?)r["map"]!["seed"] == 2026);
            Assert.False((bool)seen["map"]!["centerDesert"]!);
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "map", ["seed"] = 7, ["centerDesert"] = true });
            Assert.Equal("Only the host can do that.", (string?)(await Expect(bo, "error"))["message"]);
            foreach (JsonNode wrong in new JsonNode[] { -1, 4294967296L, 1.5, "12" })
            {
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "map", ["seed"] = wrong.DeepClone(), ["centerDesert"] = false });
                Assert.Equal("A map's seed is a whole number from 0 to 4294967295.", (string?)(await Expect(ada, "error"))["message"]);
            }

            // The game is played on that map, and the match log keeps its seed
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            Board expected = MapGenerator.GenerateSeededClassic(2026, false);
            Board played = server.Rooms!.MatchOf(code)!.Record.State.Board;
            Assert.Equal(expected.Map.Values.Select(t => (t.Type, t.Number)), played.Map.Values.Select(t => (t.Type, t.Number)));
            Assert.Equal(expected.Ports.Select(p => p.Type), played.Ports.Select(p => p.Type));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            JsonNode logged = (await Matches(http))["matches"]![0]!;
            Assert.Equal(2026u, (uint)logged["seed"]!);
            Assert.False((bool)logged["centerDesert"]!);

            // A seed that isn't one keeps the room from opening; a room opened without a choice gets a seed of its own
            JsonObject bad = Guest("Cy", create: true);
            bad["map"] = new JsonObject { ["seed"] = "abc" };
            Assert.Equal("A map's seed is a whole number from 0 to 4294967295.", await Refusal(await Connect(server, bad)));
            using ClientWebSocket dee = await Connect(server, Guest("Dee", create: true));
            await Expect(dee, "joined");
            Assert.NotNull((uint?)(await Expect(dee, "room"))["map"]!["seed"]);
        }
        #endregion

        #region Security headers
        // A response header's value (also one on the content), or null
        private static string? Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out IEnumerable<string>? values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(", ", values) : null;

        // The path of the page's build (/v/BUILD) from its HTML
        private static string BuildPath(string html) => System.Text.RegularExpressions.Regex.Match(html, @"src=""(/v/[0-9a-f]+)/src/main\.js""").Groups[1].Value;

        [Fact]
        public async Task EveryAnswerSaysWhatABrowserMayDoWithIt()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(proxy: true));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            // Over HTTPS as cloudflared passes it on (its header, from this machine)
            async Task<HttpResponseMessage> Get(string path, bool https = false)
            {
                HttpRequestMessage request = new(HttpMethod.Get, path);
                if (https) request.Headers.Add("X-Forwarded-Proto", "https");
                return await http.SendAsync(request);
            }

            // The game's page and a room's link: its own policy, framed by itself and Discord only, its origin alone to others
            string? build = null;
            foreach (string path in new[] { "/", "/index.html", "/K7QX4" })
            {
                HttpResponseMessage page = await Get(path);
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Equal(SecurityHeaders.Page, Header(page, "Content-Security-Policy"));
                Assert.Equal("nosniff", Header(page, "X-Content-Type-Options"));
                Assert.Equal("strict-origin-when-cross-origin", Header(page, "Referrer-Policy"));
                Assert.Null(Header(page, "X-Frame-Options"));
                Assert.Null(Header(page, "Strict-Transport-Security"));
                build ??= BuildPath(await page.Content.ReadAsStringAsync());
            }
            // The policy: scripts from the server only (no inline script, no eval), no plugins, no base elsewhere, Discord's
            // frames and no other site's
            string[] page_ = SecurityHeaders.Page.Split("; ");
            Assert.Contains("script-src 'self'", page_);
            Assert.Contains("connect-src 'self'", page_);
            Assert.Contains("object-src 'none'", page_);
            Assert.Contains("base-uri 'none'", page_);
            Assert.Contains("frame-ancestors 'self' https://discord.com https://*.discord.com https://*.discordsays.com", page_);
            Assert.DoesNotContain("unsafe-eval", SecurityHeaders.Page);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(SecurityHeaders.Page, "unsafe-inline"));
            Assert.Contains("style-src 'self' 'unsafe-inline'", page_);

            // The admins' page: framed by nobody, also for old browsers, and no address sent along
            HttpResponseMessage admin = await Get("/admin");
            Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
            Assert.Equal(SecurityHeaders.Admin, Header(admin, "Content-Security-Policy"));
            Assert.EndsWith("frame-ancestors 'none'", SecurityHeaders.Admin);
            Assert.Equal("DENY", Header(admin, "X-Frame-Options"));
            Assert.Equal("no-referrer", Header(admin, "Referrer-Policy"));
            Assert.Equal("nosniff", Header(admin, "X-Content-Type-Options"));

            // Everything else, opened on its own, runs nothing and isn't framed: the API, the scripts, the art, a missing path
            Assert.False(string.IsNullOrEmpty(build));
            foreach (string path in new[] { "/api/rooms/public", $"{build}/src/main.js", "/src/main.js", "/img/emblem.png", "/sounds/dice.wav", "/nothing-here/x" })
            {
                HttpResponseMessage other = await Get(path);
                Assert.Equal(SecurityHeaders.Other, Header(other, "Content-Security-Policy"));
                Assert.Equal("nosniff", Header(other, "X-Content-Type-Options"));
                Assert.Equal("no-referrer", Header(other, "Referrer-Policy"));
            }
            Assert.Equal(HttpStatusCode.OK, (await Get($"{build}/src/main.js")).StatusCode);

            // Over HTTPS the browser is told to come back over HTTPS only: this host, a year
            foreach (string path in new[] { "/", "/admin", "/api/rooms/public" })
                Assert.Equal("max-age=31536000", Header(await Get(path, https: true), "Strict-Transport-Security"));
        }

        [Fact]
        public async Task ThePagesTestSwitchesAreOnOnlyWhereTheConfigurationSays()
        {
            // The page's config: without WebDebug it says nothing of them (the page honors them on localhost only), with it
            // it turns them on under every name of the server (a test server on the LAN)
            static JsonNode PageConfig(string html) => JsonNode.Parse(System.Text.RegularExpressions.Regex.Match(html,
                @"<script type=""application/json"" id=""lanzenbrecher-config"">(.*?)</script>").Groups[1].Value)!;
            foreach (bool debug in new[] { false, true })
            {
                using Match match = NewMatch();
                await using SimulationServer server = await Start(match, Config() with { WebDebug = debug });
                using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
                foreach (string path in new[] { "/", "/K7QX4?selftest" })
                {
                    JsonNode config = PageConfig(await http.GetStringAsync(path));
                    if (debug) Assert.True((bool)config["debug"]!);
                    else Assert.Null(config["debug"]);
                }
            }
            // A configuration file without the switch has it off
            Assert.False(System.Text.Json.JsonSerializer.Deserialize<ServerConfig>("{}")!.WebDebug);
        }

        [Fact]
        public async Task UnderDiscordsProxyOnlyTheActivitysOwnPathsAreThere()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(discord: true), new DiscordAuthTests.FakeDiscord());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            async Task<HttpStatusCode> Status(string path, bool admin = false)
            {
                HttpRequestMessage request = new(HttpMethod.Get, path);
                if (admin) request.Headers.Add("Authorization", "Bearer admin-secret");
                return (await http.SendAsync(request)).StatusCode;
            }
            string build = BuildPath(await http.GetStringAsync("/"));

            // The activity's own: its page, the page's files, the open games
            foreach (string path in new[] { "/.proxy", "/.proxy/", "/.proxy/index.html", $"/.proxy{build}/src/main.js", "/.proxy/res/atlas.png", "/.proxy/img/emblem.png",
                "/.proxy/sounds/dice.wav", "/.proxy/icons/icon-32.png", "/.proxy/api/rooms/public" })
                Assert.True(await Status(path) == HttpStatusCode.OK, path);

            // Not the admins' page or their API in any spelling, nor anything else the server has: Cloudflare Access guards
            // /admin and /api/admin, and under the prefix they would pass it by
            foreach (string path in new[] { "/.proxy/admin", "/.proxy/ADMIN", "/.proxy/Admin/", "/.proxy/admin.html", "/.proxy/api/admin/rooms", "/.proxy/API/ADMIN/rooms",
                "/.proxy/api/admin/matches", "/.proxy/api/admin/rooms/settings", "/.proxy/v/../admin", "/.proxy/v/%2e%2e/admin", "/.proxy/res/../api/admin/rooms",
                "/.proxy/src/main.js", "/.proxy/K7QX4", "/.proxy/match", "/.proxy/web", "/.proxy/.proxy/admin" })
            {
                HttpStatusCode status = await Status(path, admin: true);
                Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{path}: {status}");
            }
            // Without the prefix the admins' page and API are where they were (behind Access on the public host)
            Assert.Equal(HttpStatusCode.OK, await Status("/admin"));
            Assert.Equal(HttpStatusCode.OK, await Status("/api/admin/rooms", admin: true));
        }
        #endregion

        #region Watching
        [Fact]
        public async Task AWatchLinkLetsANewcomerWatchInsteadOfTakingASeat()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            JsonObject hello = Guest("Bo", room: code);
            hello["watch"] = true;
            using ClientWebSocket bo = await Connect(server, hello);
            await Expect(bo, "joined");
            JsonNode room = await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 1);
            Assert.Null(room["seats"]![1]);
            Assert.Equal("Bo", (string?)room["watchers"]![0]!["name"]);
            // Coming back without the link keeps watching (a member keeps where they were)
            bo.Abort();
            using ClientWebSocket back = await Connect(server, Guest("Bo", room: code));
            await Expect(back, "joined");
            Assert.Null((await Expect(back, "room"))["seats"]![1]);
        }

        [Fact]
        public async Task AnAdminWatchesUnseenWithALinkThatWorksOnce()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            await Send(ada, Chat("hello"));
            await ChatLines(ada);

            // The admin page asks for a ticket, which the page under the room's link brings in its hello
            (HttpStatusCode status, JsonNode answer) = await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{code}/watch");
            Assert.Equal(HttpStatusCode.OK, status);
            string ticket = (string)answer["ticket"]!;
            Assert.Matches("^[A-Za-z0-9_-]{32,}$", ticket);
            Assert.Equal($"/{code}?ticket={ticket}", (string?)answer["link"]);
            using ClientWebSocket admin = await Connect(server, new JsonObject { ["type"] = "hello", ["room"] = code, ["ticket"] = ticket });
            await Expect(admin, "joined");
            // It reads the chat (the recent lines come right after joining) but says nothing, and nobody sees it: not the
            // members, not the admins' list of the room
            Assert.Equal("hello", (string?)(await ChatLines(admin))[0]!["text"]);
            JsonNode seen = await Expect(admin, "room");
            Assert.True((bool)seen["unseen"]!);
            await Send(admin, Chat("psst"));
            Assert.Equal("You watch unseen, so you can't chat.", (string?)(await Expect(admin, "error"))["message"]);
            await Send(admin, new JsonObject { ["type"] = "room", ["do"] = "seat", ["seat"] = 2 });
            Assert.Equal("You aren't in this game.", (string?)(await Expect(admin, "error"))["message"]);
            JsonNode listed = (await Admin(http, HttpMethod.Get, "/api/admin/rooms")).answer["rooms"]![0]!;
            Assert.Single(listed["members"]!.AsArray());

            // During the game it follows as a watcher (no hand, no moves), and the members' view still lists only them
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            JsonNode adaRoom = await Expect(ada, "room", r => (string?)r["phase"] == "playing");
            Assert.Single(adaRoom["seats"]!.AsArray().Where(s => s != null));
            Assert.Empty(adaRoom["watchers"]!.AsArray());
            Assert.False((bool)adaRoom["unseen"]!);
            JsonNode view = await Expect(admin, "view");
            Assert.Null(view["hand"]);
            Assert.Null(view["legal"]);

            // Only admins get tickets, and only for a room that is there
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Post, $"/api/admin/rooms/{code}/watch", "seat-secret"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Admin(http, HttpMethod.Post, "/api/admin/rooms/ZZZZZ/watch")).status);
            // The ticket works once, and only for that room; a made-up one is refused as a wrong login (the third, after
            // the player's token, which locks the address out for a while)
            Assert.Equal("This watch link was used or has expired. Open a new one from the admin page.",
                await Refusal(await Connect(server, new JsonObject { ["type"] = "hello", ["room"] = code, ["ticket"] = ticket })));
            Assert.Equal("This watch link was used or has expired. Open a new one from the admin page.",
                await Refusal(await Connect(server, new JsonObject { ["type"] = "hello", ["room"] = code, ["ticket"] = "made-up-ticket-0123456789abcdefghij" })));
        }
        #endregion

        #region Saving a finished game
        [Fact]
        public async Task APageWithMoreWaitingThanItMayHoldIsClosedAndTheRoomGoesOn()
        {
            // What waits for a page counts by size too: a save file bigger than what a page may hold (a small limit here, two
            // million characters on a server) closes the page that asked, as many saves left unread would, and the others
            // go on
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), maxChars: (20_000, 20_000));
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
            await Expect(cy, "joined");
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");
            await Expect(cy, "view");
            TestUtil.Seed(13);
            GameState ended = TestUtil.NewGame();
            List<Common.Actions.Action> played = TestUtil.PlayRandomGame(ended);
            Match game = server.Rooms!.MatchOf(code)!;
            game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(ended), [.. played.Select(a => a.Clone())], []));
            await WaitFor(() => game.HasEnded);
            Assert.True(MatchLog.SaveTextOf(game.Snapshot()).Length > 20_000);

            await Send(cy, new JsonObject { ["type"] = "save" });
            // Cy's page is closed without the file
            bool closed = false;
            try
            {
                for (int i = 0; i < 100 && !closed; i++)
                {
                    JsonNode? message = await Receive(cy, TimeSpan.FromSeconds(10));
                    if (message == null) closed = true;
                    else Assert.NotEqual("save", (string?)message["type"]);
                }
            }
            catch (WebSocketException)
            {
                closed = true;
            }
            Assert.True(closed, "the page stayed open");
            // Ada's goes on: her chat line comes back to her
            await Send(ada, new JsonObject { ["type"] = "chat", ["text"] = "still here" });
            await Expect(ada, "chat", c => c["messages"]!.AsArray().Any(l => (string?)l!["text"] == "still here"));
        }

        [Fact]
        public async Task EveryoneInTheRoomMaySaveTheGameOnceItHasEndedNotBefore()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config());
            Uri uri = new($"ws://127.0.0.1:{server.Port}/room");
            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket cy = await Connect(server, Guest("Cy", room: code));
            await Expect(cy, "joined");
            await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "watch" });
            await Expect(ada, "room", r => r["watchers"]!.AsArray().Count == 1);
            using RoomSimulation sim = await RoomSimulation.ConnectAsync(uri, new RoomHello("Cli", Secret("Cli"), code));
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            await Expect(ada, "view");

            // While the game runs, nobody gets it: it would show the others' hands and the cards to come
            await Send(ada, new JsonObject { ["type"] = "save" });
            Assert.Equal("A game can be saved once it has ended.", (string?)(await Expect(ada, "error"))["message"]);
            int errors = sim.Errors.Count;
            sim.RequestSave();
            await Until(sim, () => sim.Errors.Count > errors);
            Assert.Equal("A game can be saved once it has ended.", sim.Errors[^1]);
            Assert.Null(sim.ReceivedSave);

            // Once it has ended, a player, a watcher and the client get the whole game: every move and every hand
            TestUtil.Seed(13);
            GameState ended = TestUtil.NewGame();
            List<Common.Actions.Action> played = TestUtil.PlayRandomGame(ended);
            Match game = server.Rooms!.MatchOf(code)!;
            game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(ended), [.. played.Select(a => a.Clone())], []));
            await WaitFor(() => game.HasEnded);
            await Task.Delay(TimeSpan.FromSeconds(1));
            foreach (ClientWebSocket socket in new[] { ada, cy })
            {
                await Send(socket, new JsonObject { ["type"] = "save" });
                JsonNode save = await Expect(socket, "save");
                Assert.Matches($@"^lanzenbrecher-{code}-\d{{8}}-\d{{4}}\.yaml$", (string)save["name"]!);
                SaveFile file = Common.Serialization.SaveFileSerializer.Deserialize((string)save["text"]!);
                Assert.Equal(played.Count, file.PlayedActions.Count);
                Assert.True(file.GameState.HasEnded);
                // The hands are all there, not the watcher's view of them
                for (int seat = 0; seat < 4; seat++)
                    Assert.Equal(ended.Players[seat].ResourceCards.Count(), file.GameState.Players[seat].ResourceCards.Count());
            }
            sim.RequestSave();
            await Until(sim, () => sim.ReceivedSave != null);
            Assert.Equal(played.Count, Common.Serialization.SaveFileSerializer.Deserialize(sim.ReceivedSave!.Value.Text).PlayedActions.Count);
            Assert.StartsWith($"lanzenbrecher-{code}-", sim.ReceivedSave.Value.Name);

            // Asking again at once is refused for a moment (making the file takes a while)
            await Send(ada, new JsonObject { ["type"] = "save" });
            Assert.Equal("Wait a moment before saving again.", (string?)(await Expect(ada, "error"))["message"]);

            // Back in the lobby there is no game to save
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "lobby" });
            await Expect(ada, "room", r => (string?)r["phase"] == "lobby");
            await Send(cy, new JsonObject { ["type"] = "save" });
            Assert.Equal("A game can be saved once it has ended.", (string?)(await Expect(cy, "error"))["message"]);
        }
        #endregion

        #region Match log
        // A folder of its own for a test's match log, deleted after it
        private sealed class TempFolder : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lanzenbrecher-rooms-log-{Guid.NewGuid():N}");

            public void Dispose()
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, true);
            }
        }

        private static async Task<JsonNode> Matches(HttpClient http)
        {
            (HttpStatusCode status, JsonNode answer) = await Admin(http, HttpMethod.Get, "/api/admin/matches");
            Assert.Equal(HttpStatusCode.OK, status);
            return answer;
        }

        [Fact]
        public async Task TheRoomsGamesGoToTheAdminsMatchLogWithTheirPlayersAndTheLivePositionsSaveFile()
        {
            using TempFolder folder = new();
            using Match match = NewMatch();
            await using SimulationServer server = await Start(match, Config(), matchLog: folder.Path, checkpoint: TimeSpan.FromMilliseconds(100));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            Assert.Empty((await Matches(http))["matches"]!.AsArray());

            using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
            string code = (string)(await Expect(ada, "joined"))["code"]!;
            using ClientWebSocket bo = await Connect(server, Guest("Bo", room: code));
            await Expect(bo, "joined");
            await Send(bo, new JsonObject { ["type"] = "room", ["do"] = "seat", ["seat"] = 2 });
            await Expect(ada, "room", r => r["seats"]![2] != null);
            await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
            JsonNode adaView = await Expect(ada, "view");

            // The running game, live, with who plays which seat
            JsonNode list = await Matches(http);
            Assert.Equal(30, (double)list["playerDataDays"]!);
            JsonNode game = Assert.Single(list["matches"]!.AsArray())!;
            string id = (string)game["id"]!;
            Assert.True((bool)game["live"]!);
            Assert.Equal(MatchLog.Running, (string?)game["end"]);
            Assert.Equal(code, (string?)game["room"]);
            Assert.Equal(["Ada", "Bo"], game["players"]!.AsArray().Select(p => (string?)p!["name"]));
            Assert.Equal([0, 2], game["players"]!.AsArray().Select(p => (int)p!["seat"]!));
            Assert.Equal(["Human", "MCTS Easy", "Human", "MCTS Easy"], game["seats"]!.AsArray().Select(s => (string?)s));
            Assert.Equal("MCTS Easy", (string?)game["bots"]);

            // A move later the save file is the live position with that move, as the client loads it
            JsonNode settlement = adaView["legal"]!["placements"]!.AsArray().First(p => (string?)p!["kind"] == "settlement")!;
            await Send(ada, new JsonObject { ["type"] = "move", ["move"] = new JsonObject { ["kind"] = "settlement", ["index"] = settlement["index"]!.DeepClone() } });
            await Expect(bo, "view", v => v["board"]!["buildings"]!.AsArray().Count > 0);
            HttpResponseMessage saved = await http.SendAsync(AdminRequest(HttpMethod.Get, $"/api/admin/matches/{id}/save", "admin-secret"));
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal("application/x-yaml", saved.Content.Headers.ContentType!.MediaType);
            Assert.Equal("attachment", saved.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal($"lanzenbrecher-{id}.yaml", saved.Content.Headers.ContentDisposition.FileName!.Trim('"'));
            Assert.Equal("no-store", saved.Headers.CacheControl!.ToString());
            SaveFile save = Common.Serialization.SaveFileSerializer.Deserialize(await saved.Content.ReadAsStringAsync());
            Assert.NotEmpty(save.PlayedActions);
            Assert.Contains(save.PlayedActions, a => a is Common.Actions.FirstInitialSettlementAction { PlayerIndex: 0 });

            // The moves as the game's log reads them
            (HttpStatusCode status, JsonNode log) = await Admin(http, HttpMethod.Get, $"/api/admin/matches/{id}/log");
            Assert.Equal(HttpStatusCode.OK, status);
            string text = string.Concat(log["lines"]!.AsArray().SelectMany(l => l!["segments"]?.AsArray().Select(p => (string)p![0]!) ?? []));
            Assert.Contains("Blue", text);
            Assert.Contains("settlement", text);

            // The checkpoint writes it to disk while the game runs
            string summary = Directory.GetFiles(folder.Path, $"{id}.json", SearchOption.AllDirectories).Single();
            await WaitFor(() => (int?)JsonNode.Parse(File.ReadAllText(summary))!["moves"] >= 1);
            Assert.Equal(MatchLog.Running, (string?)JsonNode.Parse(File.ReadAllText(summary))!["end"]);

            // Only admins: no token, a player's token; and nothing for a game that isn't there or a name that isn't an ID
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/matches", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(AdminRequest(HttpMethod.Get, $"/api/admin/matches/{id}/save", "seat-secret"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/matches/20261208-001234-abcd/save", "admin-secret"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(AdminRequest(HttpMethod.Get, "/api/admin/matches/..%2F..%2Fserver.json/save", "admin-secret"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(AdminRequest(HttpMethod.Get, $"/api/admin/matches/{id}/other", "admin-secret"))).StatusCode);

            // An admin closes the room: the game ends as closed by an admin and is no longer live
            Assert.Equal(HttpStatusCode.OK, (await Admin(http, HttpMethod.Post, $"/api/admin/rooms/{code}/close")).status);
            game = (await Matches(http))["matches"]![0]!;
            Assert.False((bool)game["live"]!);
            Assert.Equal(MatchLog.ClosedByAdmin, (string?)game["end"]);
            Assert.NotNull(game["ended"]);
            // Its save file is now the one on disk, still with the move
            HttpResponseMessage after = await http.SendAsync(AdminRequest(HttpMethod.Get, $"/api/admin/matches/{id}/save", "admin-secret"));
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            Assert.NotEmpty(Common.Serialization.SaveFileSerializer.Deserialize(await after.Content.ReadAsStringAsync()).PlayedActions);
        }

        [Fact]
        public async Task AGamePlayedToItsEndIsLoggedAsFinishedAndTheServersStopEndsARunningOne()
        {
            using TempFolder folder = new();
            using Match match = NewMatch();
            TestUtil.Seed(12);
            GameState ended = TestUtil.NewGame();
            List<Common.Actions.Action> played = TestUtil.PlayRandomGame(ended);
            string first, second;
            // No timer tick in this test: the games' records end by what ends them (the lobby, the server's stop), not by a
            // checkpoint that might come first
            await using (SimulationServer server = await Start(match, Config(), matchLog: folder.Path, tick: TimeSpan.FromHours(1)))
            {
                using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
                using ClientWebSocket ada = await Connect(server, Guest("Ada", create: true));
                first = (string)(await Expect(ada, "joined"))["code"]!;
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "start" });
                await Expect(ada, "view");
                Match game = server.Rooms!.MatchOf(first)!;
                // A whole game, loaded into the room's match as if played there, then back to the lobby
                game.Handle(new SessionInfo("test", "Test", Role.Admin, null), new LoadGame(new GameState(ended), [.. played.Select(a => a.Clone())], []));
                await WaitFor(() => game.HasEnded);
                await Send(ada, new JsonObject { ["type"] = "room", ["do"] = "lobby" });
                await Expect(ada, "room", r => (string?)r["phase"] == "lobby");

                using ClientWebSocket cy = await Connect(server, Guest("Cy", create: true));
                second = (string)(await Expect(cy, "joined"))["code"]!;
                await Send(cy, new JsonObject { ["type"] = "room", ["do"] = "start" });
                await Expect(cy, "view");

                JsonArray matches = (await Matches(http))["matches"]!.AsArray();
                Assert.Equal([second, first], matches.Select(m => (string?)m!["room"]));
                Assert.Equal(MatchLog.Finished, (string?)matches[1]!["end"]);
                Assert.Equal(ended.Turn.PlayerIndex, (int?)matches[1]!["winner"]);
                Assert.Equal(played.Count, (int?)matches[1]!["moves"]);
                Assert.False((bool)matches[1]!["live"]!);
                Assert.Equal(["Ada"], matches[1]!["players"]!.AsArray().Select(p => (string?)p!["name"]));
                Assert.True((bool)matches[0]!["live"]!);
            }

            // The server stopped with the second game running: it ended as stopped, and the first is still finished
            await using MatchLog log = new(folder.Path, TimeSpan.FromDays(30));
            JsonArray reread = log.List(null, 10, _ => false)["matches"]!.AsArray();
            Assert.Equal([second, first], reread.Select(m => (string?)m!["room"]));
            Assert.Equal(MatchLog.Stopped, (string?)reread[0]!["end"]);
            Assert.Equal(MatchLog.Finished, (string?)reread[1]!["end"]);
        }
        #endregion

        [Fact]
        public async Task WithoutRoomsThereIsNoRoomPath()
        {
            using Match match = NewMatch();
            await using SimulationServer server = await SimulationServer.StartAsync(match, new ServerConfig { Port = 0 });
            Assert.Null(server.Rooms);
            using ClientWebSocket socket = new();
            socket.Options.SetRequestHeader("Origin", Origin(server));
            await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/room"), CancellationToken.None));
            using HttpClient http = new() { BaseAddress = new Uri(Origin(server)) };
            Assert.False((bool)PageConfig(await http.GetStringAsync("/"))["rooms"]!);
        }
    }
}
