using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The C# client in the public rooms (RoomSimulation, RoomInfo): where a server and a code or an invite link lead, and the
    /// lobby's rules as the page has them (roomlogic.js lobbyModel)
    /// </summary>
    public class RoomClientTests
    {
        [Theory]
        [InlineData("play.lanzenbrecher.de", "k7qx4", "wss://play.lanzenbrecher.de/room", "K7QX4")]
        [InlineData("play.lanzenbrecher.de", " https://play.lanzenbrecher.de/K7QX4 ", "wss://play.lanzenbrecher.de/room", "K7QX4")]
        [InlineData("", "play.lanzenbrecher.de/K7QX4", "wss://play.lanzenbrecher.de/room", "K7QX4")]
        [InlineData("10.0.0.7:17099", "AB2CD", "ws://10.0.0.7:17099/room", "AB2CD")]
        [InlineData("localhost:17099", null, "ws://localhost:17099/room", null)]
        [InlineData(" http://192.168.1.2:17099/ ", "", "ws://192.168.1.2:17099/room", null)]
        [InlineData("https://games.example", "http://192.168.1.2:17099/ab2cd", "ws://192.168.1.2:17099/room", "AB2CD")]
        [InlineData("wss://games.example:8443", "AB2CD", "wss://games.example:8443/room", "AB2CD")]
        [InlineData("games.example/", "AB2CD", "wss://games.example/room", "AB2CD")]
        [InlineData("[::1]:17099", "AB2CD", "ws://[::1]:17099/room", "AB2CD")]
        [InlineData("192.168.1.2", "AB2CD", "ws://192.168.1.2/room", "AB2CD")]
        [InlineData("localhost", "AB2CD", "ws://localhost/room", "AB2CD")]
        public void AServerAndACodeOrAnInviteLinkSayWhereToConnect(string server, string? code, string uri, string? expected)
        {
            (Uri? target, string? found, string? error) = RoomSimulation.Target(server, code);
            Assert.Null(error);
            Assert.Equal(uri, target!.ToString());
            Assert.Equal(expected, found);
        }

        [Theory]
        [InlineData("", "AB2CD", "Which server? For example play.lanzenbrecher.de.")]
        [InlineData("  ", null, "Which server? For example play.lanzenbrecher.de.")]
        [InlineData("play.lanzenbrecher.de", "AB", "A game's code has five letters and digits, like K7QX4.")]
        [InlineData("play.lanzenbrecher.de", "AB2C0", "A game's code has five letters and digits, like K7QX4.")]
        [InlineData("play.lanzenbrecher.de", "https://play.lanzenbrecher.de/", "That link has no game's code at its end.")]
        [InlineData("ftp://games.example", "AB2CD", "That isn't a server's address (like play.lanzenbrecher.de).")]
        [InlineData("games example", "AB2CD", "That isn't a server's address (like play.lanzenbrecher.de).")]
        public void WhatCantBeReadSaysWhy(string server, string? code, string error)
        {
            (Uri? target, string? found, string? why) = RoomSimulation.Target(server, code);
            Assert.Null(target);
            Assert.Null(found);
            Assert.Equal(error, why);
        }

        private static JsonObject Room(Action<JsonObject>? change = null)
        {
            JsonObject room = JsonNode.Parse("""
                {"code": "K7QX4", "link": "https://play.lanzenbrecher.test/K7QX4", "phase": "lobby", "you": "a", "host": "a", "bots": "medium",
                 "botLevels": ["easy", "medium", "hard"], "paused": false, "locked": false, "discord": false,
                 "seats": [{"member": "a", "name": "Ada", "discord": false, "connected": true, "goneFor": null, "botPlays": false}, null,
                           {"member": "b", "name": "Bo", "discord": true, "connected": false, "goneFor": 12.5, "botPlays": true}, null],
                 "watchers": [{"member": "c", "name": "Cy", "discord": false, "connected": true, "goneFor": null, "botPlays": false}],
                 "graces": {"turn": 20, "game": 60}}
                """)!.AsObject();
            change?.Invoke(room);
            return room;
        }

        [Fact]
        public void AQuietRoomsNoticeCountsDownFromItsView()
        {
            RoomInfo quiet = RoomInfo.Parse(Room(r => r["closesIn"] = 299.2)) with { ReceivedAt = new DateTime(2026, 12, 8, 1, 0, 0, DateTimeKind.Utc) };
            Assert.Equal("Nothing has happened here for a while. This game closes in 5:00 unless someone keeps it open.", quiet.StaleNotice(quiet.ReceivedAt));
            Assert.Equal("Nothing has happened here for a while. This game closes in 4:00 unless someone keeps it open.", quiet.StaleNotice(quiet.ReceivedAt.AddSeconds(60)));
            Assert.Contains("closes in 0:00", quiet.StaleNotice(quiet.ReceivedAt.AddMinutes(9)));
            Assert.Null(RoomInfo.Parse(Room()).StaleNotice(DateTime.UtcNow));
        }

        [Fact]
        public void TheRoomsViewIsReadWithEverySeatAndWatcher()
        {
            RoomInfo info = RoomInfo.Parse(Room());
            Assert.Equal("K7QX4", info.Code);
            Assert.Equal("https://play.lanzenbrecher.test/K7QX4", info.Link);
            Assert.False(info.Playing);
            Assert.Equal("medium", info.Bots);
            Assert.Equal(["easy", "medium", "hard"], info.BotLevels);
            Assert.Equal(["Ada", null, "Bo", null], info.Seats.Select(s => s?.Name));
            Assert.Equal(new RoomPerson("b", "Bo", Connected: false, Discord: true, GoneFor: 12.5, BotPlays: true), info.Seats[2]);
            Assert.Equal(["Cy"], info.Watchers.Select(w => w.Name));
            Assert.Equal((20.0, 60.0), (info.TurnGrace, info.GameGrace));
            Assert.False(info.Locked);
            Assert.False(info.Paused);
            Assert.False(info.Public);
            Assert.True(RoomInfo.Parse(Room(r => r["public"] = true)).Public);
        }

        [Theory]
        [InlineData("wss://play.lanzenbrecher.de/room", "https://play.lanzenbrecher.de/api/rooms/public")]
        [InlineData("ws://localhost:17099/room", "http://localhost:17099/api/rooms/public")]
        [InlineData("wss://games.example:8443/room", "https://games.example:8443/api/rooms/public")]
        public void TheOpenGamesComeFromTheRoomsServer(string room, string list)
        {
            Assert.Equal(list, RoomSimulation.PublicGamesUri(new Uri(room)).ToString());
        }

        [Fact]
        public void TheOpenGamesAreReadWithoutNamesAndWhatIsntAGameIsLeftOut()
        {
            List<OpenGame> games = OpenGame.ParseList("""
                {"games": [{"code": "K7QX4", "seated": 1, "bots": "easy", "decisionTime": 0, "map": {"seed": 7, "centerDesert": true}},
                           {"code": "no!", "seated": 1, "bots": "easy", "decisionTime": 0},
                           {"code": "AB2CD", "seated": 0, "bots": "hard", "decisionTime": 60}]}
                """);
            Assert.Equal(["K7QX4", "AB2CD"], games.Select(g => g.Code));
            Assert.Equal("1 of 4 seats taken. Bots: Easy. Decision time for players: No limit.", games[0].Text);
            Assert.Equal("Nobody sits yet. Bots: Hard. Decision time for players: 1 min.", games[1].Text);
            Assert.Empty(OpenGame.ParseList("not json"));
            Assert.Empty(OpenGame.ParseList("""{"games": 3}"""));
            Assert.Empty(OpenGame.ParseList("[]"));
        }

        [Theory]
        [InlineData("lanzenbrecher-K7QX4-20261208-0130.yaml", "lanzenbrecher-K7QX4-20261208-0130.yaml")]
        [InlineData("My game.YAML", "My game.YAML")]
        [InlineData(null, "lanzenbrecher-K7QX4.yaml")]
        [InlineData("Client.runtimeconfig.json", "lanzenbrecher-K7QX4.yaml")]
        [InlineData("run.cmd", "lanzenbrecher-K7QX4.yaml")]
        [InlineData("desktop.ini", "lanzenbrecher-K7QX4.yaml")]
        [InlineData("../../Client.dll.yaml", "lanzenbrecher-K7QX4.yaml")]
        [InlineData(@"C:\Windows\a.yaml", "lanzenbrecher-K7QX4.yaml")]
        [InlineData("%s%n.yaml", "lanzenbrecher-K7QX4.yaml")]
        [InlineData(".yaml", "lanzenbrecher-K7QX4.yaml")]
        [InlineData("game.yaml.cmd", "lanzenbrecher-K7QX4.yaml")]
        public void AServersSaveNameIsKeptOnlyAsAPlainYamlName(string? sent, string kept)
        {
            Assert.Equal(kept, RoomSimulation.SaveName(sent, "K7QX4"));
            // Nor a name longer than a file name should be
            Assert.Equal("lanzenbrecher-K7QX4.yaml", RoomSimulation.SaveName(new string('a', 120) + ".yaml", "K7QX4"));
        }

        [Fact]
        public void ChatLinesNeverReachAnImGuiFormat()
        {
            // ImGui.NET passes the text of Text, TextWrapped and the like as a printf format: a visitor's "%s%s%s" in the chat
            // made every client in the room read arguments that aren't there and crash. Chat text goes through TextUnformatted
            string chat = File.ReadAllText(Path.Combine(ClientFolder(), "GameScreen.Chat.cs"));
            Assert.Empty(ImGuiFormat.Matches(chat).Select(m => m.Value));
            Assert.Contains("ImGui.TextUnformatted(line.Text)", chat);
        }

        // ImGui's functions that read their text as a printf format (ImGui.NET passes it on as such)
        private static readonly System.Text.RegularExpressions.Regex ImGuiFormat =
            new(@"ImGui\.(Text|TextWrapped|TextDisabled|TextColored|BulletText|SetTooltip|SetItemTooltip|LabelText|LogText|TreeNodeV|TreeNodeExV)\(");

        private static string ClientFolder() => Path.Combine(Directory.GetParent(TestUtil.SourceFixtureDirectory())!.Parent!.FullName, "Client");

        [Fact]
        public void TheClientHandsNoTextToImGuiAsAFormat()
        {
            // The same for every text the client draws: a server's refusal or close reason, a guest's name in the admin
            // window, a save file's name or warning in the log. Any of them with a % would crash the client, so no ImGui
            // format function is called anywhere in the client, not even with a fixed text: everything goes through UIText,
            // which draws it with TextUnformatted
            string folder = ClientFolder();
            List<string> found = [];
            foreach (string file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(folder, file);
                if (relative.StartsWith("bin") || relative.StartsWith("obj")) continue;
                string source = File.ReadAllText(file);
                found.AddRange(ImGuiFormat.Matches(source).Select(m => $"{relative}: {m.Value}"));
                // TreeNode and TreeNodeEx read a format after an ID
                found.AddRange(System.Text.RegularExpressions.Regex.Matches(source, @"ImGui\.TreeNode(Ex)?\([^;]*,").Select(m => $"{relative}: {m.Value}"));
                // A widget's own format (a slider's "%.0f%%") is a fixed text of ours, never built from anything
                found.AddRange(System.Text.RegularExpressions.Regex.Matches(source, @"ImGui\.(Slider|Drag|Input)(Float|Int|Double|Scalar)\w*\([^;]*\$""").Select(m => $"{relative}: {m.Value}"));
            }
            Assert.Empty(found);
            // UIText draws through TextUnformatted only, with the wrap and the color pushed around it
            string helper = File.ReadAllText(Path.Combine(folder, "UIText.cs"));
            Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(helper, @"ImGui\.TextUnformatted\(text\)|Colored\(ImGui\.GetStyle").Count);
            Assert.Contains("ImGui.PushTextWrapPos(0);", helper);
            Assert.Contains("ImGui.PushStyleColor(ImGuiCol.Text, color);", helper);
            Assert.Contains("ImGui.PopStyleColor();", helper);
            Assert.Contains("ImGui.PopTextWrapPos();", helper);
            // And the client uses it where the texts come from outside
            string online = File.ReadAllText(Path.Combine(folder, "GameScreen.Online.cs")), admin = File.ReadAllText(Path.Combine(folder, "GameScreen.Admin.cs"));
            Assert.Contains("UIText.Wrapped($\"The connection ended: {_disconnectReason ?? room.ClosedReason ?? \"closed\"}.\")", online);
            Assert.Contains("UIText.Disabled(session.Address)", admin);
            Assert.Contains("UIText.Wrapped(_text)", File.ReadAllText(Path.Combine(folder, "Logging", "StrEntry.cs")));
        }

        [Fact]
        public void AHiddenCodeShowsAsManyStarsWhereverItIsShown()
        {
            Assert.Equal("Game #*****", RoomCodes.Mask("Game #K7QX4", "K7QX4", hidden: true));
            Assert.Equal("https://play.lanzenbrecher.de/*****", RoomCodes.Mask("https://play.lanzenbrecher.de/K7QX4", "K7QX4", hidden: true));
            Assert.Equal("Game #K7QX4", RoomCodes.Mask("Game #K7QX4", "K7QX4", hidden: false));
            Assert.Equal("Local game", RoomCodes.Mask("Local game", "K7QX4", hidden: true));
        }

        [Fact]
        public void APublicGamesCodeIsAlwaysShownAndTheSettingHidesTheOthers()
        {
            RoomInfo listed = RoomInfo.Parse(Room(r => r["public"] = true)), unlisted = RoomInfo.Parse(Room());
            // The start pages list a public game's code anyway, so hiding it would only keep it from its own lobby
            Assert.False(RoomCodes.Hidden(true, listed));
            Assert.True(RoomCodes.Hidden(true, unlisted));
            Assert.False(RoomCodes.Hidden(false, listed));
            Assert.False(RoomCodes.Hidden(false, unlisted));
            // Before the room's first view the setting holds
            Assert.True(RoomCodes.Hidden(true, null));
            Assert.False(RoomCodes.Hidden(false, null));
        }

        [Fact]
        public void TheClientHidesARoomsCodeOnlyByTheRoomsRule()
        {
            // Every place the client shows a room's code asks whether the room hides it (a public game never does), none reads
            // the setting alone. The lobby's button that hides it is drawn only where it would hide something
            string client = Path.Combine(Directory.GetParent(TestUtil.SourceFixtureDirectory())!.Parent!.FullName, "Client");
            string[] sources = [.. Directory.GetFiles(client, "*.cs").Select(File.ReadAllText)];
            System.Text.RegularExpressions.Regex masks = new(@"RoomCodes\.Mask\((?:[^()]|\([^()]*\))*\)");
            List<string> calls = [.. sources.SelectMany(source => masks.Matches(source).Select(m => m.Value))];
            Assert.True(calls.Count >= 4, $"Found {calls.Count} places");
            Assert.All(calls, call => Assert.Contains("CodeHidden(", call));
            Assert.All(calls, call => Assert.DoesNotContain("HideCode", call));
            string online = sources.Single(source => source.Contains("\"lobbyhidecode\""));
            Assert.Contains("info?.Public != true && DrawButton(dl, \"lobbyhidecode\"", online);
        }

        [Fact]
        public void TheHostCanStartRemoveTheOthersAndTakeFreeSeats()
        {
            RoomInfo info = RoomInfo.Parse(Room());
            Assert.True(info.IsHost);
            Assert.Equal(0, info.MySeat);
            Assert.True(info.CanStart);
            Assert.True(info.CanWatch);
            Assert.Equal([false, true, false, true], Enumerable.Range(0, 4).Select(info.CanTake));
            Assert.Equal([false, false, true, false], info.Seats.Select(s => s != null && info.CanKick(s)));
            Assert.True(info.CanKick(info.Watchers[0]));
            Assert.Equal("Start when everyone is in. Empty seats get bots.", info.Status);
        }

        [Fact]
        public void AMemberWhoIsntHostWaitsForTheHostByNameAndRemovesNobody()
        {
            RoomInfo info = RoomInfo.Parse(Room(r => r["you"] = "c"));
            Assert.False(info.IsHost);
            Assert.Null(info.MySeat);
            Assert.False(info.CanStart);
            Assert.False(info.CanWatch);
            Assert.All(info.Seats.OfType<RoomPerson>(), s => Assert.False(info.CanKick(s)));
            Assert.False(info.CanKick(info.Watchers[0]));
            Assert.Equal("Ada", info.HostName);
            Assert.Equal("Waiting for Ada to start.", info.Status);
            // A host who watches is found among the watchers
            Assert.Equal("Waiting for Cy to start.", RoomInfo.Parse(Room(r => r["host"] = "c")).Status);
        }

        [Fact]
        public void NobodySeatedMeansNoStartAndDuringAGameNoSeatsToTakeAndNoWatching()
        {
            RoomInfo empty = RoomInfo.Parse(Room(r =>
            {
                r["seats"] = new JsonArray(null, null, null, null);
                r["watchers"] = JsonNode.Parse("""[{"member": "a", "name": "Ada", "discord": false, "connected": true, "goneFor": null, "botPlays": false}]""");
            }));
            Assert.False(empty.CanStart);
            Assert.Equal("Take a seat to start a game.", empty.Status);
            Assert.False(empty.CanKick(empty.Watchers[0]));
            RoomInfo playing = RoomInfo.Parse(Room(r => r["phase"] = "playing"));
            Assert.True(playing.Playing);
            Assert.False(playing.CanStart);
            Assert.False(playing.CanWatch);
            Assert.All(Enumerable.Range(0, 4), seat => Assert.False(playing.CanTake(seat)));
            Assert.Equal("The game is running.", playing.Status);
            // Paused by the admins: the lobby stays, its start waits
            RoomInfo paused = RoomInfo.Parse(Room(r => r["paused"] = true));
            Assert.False(paused.CanStart);
            Assert.Equal("Maintenance mode: no new games for now. Please wait or check back later.", paused.Status);
        }

        [Fact]
        public void AGuestsSecretIsAsThePageMakesOne()
        {
            string secret = RoomSimulation.NewSecret();
            Assert.Matches("^[A-Za-z0-9_-]{32}$", secret);
            Assert.NotEqual(secret, RoomSimulation.NewSecret());
        }

        private static Uri Server(string server, string? codeOrLink = null) => RoomSimulation.Target(server, codeOrLink).Uri!;

        [Fact]
        public void AServersSecretIsMadeOnceAndKept()
        {
            Dictionary<string, string> secrets = [];
            string first = RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de"));
            Assert.Matches("^[A-Za-z0-9_-]{32}$", first);
            Assert.Equal(first, RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de")));
            // The same server however it was named: its invite link, its address with a scheme, other letter case
            Assert.Equal(first, RoomSimulation.SecretFor(secrets, Server("games.example", "https://play.lanzenbrecher.de/K7QX4")));
            Assert.Equal(first, RoomSimulation.SecretFor(secrets, Server("wss://PLAY.Lanzenbrecher.de/")));
            Assert.Single(secrets);
        }

        [Theory]
        [InlineData("games.example")]
        [InlineData("https://play.lanzenbrecher.de:8443")]
        [InlineData("http://play.lanzenbrecher.de")]
        [InlineData("lanzenbrecher.de")]
        public void AnotherServerGetsASecretOfItsOwn(string other)
        {
            // As a browser keeps one per origin: an invite link to someone else's server (or to this one without TLS, or on
            // another port) never learns the secret this computer plays with on the public server
            Dictionary<string, string> secrets = [];
            string public_ = RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de"));
            string elsewhere = RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de", $"{other}/K7QX4"));
            Assert.NotEqual(public_, elsewhere);
            Assert.Equal(2, secrets.Count);
            Assert.Equal(public_, RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de")));
            Assert.Equal(elsewhere, RoomSimulation.SecretFor(secrets, Server(other)));
        }

        [Theory]
        [InlineData("")]
        [InlineData("short")]
        [InlineData("has spaces in it, so no secret")]
        public void AStoredSecretTheServerWouldntTakeIsMadeAgain(string stored)
        {
            Dictionary<string, string> secrets = new() { [RoomSimulation.SecretKey(Server("play.lanzenbrecher.de"))] = stored };
            string secret = RoomSimulation.SecretFor(secrets, Server("play.lanzenbrecher.de"));
            Assert.True(RoomSimulation.IsSecret(secret));
            Assert.NotEqual(stored, secret);
            Assert.Equal(secret, Assert.Single(secrets).Value);
        }
    }
}
