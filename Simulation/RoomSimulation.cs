using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Simulation
{
    /// <summary>
    /// A client's hello to the public rooms: its name, its secret (kept for this computer, it brings the client back to its seat
    /// after a drop), and the code of the game to join, or none to open a new one. Replace closes the game of that code the
    /// client hosts, to open the new one (a server lets a guest host one game at a time)
    /// </summary>
    public sealed record RoomHello(string Name, string Secret, string? Code, string? Replace = null);

    /// <summary>
    /// The server's refusal of a hello, with the code of the game the guest hosts already if that was why (the client then
    /// asks whether to close it or go back to it)
    /// </summary>
    public sealed class RoomRefusedException(string message, string? hosting) : InvalidOperationException(message)
    {
        public string? Hosting { get; } = hosting;
    }

    /// <summary>
    /// A member of a room as the room's view lists them: whether they are connected, how long they have been gone (seconds,
    /// as of the view) and whether a bot plays their seat meanwhile
    /// </summary>
    public sealed record RoomPerson(string Member, string Name, bool Connected, bool Discord, double? GoneFor, bool BotPlays);

    /// <summary>
    /// A public game with a free seat as the server lists it (RoomHost.PublicGames): its code, how many sit, its bots and its
    /// decision time, no names
    /// </summary>
    public sealed record OpenGame(string Code, int Seated, string Bots, int DecisionTime)
    {
        private static readonly (int seconds, string label)[] DecisionLabels = [(0, "No limit"), (15, "15 s"), (30, "30 s"), (60, "1 min"), (120, "2 min")];

        /// <summary>
        /// Its line as the page has it (roomlogic.js openGameText)
        /// </summary>
        public string Text
        {
            get
            {
                string seated = Seated > 0 ? $"{Seated} of 4 seats taken." : "Nobody sits yet.";
                string bots = Bots.Length > 0 ? char.ToUpperInvariant(Bots[0]) + Bots[1..] : Bots;
                string time = DecisionLabels.FirstOrDefault(d => d.seconds == DecisionTime).label ?? "No limit";
                return $"{seated} Bots: {bots}. Decision time for players: {time}.";
            }
        }

        /// <summary>
        /// The games of the server's answer, leaving out what isn't one; none for an answer that can't be read
        /// </summary>
        public static List<OpenGame> ParseList(string json)
        {
            List<OpenGame> games = [];
            try
            {
                if (JsonNode.Parse(json)?["games"] is not JsonArray list) return games;
                foreach (JsonNode? game in list)
                {
                    if (game is not JsonObject g || RoomCodes.Normalize((string?)g["code"]) is not string code) continue;
                    games.Add(new OpenGame(code, (int?)g["seated"] ?? 0, (string?)g["bots"] ?? "", (int?)g["decisionTime"] ?? 0));
                }
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
                games.Clear();
            }
            return games;
        }
    }

    /// <summary>
    /// A room's view (RoomHost.RoomView) and the lobby's rules as the page has them (roomlogic.js lobbyModel): who may take
    /// which seat, remove whom, watch and start, and the lobby's line of status
    /// </summary>
    public sealed record RoomInfo(string Code, string Link, bool Playing, string You, string? Host, string Bots, string[] BotLevels, bool Paused, bool Locked,
        bool Discord, RoomPerson?[] Seats, RoomPerson[] Watchers, double TurnGrace, double GameGrace, uint? MapSeed = null, bool CenterDesert = false,
        int DecisionTime = 0, double? ClosesIn = null, bool Public = false)
    {
        /// <summary>
        /// When this view came, by this computer's clock (a quiet room's notice counts down from there)
        /// </summary>
        public DateTime ReceivedAt { get; init; } = DateTime.UtcNow;

        /// <summary>
        /// A quiet room's notice that it closes, counting down, or null
        /// </summary>
        public string? StaleNotice(DateTime now)
        {
            if (ClosesIn is not double closes) return null;
            int left = (int)Math.Max(0, Math.Ceiling(closes - (now - ReceivedAt).TotalSeconds));
            return $"Nothing has happened here for a while. This game closes in {left / 60}:{left % 60:00} unless someone keeps it open.";
        }

        public static RoomInfo Parse(JsonNode json)
        {
            static RoomPerson Person(JsonNode node) => new((string)node["member"]!, (string?)node["name"] ?? "", (bool?)node["connected"] ?? false,
                (bool?)node["discord"] ?? false, (double?)node["goneFor"], (bool?)node["botPlays"] ?? false);
            return new RoomInfo((string)json["code"]!, (string?)json["link"] ?? "", (string?)json["phase"] == "playing", (string)json["you"]!, (string?)json["host"],
                (string?)json["bots"] ?? "", [.. json["botLevels"]?.AsArray().Select(l => (string)l!) ?? []], (bool?)json["paused"] ?? false, (bool?)json["locked"] ?? false,
                (bool?)json["discord"] ?? false, [.. json["seats"]!.AsArray().Select(s => s == null ? null : Person(s))],
                [.. json["watchers"]?.AsArray().Select(w => Person(w!)) ?? []], (double?)json["graces"]?["turn"] ?? 0, (double?)json["graces"]?["game"] ?? 0,
                (uint?)json["map"]?["seed"], (bool?)json["map"]?["centerDesert"] ?? false, (int?)json["decisionTime"] ?? 0, (double?)json["closesIn"],
                (bool?)json["public"] ?? false);
        }

        public bool IsHost => Host == You;

        public int? MySeat => Array.FindIndex(Seats, s => s?.Member == You) is int seat and >= 0 ? seat : null;

        // The host may watch, so they are looked for among the watchers too
        public string? HostName => Seats.OfType<RoomPerson>().Concat(Watchers).FirstOrDefault(m => m.Member == Host)?.Name;

        public bool CanTake(int seat) => !Playing && Seats[seat] == null;

        public bool CanKick(RoomPerson person) => IsHost && person.Member != You;

        public bool CanWatch => MySeat != null && !Playing;

        public bool CanStart => IsHost && !Playing && Seats.Any(s => s != null) && !Paused;

        public string Status =>
            Playing ? "The game is running."
            // The server's admins can pause new games (to spare the machine): the lobby stays, its start waits
            : Paused ? "Maintenance mode: no new games for now. Please wait or check back later."
            : IsHost ? Seats.Any(s => s != null) ? "Start when everyone is in. Empty seats get bots." : "Take a seat to start a game."
            : $"Waiting for {HostName ?? "the host"} to start.";
    }

    /// <summary>
    /// A game in the public rooms, as the C# client plays it: a guest of the room like a browser's (by the room's code, with
    /// a secret that brings it back to its seat), which gets the room's views and, during a game, the match's own events as
    /// its seat sees them (as on /match), and sends its moves and the room's commands. The client draws the lobby from Room.
    /// </summary>
    public sealed partial class RoomSimulation : ISimulation
    {
        private readonly ClientWebSocket _socket;
        // The room's views and its refusals, and the match's events, in the order they came
        private readonly ConcurrentQueue<object> _incoming = new();
        private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _closing = new();
        private readonly Task _receiving, _sending;

        private sealed record RoomRefusal(string Message);

        public string Code { get; }
        public string Link { get; }
        public string MemberId { get; }

        /// <summary>
        /// The room as its last view showed it, and how many views came (the lobby redraws when it changes)
        /// </summary>
        public RoomInfo? Room { get; private set; }
        public int RoomVersion { get; private set; }

        /// <summary>
        /// The session of the room's current or last game (the player of this member's seat, or a watcher); null before the
        /// first game
        /// </summary>
        public SessionInfo? Session { get; private set; }
        public ClientGame Game { get; } = new ClientGame();
        public bool IsConnected { get; private set; } = true;

        /// <summary>
        /// Refusals of the room and the match, oldest first
        /// </summary>
        public List<string> Errors { get; } = [];
        public string? ClosedReason { get; private set; }

        /// <summary>
        /// The room's chat as it came, oldest first (the last 100 lines), how many times it changed, and the server's last
        /// announcement (shown over the screen for a while)
        /// </summary>
        public List<ChatLine> Chat { get; } = [];
        // Every line that came, also those the list no longer keeps
        public int ChatReceived { get; private set; }

        /// <summary>
        /// The ended game's save file the server sent last (its file name and text), after RequestSave, and how many came
        /// </summary>
        public (string Name, string Text)? ReceivedSave { get; private set; }
        public int SaveVersion { get; private set; }

        private sealed record SaveMessage(string Name, string Text);
        private sealed record ChatMessage(ChatLine[] Lines, bool Backlog);
        public int ChatVersion { get; private set; }
        public ChatLine? LastAnnouncement { get; private set; }
        // When it came, by this computer's clock
        public DateTime AnnouncementCameAt { get; private set; }
        public const int MaxChatLines = 100;

        public string Description => IsConnected ? $"Game #{Code}" : $"Disconnected from game #{Code}" + (ClosedReason != null ? $" ({ClosedReason})" : "");

        private RoomSimulation(ClientWebSocket socket, string code, string link, string member)
        {
            _socket = socket;
            Code = code;
            Link = link;
            MemberId = member;
            _receiving = Task.Run(ReceiveLoopAsync);
            _sending = Task.Run(SendLoopAsync);
        }

        // A game's snapshot with its whole history stays far below this; more is a broken or hostile server
        private const int MaxMessageBytes = 64 * 1024 * 1024;
        private const string ServerExample = "play.lanzenbrecher.de";

        /// <summary>
        /// Where to connect for a server's address and a game's code or invite link: the rooms' WebSocket (wss:// for a
        /// name without a port, ws:// for an address with one or for this computer, as a scheme says otherwise) and the code
        /// (null to open a new game). An invite link names its own server. Or why the text can't be read.
        /// </summary>
        /// <summary>
        /// Where the server of a room connection lists its open games (http or https as the connection is plain or encrypted)
        /// </summary>
        public static Uri PublicGamesUri(Uri room)
        {
            UriBuilder list = new(room) { Scheme = room.Scheme == "wss" ? "https" : "http", Path = "/api/rooms/public", Query = "", Fragment = "" };
            if (room.IsDefaultPort) list.Port = -1;
            return list.Uri;
        }

        private static readonly HttpClient ListClient = new() { Timeout = TimeSpan.FromSeconds(5) };

        /// <summary>
        /// The open games of a room connection's server; none if it doesn't answer
        /// </summary>
        public static async Task<List<OpenGame>> PublicGamesAsync(Uri room)
        {
            try
            {
                return OpenGame.ParseList(await ListClient.GetStringAsync(PublicGamesUri(room)));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return [];
            }
        }

        /// <summary>
        /// The name the save dialog offers for a room's save file: the server's, if it is a plain name ending in .yaml (letters,
        /// digits, spaces, dots, dashes and underscores), otherwise one of this client's. A server could otherwise propose any
        /// file of the client's folder, a script or a path
        /// </summary>
        public static string SaveName(string? sent, string code) =>
            sent is not null && SafeSaveName().IsMatch(sent) ? sent : $"lanzenbrecher-{code}.yaml";

        [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _.-]{0,80}\.[Yy][Aa][Mm][Ll]$")]
        private static partial System.Text.RegularExpressions.Regex SafeSaveName();

        public static (Uri? Uri, string? Code, string? Error) Target(string server, string? codeOrLink)
        {
            string text = codeOrLink?.Trim() ?? "";
            string? code = null;
            if (text.Contains('/'))
            {
                // An invite link: its server, and its code at the end of its path
                string link = text.Contains("://") ? text : $"https://{text}";
                if (!Uri.TryCreate(link, UriKind.Absolute, out Uri? parsed)) return (null, null, "That link has no game's code at its end.");
                string last = parsed.AbsolutePath.TrimEnd('/').Split('/')[^1];
                code = RoomCodes.Normalize(last);
                if (code == null) return (null, null, "That link has no game's code at its end.");
                server = parsed.GetLeftPart(UriPartial.Authority);
            }
            else if (text.Length > 0)
            {
                code = RoomCodes.Normalize(text);
                if (code == null) return (null, null, "A game's code has five letters and digits, like K7QX4.");
            }

            string address = server.Trim().TrimEnd('/');
            if (address.Length == 0) return (null, null, $"Which server? For example {ServerExample}.");
            bool hasScheme = address.Contains("://");
            if (!Uri.TryCreate(hasScheme ? address : $"tcp://{address}", UriKind.Absolute, out Uri? uri) || uri.Host.Length == 0 || address.Contains(' '))
                return (null, null, $"That isn't a server's address (like {ServerExample}).");
            // No scheme: a host name without a port is a public server behind TLS; a port, an IP address or this computer isn't
            bool plain = !uri.IsDefaultPort || uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || uri.Host == "localhost";
            string? scheme = uri.Scheme switch
            {
                "ws" or "http" => "ws",
                "wss" or "https" => "wss",
                "tcp" => plain ? "ws" : "wss",
                _ => null,
            };
            if (scheme == null) return (null, null, $"That isn't a server's address (like {ServerExample}).");
            UriBuilder target = new(uri) { Scheme = scheme, Path = SimulationServer.RoomPath, Query = "", Fragment = "" };
            // The scheme's own port goes without saying (80 for ws and http, 443 for wss and https)
            if (uri.IsDefaultPort) target.Port = -1;
            return (target.Uri, code, null);
        }

        /// <summary>
        /// A guest's secret: 24 random bytes as 32 URL-safe characters, as the page makes one
        /// </summary>
        public static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');

        /// <summary>
        /// Whether a server takes a text as a guest's secret (the rule RoomHost checks a hello by)
        /// </summary>
        public static bool IsSecret(string? text) => text != null && RoomHost.GuestSecret().IsMatch(text);

        /// <summary>
        /// Which server a secret belongs to: the scheme, host and port of its rooms' address, as a browser keeps one per origin
        /// </summary>
        public static string SecretKey(Uri target) => target.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

        /// <summary>
        /// This computer's secret for a server, made on first use (or again where the server wouldn't take the stored one): one
        /// per server, so an invite link to another server never learns the secret this computer plays with on the public one
        /// </summary>
        public static string SecretFor(IDictionary<string, string> secrets, Uri target)
        {
            string key = SecretKey(target);
            if (!secrets.TryGetValue(key, out string? secret) || !IsSecret(secret)) secrets[key] = secret = NewSecret();
            return secret;
        }

        /// <summary>
        /// Connects to the rooms and says hello: joins the game of the code, or opens a new one. Throws if the server refuses
        /// (with its reason) or can't be reached
        /// </summary>
        public static async Task<RoomSimulation> ConnectAsync(Uri uri, RoomHello hello, CancellationToken cancellation = default)
        {
            ClientWebSocket socket = new();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await socket.ConnectAsync(uri, timeout.Token);
                // The client reads the room's chat (a server sends it only to clients that say so)
                JsonObject message = new() { ["type"] = "hello", ["name"] = hello.Name, ["secret"] = hello.Secret, ["version"] = Protocol.Version, ["chat"] = true };
                if (hello.Code != null) message["room"] = hello.Code;
                else message["create"] = true;
                if (hello.Code == null && hello.Replace != null) message["replace"] = hello.Replace;
                await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token);

                string? first = await SimulationServer.ReceiveAsync(socket, timeout.Token, MaxMessageBytes);
                JsonNode? answer = first != null ? JsonNode.Parse(first) : null;
                return (string?)answer?["type"] switch
                {
                    "joined" => new RoomSimulation(socket, (string)answer!["code"]!, (string?)answer["link"] ?? "", (string)answer["member"]!),
                    nameof(ErrorEvent) => throw new RoomRefusedException((string?)answer!["message"] ?? "The server refused.", RoomCodes.Normalize((string?)answer["hosting"])),
                    _ => throw new InvalidOperationException("The server closed the connection.")
                };
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public void Send(Command command)
        {
            if (!_outgoing.Writer.TryWrite(Protocol.Serialize(command))) _incoming.Enqueue(new ErrorEvent("Not connected."));
        }

        /// <summary>
        /// A command of the room's lobby (seat, watch, bots, lock, unlock, kick, start, lobby), as the page sends it
        /// </summary>
        /// <summary>
        /// Says something in the room's chat: everyone gets it back as a line, this client too (or a refusal as an error)
        /// </summary>
        public void SendChat(string text)
        {
            if (!_outgoing.Writer.TryWrite(new JsonObject { ["type"] = "chat", ["text"] = text }.ToJsonString())) _incoming.Enqueue(new RoomRefusal("Not connected."));
        }

        /// <summary>
        /// Asks for the game's save file, which the server gives once the game has ended (ReceivedSave), or refuses
        /// </summary>
        public void RequestSave()
        {
            if (!_outgoing.Writer.TryWrite(new JsonObject { ["type"] = "save" }.ToJsonString())) _incoming.Enqueue(new RoomRefusal("Not connected."));
        }

        public void SendRoom(string what, int? seat = null, string? level = null, string? member = null, int? seconds = null, bool? on = null)
        {
            JsonObject message = new() { ["type"] = "room", ["do"] = what };
            if (seconds != null) message["seconds"] = seconds;
            if (on != null) message["on"] = on;
            if (seat != null) message["seat"] = seat;
            if (level != null) message["level"] = level;
            if (member != null) message["member"] = member;
            if (!_outgoing.Writer.TryWrite(message.ToJsonString())) _incoming.Enqueue(new RoomRefusal("Not connected."));
        }

        public List<MatchEvent> ProcessEvents(Action<MatchEvent>? afterEach = null)
        {
            List<MatchEvent> events = [];
            while (_incoming.TryDequeue(out object? item))
            {
                MatchEvent e;
                switch (item)
                {
                    case RoomInfo room:
                        Room = room;
                        RoomVersion++;
                        continue;
                    case SaveMessage save:
                        ReceivedSave = (save.Name, save.Text);
                        SaveVersion++;
                        continue;
                    case ChatMessage(ChatLine[] lines, bool backlog):
                        Chat.AddRange(lines);
                        ChatReceived += lines.Length;
                        if (Chat.Count > MaxChatLines) Chat.RemoveRange(0, Chat.Count - MaxChatLines);
                        // Only an announcement that comes now, not one among the recent lines after joining
                        if (!backlog && lines.LastOrDefault(l => l.Kind == ChatLine.Announcement) is ChatLine announcement)
                        {
                            LastAnnouncement = announcement;
                            AnnouncementCameAt = DateTime.UtcNow;
                        }
                        ChatVersion++;
                        continue;
                    // The room's refusals come as the match's, so the client shows both alike
                    case RoomRefusal refusal:
                        e = new ErrorEvent(refusal.Message);
                        break;
                    case MatchEvent matchEvent:
                        e = matchEvent;
                        break;
                    default:
                        continue;
                }
                switch (e)
                {
                    case ErrorEvent error: Errors.Add(error.Message); break;
                    case WelcomeEvent welcome: Session = welcome.Session; break;
                    case ClosedEvent closed: ClosedReason ??= closed.Reason; break;
                }
                Game.Apply(e);
                events.Add(e);
                afterEach?.Invoke(e);
            }
            return events;
        }

        private async Task ReceiveLoopAsync()
        {
            try
            {
                while (!_closing.IsCancellationRequested)
                {
                    string? text = await SimulationServer.ReceiveAsync(_socket, _closing.Token, MaxMessageBytes);
                    if (text == null) break;
                    try
                    {
                        // The room's messages are named in lower case, the match's events by their class
                        JsonNode? json = JsonNode.Parse(text);
                        switch ((string?)json?["type"])
                        {
                            case "room": _incoming.Enqueue(RoomInfo.Parse(json!["room"]!)); break;
                            case "error": _incoming.Enqueue(new RoomRefusal((string?)json!["message"] ?? "Refused.")); break;
                            case "joined": break;
                            case "chat":
                                _incoming.Enqueue(new ChatMessage([.. json!["messages"]!.AsArray().Select(l => ChatLine.Parse(l!))], (bool?)json["backlog"] ?? false));
                                break;
                            case "save": _incoming.Enqueue(new SaveMessage(SaveName((string?)json!["name"], Code), (string?)json["text"] ?? "")); break;
                            default: _incoming.Enqueue(Protocol.DeserializeEvent(text)); break;
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        _incoming.Enqueue(new ErrorEvent($"Could not read a message from the server: {e.Message}"));
                    }
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The connection broke or this side closed it
            }
            finally
            {
                IsConnected = false;
                _outgoing.Writer.TryComplete();
                _incoming.Enqueue(new ClosedEvent("The connection closed"));
            }
        }

        private async Task SendLoopAsync()
        {
            try
            {
                await foreach (string message in _outgoing.Reader.ReadAllAsync(_closing.Token))
                    await _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, _closing.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            IsConnected = false;
            _outgoing.Writer.TryComplete();
            try
            {
                if (_socket.State == WebSocketState.Open)
                    _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None).Wait(1000);
            }
            catch (Exception)
            {
                // Closing is best effort
            }
            _closing.Cancel();
            Task.WaitAll([_receiving, _sending], 2000);
            _socket.Dispose();
        }
    }
}
