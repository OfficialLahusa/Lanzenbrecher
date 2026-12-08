using Common;
using Microsoft.AspNetCore.Http;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Simulation
{
    /// <summary>
    /// Settings for tests: a fake Discord, shorter graces, a faster tick, another way to make a room's match
    /// </summary>
    internal sealed record RoomHostOptions
    {
        public HttpMessageHandler? DiscordHandler { get; init; }
        public RoomRules? Rules { get; init; }
        public TimeSpan? TickInterval { get; init; }
        public Func<SeatKind[], Match>? NewMatch { get; init; }
        // What gives memory back once no game runs (the GC's aggressive collection by default), and how often at most
        public Action? Trim { get; init; }
        public TimeSpan? TrimInterval { get; init; }
        // The match log's folder in place of the configuration's, and how often a running game is saved
        public string? MatchLogDirectory { get; init; }
        public TimeSpan? CheckpointInterval { get; init; }
        // How long the public list is kept before it is made anew
        public TimeSpan? PublicListCache { get; init; }
        // The characters a page and a client may have waiting to be sent (RoomHost.MaxQueuedChars)
        public (long page, long client)? MaxQueuedChars { get; init; }
    }

    /// <summary>
    /// The public rooms of a server (/room): pages open a room or join one by its code (browser guests, who keep a secret
    /// that brings them back to their seat) or come from a Discord activity (signed in through Discord, the room of their
    /// activity instance, which browser guests can join by its code as well). Each page gets the room's view after every
    /// change and, during a game, the game's view as its seat (or as a watcher) sees it, built from its own copy of the
    /// match as for /web. A timer lets members go who are gone, puts bots in for players who are gone and back out when
    /// they return, and closes rooms nobody has been in for a while. Admins see every room and can close one.
    ///
    /// The server is public, so a visitor gets only so much of it: rooms per address (an IPv6 address with its /64),
    /// connections per address, pages per member, messages per second and answers waiting to be sent, before the page is
    /// refused or closed. A lobby nobody is in closes after the lobby's grace, so rooms can't be held without being there
    /// (a room an admin opened excepted: it waits for its players, or its bots play, until nothing happened for a while). A
    /// host may list the lobby on the start pages (public), which shows its code and settings but no names.
    /// </summary>
    public sealed partial class RoomHost : IAsyncDisposable
    {
        /// <summary>
        /// A page in a room, or a client without a page (the C# client): its member, and the queue its loop reads (changes of
        /// the room, the game's events, the page's own messages)
        /// </summary>
        private sealed class Page
        {
            public required RoomMember Member { get; init; }
            // A client gets the match's own events, as many as come, instead of views it acknowledges one at a time
            public bool Client { get; set; }
            // Whether it reads the room's chat: every page, a client whose hello says so (an older one would fail on it)
            public bool Chat { get; set; } = true;
            // When it last asked for the ended game's save file
            public DateTime SaveAskedAt = DateTime.MinValue;
            // An admin watching unseen: not a member of the room, so nobody sees them, they can't chat or act, and they
            // don't keep the room open
            public bool Unseen { get; init; }
            public Channel<object> Work { get; } = Channel.CreateUnbounded<object>();
            // What waits to be sent to it, counted by number and size
            public Outbox Outgoing { get; } = new();
            public CancellationTokenSource Closing { get; } = new();
            // What it may have waiting: its number of messages, and their characters (the host's limits for pages and clients)
            public required (long page, long client) MaxChars { get; init; }
            // Whether the message would leave it more waiting than it may hold
            public bool WouldOverfill(string message) =>
                Outgoing.IsOverfull((Client ? MaxClientOutgoing : MaxOutgoing) - 1, (Client ? MaxChars.client : MaxChars.page) - message.Length);

            // The page's messages and their end one at a time: a close notice is its last message, nothing slips in after it
            // (a room view of the page's own loop did, between the notice and the end)
            private readonly object _sending = new();

            public bool Send(string message)
            {
                lock (_sending) return Outgoing.TryWrite(message);
            }

            public void End(string? last = null)
            {
                lock (_sending)
                {
                    if (last != null) Outgoing.TryWrite(last);
                    Outgoing.Complete();
                }
            }
        }

        // A client's command for the match (the protocol's JSON), checked on the client's loop
        private sealed record ClientCommand(string Text);

        /// <summary>
        /// Why a hello was refused, and for a guest who hosts a game already its code (the page and the client then ask
        /// whether to close it or go back to it)
        /// </summary>
        private sealed record Refusal(string Message, string? Hosting = null)
        {
            public static implicit operator Refusal?(string? message) => message == null ? null : new Refusal(message);
        }

        // The longest move message a client may send: a real one has a few hundred characters (an offer with every resource on
        // both sides about 300). A longer one isn't read, since reading crafted YAML takes time that grows with its length
        // (about 5 ms at this length, 2 s at the 64 KB a message may have)
        internal const int MaxClientMoveLength = 1024;

        // What a page may cost: answers waiting to be sent (a client's are events, which come in bursts), pages of one
        // member, and its messages (a burst, then so many a second); a page that floods the server is closed. What waits is
        // also limited by its size (MaxQueuedChars)
        private const int MaxOutgoing = 256, MaxClientOutgoing = 4096, MaxPagesPerMember = 3, MessageBurst = 60;

        /// <summary>
        /// The characters a page may have waiting to be sent, and a client (whose match events and snapshots come without
        /// waiting for it): with the connections' cap (MaxConnections) at most about 1 GB in all, where a page that never
        /// reads and asks for a save every few seconds held about 200 MB (a client 3 GB) by number alone. A save of a long
        /// game has about 0.8 million, a client's snapshot less
        /// </summary>
        public const long MaxQueuedChars = 2_000_000, MaxClientQueuedChars = 8_000_000;
        private const double MessagesPerSecond = 20;

        private sealed class Entry(Room room, IPAddress? creator, DateTime created)
        {
            public Room Room { get; } = room;
            // The address that opened the room, for the limit per address (null for a Discord activity's room)
            public IPAddress? Creator { get; } = creator;
            public DateTime Created { get; } = created;
            // The game, while one runs
            public Match? Match;
            // One command of the room at a time, so a start and a way back to the lobby can't cross
            public readonly SemaphoreSlim Gate = new(1, 1);
            public readonly List<Page> Pages = [];
            // The Discord activity instances whose users come here: the one that opened the room, and those launched by its link
            public readonly List<string> Instances = [];
            // What its members say, the recent lines in memory for newcomers
            public readonly RoomChat Chat = new();
            // The ended game's save file, made once for everyone who asks
            public (Match match, Task<string> text)? EndSave;
            // The decision clock (on the timer's thread only): since when the game waits on each seat (and at which position),
            // the seats whose clock ran out, those the match finishes the turn of (Match.FinishTurn), and their game
            public readonly Dictionary<int, (DateTime since, int version)> Deciding = [];
            public readonly HashSet<int> OutOfTime = [];
            public readonly HashSet<int> Finishing = [];
            public Match? ClockMatch;
            // Whether the room paused its game's bots for want of players, and when it last let them play again (after an
            // agent failed, at most every few seconds)
            public bool PausedForPlayers;
            public DateTime ResumedAt;
            // The game's record in the match log while it runs, and the record's version and time when it was last saved
            public string? MatchId;
            public int SavedVersion = -1;
            public DateTime SavedAt;
        }

        // Tells a page's loop to look at the room again
        private sealed class Changed
        {
            public static readonly Changed Signal = new();
        }

        // An event of a game, with the game it came from: a page may still get events of the last one
        private sealed record FromMatch(Match Match, MatchEvent Event);

        private const int MaxQueuedMessages = 10_000, MaxHelloBytes = 16 * 1024, MaxMessageBytes = 64 * 1024;
        private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10), ViewPoll = TimeSpan.FromMilliseconds(20);
        private static readonly byte[] Online = [80, 220, 120, 255];
        // The room's own session, which changes the seats of its match
        private static readonly SessionInfo RoomSession = new("room", "Room", Role.Admin, null);

        private readonly ServerConfig _server;
        private readonly RoomsConfig _config;
        // The bot searches of all rooms at once (RoomsConfig.MaxSearches)
        private readonly SearchGate _searches;
        private readonly RoomRules _rules;
        private readonly LoginThrottle _throttle;
        private readonly DiscordAuth? _discord;
        private readonly object _lock = new();
        private readonly Dictionary<string, Entry> _rooms = [];
        private readonly Dictionary<string, Entry> _instances = [];
        // The open connections per address (an IPv6 address with its /64), the activity's pages apart
        private readonly Dictionary<IPAddress, int> _connections = [];
        private readonly Func<SeatKind[], (uint seed, bool centerDesert), Match> _newMatch;
        private readonly Timer _timer;
        private int _ticking, _pending, _sessions;
        // The bots' search trees take gigabytes during a game, which the server GC keeps once the games are gone: when a game
        // went and none runs any more, the memory goes back to the system (at most so often)
        private readonly Action _trim;
        private readonly TimeSpan _trimInterval;
        private bool _trimDue;
        private DateTime _trimmed = DateTime.MinValue;
        // Counts the admins' changes of the settings (bot levels, pause), which every lobby view shows
        private int _settings;
        private bool _disposed;
        // Saves the server's configuration, where the admins' settings are kept
        private readonly Action? _save;
        // The record of the games for the admins (null without a folder), how often a running game is saved to it, and when
        // its player data was last pruned
        private readonly MatchLog? _log;
        private readonly TimeSpan _checkpoint;
        // The characters a page and a client may have waiting to be sent
        private readonly (long page, long client) _maxChars;
        private DateTime _pruned;
        // The public games' list as last made, and when: anyone may ask for it, so it is made at most so often
        private readonly TimeSpan _publicCache;
        private (string json, DateTime at)? _publicList;

        internal RoomHost(ServerConfig server, LoginThrottle throttle, RoomHostOptions? options, Action? save = null, string? matchLog = null)
        {
            _server = server;
            _config = server.Rooms ?? throw new ArgumentException("The server has no rooms configured.", nameof(server));
            _searches = new SearchGate(Math.Max(1, _config.MaxSearches), Math.Max(1, _config.MaxHardSearches));
            if (!Room.BotLevels.Contains(_config.DefaultBots)) throw new ArgumentException($"{_config.DefaultBots} is no bot a room can have.", nameof(server));
            if (_config.BotLevels is not { Length: > 0 } levels || levels.Any(l => !Room.BotLevels.Contains(l)))
                throw new ArgumentException("BotLevels needs at least one bot a room can have, and no others.", nameof(server));
            _save = save;
            _rules = options?.Rules ?? RoomRules.Default;
            _throttle = throttle;
            if (_config.Discord is DiscordConfig discord)
            {
                if (discord.ClientId.Length == 0 || discord.ClientSecret.Length == 0 || discord.BotToken.Length == 0)
                    throw new ArgumentException("Discord needs the app's ID, its secret and its bot's token.", nameof(server));
                _discord = new DiscordAuth(discord, options?.DiscordHandler != null ? new HttpClient(options.DiscordHandler) : new HttpClient());
            }
            _newMatch = options?.NewMatch is Func<SeatKind[], Match> make ? (seats, _) => make(seats) : NewMatch;
            _checkpoint = options?.CheckpointInterval ?? TimeSpan.FromSeconds(30);
            _maxChars = options?.MaxQueuedChars ?? (MaxQueuedChars, MaxClientQueuedChars);
            _publicCache = options?.PublicListCache ?? TimeSpan.FromSeconds(2);
            _trim = options?.Trim ?? (() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
            _trimInterval = options?.TrimInterval ?? TimeSpan.FromMinutes(5);
            if ((options?.MatchLogDirectory ?? matchLog) is string folder)
            {
                _log = new MatchLog(folder, TimeSpan.FromDays(_config.PlayerDataDays));
                _log.Prune(DateTime.UtcNow);
                _pruned = DateTime.UtcNow;
            }
            TimeSpan tick = options?.TickInterval ?? TimeSpan.FromSeconds(1);
            _timer = new Timer(_ => Tick(), null, tick, tick);
        }

        /// <summary>
        /// The origin of the Discord activity's pages, if the server has Discord
        /// </summary>
        public string? DiscordOrigin => _config.Discord?.Origin;

        /// <summary>
        /// The Discord app's ID, which the activity's page needs to start the SDK (public)
        /// </summary>
        public string? DiscordClientId => _config.Discord?.ClientId;

        /// <summary>
        /// Whether the admins paused new games (maintenance mode), for the page to say so before anyone tries
        /// </summary>
        public bool Paused => _config.Paused;

        /// <summary>
        /// Trades the code a page got from Discord for the user's token, which the page then signs in with
        /// </summary>
        internal Task<string?> ExchangeCodeAsync(string code, CancellationToken cancellation) =>
            _discord?.ExchangeCodeAsync(code, cancellation) ?? Task.FromResult<string?>(null);

        internal int Count
        {
            get { lock (_lock) return _rooms.Count; }
        }

        internal Match? MatchOf(string code)
        {
            lock (_lock) return _rooms.TryGetValue(code, out Entry? entry) ? entry.Match : null;
        }

        /// <summary>
        /// A room's match: the room's classic map (its seed and desert) with trading between players, as a new game in the client
        /// </summary>
        private static Match NewMatch(SeatKind[] seats, (uint seed, bool centerDesert) map)
        {
            GameState state = new GameState(MapGenerator.GenerateSeededClassic(map.seed, map.centerDesert), Room.SeatCount);
            state.Settings.FreeTrade = true;
            return new Match(state, seats);
        }

        public string Link(HttpRequest request, string code) => $"{(_config.PublicUrl ?? $"{request.Scheme}://{request.Host}").TrimEnd('/')}/{code}";

        #region Connections
        /// <summary>
        /// A page's connection to /room (the server checked its origin and host before), or a client's (one without an Origin,
        /// the C# client: a guest as a browser's, with the match's own events for its game). The activity's pages all come from
        /// Discord's proxy, so they don't count against an address: Discord signs each of them in.
        /// </summary>
        internal async Task HandleAsync(HttpContext context, bool fromDiscord, bool client = false)
        {
            IPAddress address = LoginThrottle.Key(context.Connection.RemoteIpAddress ?? IPAddress.None);
            if (Interlocked.Increment(ref _pending) > _server.MaxConnections)
            {
                Interlocked.Decrement(ref _pending);
                context.Response.StatusCode = 503;
                return;
            }
            bool counted = false;
            try
            {
                if (!fromDiscord)
                {
                    lock (_lock)
                    {
                        int open = _connections.GetValueOrDefault(address);
                        if (open >= _config.MaxConnectionsPerAddress)
                        {
                            context.Response.StatusCode = 503;
                            return;
                        }
                        _connections[address] = open + 1;
                        counted = true;
                    }
                }
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                await ServeAsync(context, socket, address, fromDiscord, client);
            }
            finally
            {
                if (counted)
                    lock (_lock)
                        if (--_connections[address] == 0) _connections.Remove(address);
                Interlocked.Decrement(ref _pending);
            }
        }

        [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
        internal static partial Regex GuestSecret();

        private async Task ServeAsync(HttpContext context, WebSocket socket, IPAddress address, bool fromDiscord, bool client)
        {
            string? text;
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                timeout.CancelAfter(HelloTimeout);
                try
                {
                    text = await SimulationServer.ReceiveAsync(socket, timeout.Token, MaxHelloBytes);
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                {
                    return;
                }
            }
            if (text == null) return;

            JsonObject? hello = Parse(text);
            // A client reads the match's own events, which one of another protocol version would read wrongly (a hello
            // without a version is of version 0)
            if (client && hello != null)
            {
                int version = hello["version"] is JsonValue value && value.TryGetValue(out int number) ? number : 0;
                if (Protocol.VersionMismatch(version, otherIsServer: false) is string mismatch)
                {
                    await SimulationServer.RefuseAsync(socket, mismatch);
                    return;
                }
            }
            (Entry? entry, RoomMember? member, Page? page, Refusal? refusal) = await AdmitAsync(hello, address, fromDiscord, context.RequestAborted);
            if (entry == null || member == null || page == null)
            {
                await SimulationServer.RefuseAsync(socket, refusal?.Message ?? "Invalid hello.", refusal?.Hosting is string hosting ? new() { ["hosting"] = hosting } : null);
                return;
            }
            page.Client = client;
            page.Chat = !client || hello?["chat"] is JsonValue reads && reads.TryGetValue(out bool yes) && yes;

            string link = Link(context.Request, entry.Room.Code);
            Post(page, new JsonObject { ["type"] = "joined", ["code"] = entry.Room.Code, ["member"] = member.Id, ["link"] = link }.ToJsonString());
            // The chat's recent lines, for someone who comes in now
            if (page.Chat && entry.Chat.Recent is { Count: > 0 } recent) Post(page, ChatLine.Message(recent, backlog: true));
            Task viewing = Task.Run(() => client ? FollowAsClientAsync(entry, page, link) : ViewAsync(entry, page, link));
            Task sending = SimulationServer.SendLoopAsync(socket, page.Outgoing, page.Closing, waitForPeer: true);
            double allowance = MessageBurst;
            DateTime last = DateTime.UtcNow;
            try
            {
                while (!page.Closing.IsCancellationRequested)
                {
                    string? message = await SimulationServer.ReceiveAsync(socket, page.Closing.Token, MaxMessageBytes);
                    if (message == null) break;
                    // After the server's close the page's last words are read, not acted on
                    if (socket.State != WebSocketState.Open) continue;
                    // A burst, then so many messages a second: a page sends a click now and then and its word for each view
                    DateTime now = DateTime.UtcNow;
                    allowance = Math.Min(MessageBurst, allowance + (now - last).TotalSeconds * MessagesPerSecond);
                    last = now;
                    if (--allowance < 0)
                    {
                        page.Send(Protocol.Serialize(new ClosedEvent("Too many messages.")));
                        break;
                    }
                    // Only moves, the room's commands, chat lines and the word that a view was taken; from a client the room's commands, chat lines and
                    // the match's moves, none longer than a real one. A client's other commands for the match aren't read at
                    // all (none of the protocol's larger texts, a position or an edit, is parsed from the internet). Anything
                    // else is refused without closing
                    JsonObject? json = Parse(message);
                    string? kind = Text(json?["type"]);
                    if (kind == "room") page.Work.Writer.TryWrite(json!);
                    else if (kind == "chat") Say(entry, member, page, json!);
                    else if (kind == "save") _ = SendSaveAsync(entry, page);
                    else if (client && kind == nameof(PlayMove) && message.Length <= MaxClientMoveLength) page.Work.Writer.TryWrite(new ClientCommand(message));
                    else if (client && kind == nameof(PlayMove)) Post(page, Error("Invalid message."));
                    else if (client && kind != null && char.IsUpper(kind[0])) Post(page, Error("Only moves of your seat."));
                    else if (!client && kind == "seen") page.Work.Writer.TryWrite(SimulationServer.Seen.Signal);
                    else if (!client && kind == "move") page.Work.Writer.TryWrite(json!);
                    else Post(page, Error("Invalid message."));
                    if (page.Work.Reader.Count > MaxQueuedMessages) page.Closing.Cancel();
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // The connection broke or was closed
            }
            finally
            {
                lock (_lock) entry.Pages.Remove(page);
                page.Work.Writer.TryComplete();
                await viewing;
                page.End();
                await sending;
                if (!page.Unseen) entry.Room.Disconnected(member, DateTime.UtcNow);
                Signal(entry);
            }
        }

        /// <summary>
        /// The room and member a hello asks for: a new room, a room by its code, or the room of a Discord activity
        /// instance. The member is connected and the page registered in one step with the lookup, so a room can't close
        /// between them.
        /// </summary>
        private async Task<(Entry?, RoomMember?, Page?, Refusal?)> AdmitAsync(JsonObject? hello, IPAddress address, bool fromDiscord, CancellationToken cancellation)
        {
            if (hello == null || Text(hello["type"]) != "hello") return (null, null, null, "Invalid hello.");
            DateTime now = DateTime.UtcNow;

            // Discord vouches for its users, who all come from its proxy's few addresses: no lockout by address there
            if (hello["discord"] is JsonObject discord)
            {
                if (_discord == null) return (null, null, null, "This server has no Discord activity.");
                if (Text(discord["accessToken"]) is not string token || Text(discord["instanceId"]) is not string instance) return (null, null, null, "Invalid hello.");
                DiscordUser? user = await _discord.GetUserAsync(token, cancellation);
                if (user == null) return (null, null, null, "Discord didn't confirm who you are.");
                if (!await _discord.IsInInstanceAsync(instance, user.Id, cancellation)) return (null, null, null, "Discord doesn't list you in this activity.");
                // The game a link launched the activity for (its custom_id), if the page passes one on
                string? linked = RoomCodes.Normalize(Text(discord["room"]));
                lock (_lock)
                {
                    if (_instances.TryGetValue(instance, out Entry? entry)) return JoinLocked(entry, $"discord:{user.Id}", user.Name, now);
                    // A new instance launched by a game's link comes to that game while it is open. Bound to it only once
                    // someone got in, so a refusal (a locked game) leaves the instance free for a game of its own
                    if (linked != null && _rooms.TryGetValue(linked, out Entry? open))
                    {
                        (Entry? joined, RoomMember? member, Page? page, string? refusal) = JoinLocked(open, $"discord:{user.Id}", user.Name, now);
                        if (joined != null)
                        {
                            _instances[instance] = open;
                            open.Instances.Add(instance);
                        }
                        return (joined, member, page, refusal);
                    }
                    if (_config.Paused) return (null, null, null, PausedRefusal);
                    if (CreateLocked(instance, null, now) is not Entry created) return (null, null, null, FullRefusal);
                    return JoinLocked(created, $"discord:{user.Id}", user.Name, now);
                }
            }

            // Inside the activity everyone signs in through Discord: no guests there, whose wrong codes would lock out the
            // proxy's address for every user of the activity
            if (fromDiscord) return (null, null, null, "Inside Discord, everyone signs in through Discord.");
            if (_throttle.LockedFor(address) is TimeSpan wait)
                return (null, null, null, $"Too many failed logins from this address; try again in {Math.Ceiling(wait.TotalSeconds)} s.");
            // An admin's watch link: its ticket once, for its room, within its minute; a wrong one counts as a failed login
            if (Text(hello["ticket"]) is string ticket)
            {
                lock (_lock)
                {
                    if (_tickets.Remove(ticket, out (string code, DateTime until) issued) && issued.until > now && _rooms.TryGetValue(issued.code, out Entry? watched))
                    {
                        RoomMember unseen = new() { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Identity = "admin:unseen", Name = "Admin" };
                        Page page = new() { Member = unseen, Unseen = true, MaxChars = _maxChars };
                        watched.Pages.Add(page);
                        return (watched, unseen, page, null);
                    }
                }
                _throttle.Failed(address);
                await Task.Delay(250, CancellationToken.None);
                return (null, null, null, "This watch link was used or has expired. Open a new one from the admin page.");
            }
            if (Text(hello["secret"]) is not string secret || !GuestSecret().IsMatch(secret)) return (null, null, null, "Invalid hello.");
            string identity = $"guest:{ServerConfig.HashToken(secret)}";
            string name = Text(hello["name"]) ?? "";
            // A watch link: a newcomer watches instead of taking a free seat
            bool watch = hello["watch"] is JsonValue watching && watching.TryGetValue(out bool watches) && watches;
            if (hello["create"] is JsonValue create && create.TryGetValue(out bool yes) && yes)
            {
                if (_config.Paused) return (null, null, null, PausedRefusal);
                // The map chosen before (its seed and desert), or a random seed
                (uint seed, bool centerDesert)? map = null;
                if (hello["map"] is JsonNode chosen)
                {
                    if (ParseMap(chosen) is not (uint, bool) parsed) return (null, null, null, SeedRefusal);
                    map = parsed;
                }
                // One game per guest: who hosts one already is asked whether to close it or go back to it, and closes it by
                // naming its code in the hello ("replace"). An admin's game the guest came to host doesn't count
                Entry? replaced = null;
                lock (_lock)
                {
                    if (_rooms.Values.FirstOrDefault(r => !r.Room.AdminMade && r.Room.IsHostedBy(identity)) is Entry hosted)
                    {
                        if (RoomCodes.Normalize(Text(hello["replace"])) != hosted.Room.Code)
                            return (null, null, null, new Refusal($"You already host game {hosted.Room.Code}. Go back to it, or close it to open a new one.", hosted.Room.Code));
                        replaced = hosted;
                    }
                }
                if (replaced != null) Close(replaced, "The host closed this game to open a new one.");
                lock (_lock)
                {
                    int mine = _rooms.Values.Count(r => address.Equals(r.Creator));
                    if (mine >= _config.MaxRoomsPerAddress) return (null, null, null, $"You have {mine} games open already.");
                    if (CreateLocked(null, address, now, map) is not Entry created) return (null, null, null, FullRefusal);
                    return JoinLocked(created, identity, name, now);
                }
            }
            if (Text(hello["room"]) is not string typed) return (null, null, null, "Invalid hello.");
            if (RoomCodes.Normalize(typed) is not string code) return (null, null, null, "That isn't a game code.");
            Entry? room;
            lock (_lock) _rooms.TryGetValue(code, out room);
            if (room == null)
            {
                // As a wrong token: a pause, and the address locked out after too many
                _throttle.Failed(address);
                await Task.Delay(250, CancellationToken.None);
                return (null, null, null, "There is no game with this code.");
            }
            lock (_lock)
            {
                // The room may have closed meanwhile
                if (!_rooms.ContainsKey(code)) return (null, null, null, "There is no game with this code.");
                return JoinLocked(room, identity, name, now, watch);
            }
        }

        private const string FullRefusal = "All tables are taken right now. Try again in a while.";
        // The admins paused new games (maintenance mode), usually because the machine is needed for other work
        private const string PausedRefusal = "Maintenance mode: new games are paused for now. Please try again later.";

        private const string SeedRefusal = "A map's seed is a whole number from 0 to 4294967295.";

        /// <summary>
        /// A map as a page sends it ({"seed": 2026, "centerDesert": true}): the seed a whole number up to 2^32 - 1, the desert
        /// in the center or not (not if left out); null for anything else
        /// </summary>
        internal static (uint seed, bool centerDesert)? ParseMap(JsonNode? map)
        {
            if (map is not JsonObject body || body["seed"] is not JsonValue value || value.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
            if (!value.TryGetValue(out long seed) || seed < 0 || seed > uint.MaxValue) return null;
            bool centerDesert = false;
            if (body["centerDesert"] is JsonNode desert && (desert is not JsonValue flag || !flag.TryGetValue(out centerDesert))) return null;
            return ((uint)seed, centerDesert);
        }

        private Entry? CreateLocked(string? instance, IPAddress? creator, DateTime now, (uint seed, bool centerDesert)? map = null, AdminGame? admin = null)
        {
            if (_disposed || _rooms.Count >= _config.MaxRooms) return null;
            string code;
            do code = RoomCodes.New(); while (_rooms.ContainsKey(code));
            Room room = admin is AdminGame made
                ? new Room(code, null, made.Bots, _rules, now, made.Map, admin: true, isPublic: made.Public, decisionSeconds: made.DecisionSeconds)
                : new Room(code, instance, Allowed(_config.DefaultBots), _rules, now, map);
            Entry entry = new(room, creator, now);
            _rooms[code] = entry;
            if (instance != null)
            {
                _instances[instance] = entry;
                entry.Instances.Add(instance);
            }
            return entry;
        }

        private (Entry?, RoomMember?, Page?, string?) JoinLocked(Entry entry, string identity, string name, DateTime now, bool watch = false)
        {
            (RoomMember? member, string? refusal) = entry.Room.Join(identity, name, now, watch);
            if (member == null) return (null, null, null, refusal);
            if (member.Connections >= MaxPagesPerMember) return (null, null, null, "You have this game open in too many tabs.");
            entry.Room.Connected(member);
            entry.Room.Touch(now);
            Page page = new() { Member = member, MaxChars = _maxChars };
            entry.Pages.Add(page);
            SignalLocked(entry);
            return (entry, member, page, null);
        }

        // A member's chat message, to everyone in the room (the sender too), or the reason it was refused to the sender only.
        // Never written anywhere: the room keeps its recent lines in memory
        private void Say(Entry entry, RoomMember member, Page page, JsonObject message)
        {
            if (page.Unseen)
            {
                Post(page, Error("You watch unseen, so you can't chat."));
                return;
            }
            (ChatLine? line, string? refusal) = entry.Chat.Say(member.Id, member.Name, member.Seat, Text(message["text"]), DateTime.UtcNow);
            if (line == null)
            {
                Post(page, Error(refusal!));
                return;
            }
            entry.Room.Touch(DateTime.UtcNow);
            BroadcastChat(entry, ChatLine.Message([line]));
        }

        // The game's save file for a member, once the game has ended (before, it would show the others' hands and the cards
        // to come): the position and every move, as the C# client loads it. Made once per game, and asked for at most every
        // few seconds per page
        private async Task SendSaveAsync(Entry entry, Page page)
        {
            DateTime now = DateTime.UtcNow;
            Task<string>? making = null;
            lock (_lock)
            {
                if (entry.Match is Match match && match.HasEnded)
                {
                    if (entry.EndSave is not (Match saved, Task<string> text) || saved != match)
                    {
                        Match ended = match;
                        text = Task.Run(() => MatchLog.SaveTextOf(ended.Snapshot()));
                        entry.EndSave = (match, text);
                    }
                    making = text;
                }
            }
            if (making == null)
            {
                Post(page, Error("A game can be saved once it has ended."));
                return;
            }
            if (now - page.SaveAskedAt < SaveInterval)
            {
                Post(page, Error("Wait a moment before saving again."));
                return;
            }
            page.SaveAskedAt = now;
            try
            {
                string text = await making;
                Post(page, new JsonObject { ["type"] = "save", ["name"] = $"lanzenbrecher-{entry.Room.Code}-{now:yyyyMMdd-HHmm}.yaml", ["text"] = text }.ToJsonString());
            }
            catch (Exception e)
            {
                Console.WriteLine($"Room {entry.Room.Code}: the save file couldn't be made: {e.Message}");
                // The next ask makes it anew
                lock (_lock)
                    if (entry.EndSave is (Match, Task<string> failed) && failed == making) entry.EndSave = null;
                Post(page, Error("The game couldn't be saved. Try again in a moment."));
            }
        }

        private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(5);

        private void BroadcastChat(Entry entry, string message)
        {
            List<Page> pages;
            lock (_lock) pages = [.. entry.Pages.Where(p => p.Chat)];
            foreach (Page page in pages) Post(page, message);
        }

        /// <summary>
        /// An admin's announcement to every room, as the server's line in its chat (checked with RoomChat.CheckAnnouncement
        /// before). How many rooms got it
        /// </summary>
        public int Announce(string text)
        {
            List<Entry> entries;
            lock (_lock) entries = [.. _rooms.Values];
            DateTime now = DateTime.UtcNow;
            foreach (Entry entry in entries) BroadcastChat(entry, ChatLine.Message([entry.Chat.Announce(text, now)]));
            return entries.Count;
        }

        private void Signal(Entry entry)
        {
            lock (_lock) SignalLocked(entry);
        }

        private static void SignalLocked(Entry entry)
        {
            foreach (Page page in entry.Pages) page.Work.Writer.TryWrite(Changed.Signal);
        }
        #endregion

        #region Views
        /// <summary>
        /// The members' names by seat (null for a seat without one), for the seats' panels and the end screen
        /// </summary>
        private static string?[] SeatNames(Room room)
        {
            string?[] names = new string?[Room.SeatCount];
            foreach (RoomMember member in room.Members)
                if (member.Seat is int seat) names[seat] = member.Name;
            return names;
        }

        /// <summary>
        /// A page follows a game of its room: as a session of its own (the player of its member's seat, or a watcher of
        /// nobody's seat, who gets only what the table shows everyone, as the page's watchers always saw it), whose events
        /// come to the page's queue, the first of them the welcome and the position as the session sees it
        /// </summary>
        private (SessionInfo session, Action<MatchEvent, string?> listener) Follow(Page page, Match match)
        {
            RoomMember member = page.Member;
            int? seat = member.Seat;
            SessionInfo following = new($"{member.Id}-{Interlocked.Increment(ref _sessions)}", member.Name, seat != null ? Role.Player : Role.Spectator,
                seat ?? Common.BeliefTracker.Public);
            // One delegate, so the page can unsubscribe the very one it subscribed
            Action<MatchEvent, string?> listener = (e, to) =>
            {
                if (!Match.IsFor(to, following)) return;
                page.Work.Writer.TryWrite(new FromMatch(match, e));
                if (page.Work.Reader.Count > MaxQueuedMessages) page.Closing.Cancel();
            };
            match.Subscribe(following, listener, snapshot =>
            {
                page.Work.Writer.TryWrite(new FromMatch(match, new WelcomeEvent(following)));
                page.Work.Writer.TryWrite(new FromMatch(match, snapshot));
            });
            return (following, listener);
        }

        /// <summary>
        /// A client's loop (the C# client): the room's view whenever the room changed and, during a game, the match's own events
        /// as its session gets them (as on /match), each as it comes. Its moves go to the match as its session's, which checks
        /// them as any player's; the match's other commands were refused unread on the connection's loop
        /// </summary>
        private async Task FollowAsClientAsync(Entry entry, Page page, string link)
        {
            Room room = entry.Room;
            RoomMember member = page.Member;
            Match? followed = null;
            Action<MatchEvent, string?>? listener = null;
            SessionInfo? session = null;
            int sentRoom = -1, sentSettings = -1;
            try
            {
                while (true)
                {
                    // The client follows the room's current game: a new one after the lobby, none in it
                    Match? current;
                    lock (_lock) current = entry.Match;
                    if (current != followed)
                    {
                        if (followed != null && listener != null) followed.Published -= listener;
                        followed = current;
                        session = null;
                        listener = null;
                        if (current != null) (session, listener) = Follow(page, current);
                    }
                    int version = room.Version, settings = Volatile.Read(ref _settings);
                    if (version != sentRoom || settings != sentSettings)
                    {
                        Post(page, new JsonObject { ["type"] = "room", ["room"] = RoomView(entry, member, link) }.ToJsonString());
                        sentRoom = version;
                        sentSettings = settings;
                    }
                    if (!await page.Work.Reader.WaitToReadAsync(page.Closing.Token)) break;

                    while (page.Work.Reader.TryRead(out object? item))
                    {
                        switch (item)
                        {
                            case FromMatch from when from.Match == followed:
                                Post(page, Protocol.Serialize(from.Event));
                                break;
                            case ClientCommand command:
                                Command? parsed = null;
                                try
                                {
                                    parsed = Protocol.DeserializeCommand(command.Text);
                                }
                                catch (Exception)
                                {
                                    // A message from the network that doesn't read as a command (its JSON, or the YAML of its move)
                                }
                                if (parsed is not PlayMove move) Post(page, Error(parsed == null ? "Invalid message." : "Only moves of your seat."));
                                else if (followed == null || session?.Role != Role.Player) Post(page, Error("You have no seat in a game now."));
                                else followed.Handle(session, move);
                                break;
                            case JsonObject message:
                                if (Command(entry, member, message) is string error) Post(page, Error(error));
                                break;
                            // A change of the room, or an event of an earlier game: the loop looks again
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The client left
            }
            catch (Exception e)
            {
                Console.WriteLine($"Room {room.Code}: a client's loop failed: {e}");
                page.Send(Protocol.Serialize(new ErrorEvent("Something went wrong with this connection. Connect again to come back.")));
                page.Closing.Cancel();
            }
            finally
            {
                if (followed != null && listener != null) followed.Published -= listener;
            }
        }

        /// <summary>
        /// A page's loop: the room's view whenever the room changed and, during a game, the game's view after its events, each
        /// only once the page has taken the last one (as for /web). The page's moves and commands come in between, on this thread,
        /// where the page's copy of the game lives
        /// </summary>
        private async Task ViewAsync(Entry entry, Page page, string link)
        {
            Room room = entry.Room;
            RoomMember member = page.Member;
            Match? followed = null;
            Action<MatchEvent, string?>? listener = null;
            SessionInfo? session = null;
            WebViewer? who = null;
            ClientGame? game = null;
            int sentRoom = -1, sentSettings = -1;
            // A view of the room or the game waits for the page's word that it took the last one
            bool changed = false, unseen = false;
            try
            {
                while (true)
                {
                    // The page follows the room's current game: a new one after the lobby, none in it
                    Match? current;
                    lock (_lock) current = entry.Match;
                    if (current != followed)
                    {
                        if (followed != null && listener != null) followed.Published -= listener;
                        followed = current;
                        listener = null;
                        game = null;
                        changed = false;
                        if (current != null)
                        {
                            (session, listener) = Follow(page, current);
                            string?[] names = SeatNames(room);
                            who = session.Role == Role.Player && session.Seat is int s
                                ? new WebViewer(s, HumanSeat: s, Network: $"Game #{room.Code}", NetworkDot: Online, SeatNames: names)
                                : new WebViewer(Common.BeliefTracker.Public, Network: $"Watching game #{room.Code}", NetworkDot: Online, SeatNames: names);
                            game = new ClientGame();
                        }
                    }

                    if (!unseen && page.Outgoing.Count == 0)
                    {
                        int version = room.Version, settings = Volatile.Read(ref _settings);
                        if (version != sentRoom || settings != sentSettings)
                        {
                            page.Send(new JsonObject { ["type"] = "room", ["room"] = RoomView(entry, member, link) }.ToJsonString());
                            sentRoom = version;
                            sentSettings = settings;
                            unseen = true;
                        }
                        else if (changed && game != null && who != null)
                        {
                            page.Send(new JsonObject { ["type"] = "view", ["view"] = WebView.Build(game, who) }.ToJsonString());
                            changed = false;
                            unseen = true;
                        }
                    }
                    if (!unseen && (room.Version != sentRoom || changed && game != null)) await Task.Delay(ViewPoll, page.Closing.Token);
                    else if (!await page.Work.Reader.WaitToReadAsync(page.Closing.Token)) break;

                    while (page.Work.Reader.TryRead(out object? item))
                    {
                        switch (item)
                        {
                            case SimulationServer.Seen:
                                unseen = false;
                                break;
                            case FromMatch { Event: ErrorEvent refusal } from when from.Match == followed:
                                Post(page, Error(refusal.Message));
                                break;
                            case FromMatch from when from.Match == followed && game != null:
                                game.Apply(from.Event);
                                changed |= SimulationServer.ChangesView(from.Event);
                                break;
                            case JsonObject message when Text(message["type"]) == "move":
                                Play(message["move"], followed, session, who, game, page);
                                break;
                            case JsonObject message:
                                if (Command(entry, member, message) is string error) Post(page, Error(error));
                                break;
                            // A change of the room, or an event of an earlier game: the loop looks again
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The page closed
            }
            catch (Exception e)
            {
                Console.WriteLine($"Room {room.Code}: a page's view failed: {e}");
                page.Send(Protocol.Serialize(new ErrorEvent("Something went wrong with this page. Reload it to come back.")));
                page.Closing.Cancel();
            }
            finally
            {
                if (followed != null && listener != null) followed.Published -= listener;
            }
        }

        /// <summary>
        /// A move of the page's seat, if the position allows it now, as the session's move (which the match checks again)
        /// </summary>
        private static void Play(JsonNode? move, Match? match, SessionInfo? session, WebViewer? who, ClientGame? game, Page page)
        {
            Common.Actions.Action? action = null;
            try
            {
                if (move is JsonObject && match != null && game != null && session?.Role == Role.Player && who?.HumanSeat is int seat)
                    action = WebMoves.Find(game.Record.State, seat, move);
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or ArgumentException) { }
            if (action != null) match!.Handle(session!, new PlayMove(action));
            else Post(page, Error("That move isn't possible now."));
        }

        /// <summary>
        /// An answer for the page; a page that leaves too much unread (too many messages, or too many characters) is closed
        /// instead of filling the server's memory, and the message that would take it past that isn't even kept
        /// </summary>
        private static void Post(Page page, string message)
        {
            if (page.WouldOverfill(message))
            {
                page.Closing.Cancel();
                return;
            }
            page.Send(message);
        }

        private static readonly string[] LevelNames = ["easy", "medium", "hard"];

        private static string LevelName(SeatKind bots) => LevelNames[Array.IndexOf(Room.BotLevels, bots)];

        /// <summary>
        /// A command of the room from a member's page: the reason it was refused, or null
        /// </summary>
        private string? Command(Entry entry, RoomMember member, JsonObject message)
        {
            Room room = entry.Room;
            entry.Gate.Wait();
            string? refusal;
            try
            {
                refusal = Text(message["do"]) switch
                {
                "seat" => message["seat"] is JsonValue seat && seat.TryGetValue(out int s) ? room.TakeSeat(member.Id, s) : "Which seat?",
                "watch" => room.Watch(member.Id),
                "bots" => Array.IndexOf(LevelNames, Text(message["level"])) is not (int level and >= 0) ? "There is no such bot."
                    : !_config.BotLevels.Contains(Room.BotLevels[level]) ? "That bot level is switched off right now."
                    : room.SetBots(member.Id, Room.BotLevels[level]),
                "map" => ParseMap(message) is (uint seed, bool desert) ? room.SetMap(member.Id, seed, desert) : SeedRefusal,
                "time" => message["seconds"] is JsonValue time && time.TryGetValue(out int seconds) ? room.SetDecisionTime(member.Id, seconds) : "There is no such decision time.",
                // Anyone keeps a quiet room open (its notice that it closes asks for it)
                "keep" => room.Members.Any(m => m.Id == member.Id) ? null : "You aren't in this game.",
                "public" => message["on"] is JsonValue on && on.TryGetValue(out bool listed) ? room.SetPublic(member.Id, listed) : "Public is on or off.",
                "lock" => room.SetLocked(member.Id, true),
                "unlock" => room.SetLocked(member.Id, false),
                "kick" => Kick(entry, member, Text(message["member"])),
                "start" => Start(entry, member),
                "lobby" => BackToLobby(entry, member),
                _ => "Invalid message.",
                };
            }
            finally
            {
                entry.Gate.Release();
            }
            // Something happened: a quiet room's clock for closing starts over
            if (refusal == null)
            {
                room.Touch(DateTime.UtcNow);
                Signal(entry);
            }
            return refusal;
        }

        private string? Kick(Entry entry, RoomMember host, string? target)
        {
            if (target == null) return "Whom?";
            string? refusal = entry.Room.Kick(host.Id, target);
            if (refusal == null) ClosePages(entry, p => p.Member.Id == target, "The host removed you from this game.");
            return refusal;
        }

        private string? Start(Entry entry, RoomMember member) => _config.Paused ? PausedRefusal : StartGame(entry, entry.Room.Start(member.Id));

        // The game of a start the room allowed: its match made with the seats it gave (or its refusal passed on)
        private string? StartGame(Entry entry, (SeatKind[]? seats, string? refusal) start)
        {
            (SeatKind[]? seats, string? refusal) = start;
            if (seats == null) return refusal;
            // A level an admin switched off just now goes as everywhere else
            seats = [.. seats.Select(s => Room.BotLevels.Contains(s) ? Allowed(s) : s)];
            Match? match = null;
            try
            {
                match = _newMatch(seats, (entry.Room.MapSeed, entry.Room.CenterDesert));
                // The searches of all rooms through one gate, and a tree of its own for each search: the trees grew with
                // every move otherwise, past the server's memory with two Hard games
                match.Start(analysis: false, gate: _searches, reuseTrees: false);
            }
            catch (Exception e)
            {
                // The room goes back to its lobby, where the host may try again. What went wrong goes to the server's log,
                // not to a public page
                match?.Dispose();
                entry.Room.CancelStart();
                Signal(entry);
                Console.WriteLine($"Room {entry.Room.Code}: the game couldn't start: {e.Message}");
                return "The game couldn't start. Try again in a moment.";
            }
            // The room may have closed meanwhile (an admin, the server stopping, nobody left): then the new game goes too
            Match? old = null;
            bool closed;
            string? oldId = null;
            lock (_lock)
            {
                closed = !_rooms.TryGetValue(entry.Room.Code, out Entry? live) || live != entry;
                if (!closed)
                {
                    old = entry.Match;
                    oldId = entry.MatchId;
                    entry.Match = match;
                    entry.MatchId = null;
                }
            }
            if (old != null) Retire(oldId, old, MatchLog.Abandoned);
            old?.Dispose();
            if (!closed)
            {
                BeginRecord(entry, match, seats);
                return null;
            }
            match.Dispose();
            return "This game closed.";
        }

        // The game's record in the match log, from its start: who plays which seat, and its first position
        private void BeginRecord(Entry entry, Match match, SeatKind[] seats)
        {
            if (_log == null) return;
            DateTime now = DateTime.UtcNow;
            Room room = entry.Room;
            List<MatchPlayer> players = [.. room.Members.Where(m => m.Seat != null).Select(m => new MatchPlayer(m.Seat!.Value, m.Name, m.Discord))];
            string id = _log.Begin(now, room.Code, room.InstanceId != null, room.Bots, seats, players, (room.MapSeed, room.CenterDesert));
            _log.Record(id, match.Snapshot(), now, null);
            bool gone;
            lock (_lock)
            {
                // The game may have gone meanwhile (the room closed): then its record ends here, outside the lock (the match
                // log's list asks this host which games run, under its own lock)
                gone = entry.Match != match;
                if (!gone)
                {
                    entry.MatchId = id;
                    entry.SavedVersion = -1;
                    entry.SavedAt = now;
                }
            }
            if (gone) _log.Record(id, match.Snapshot(), now, MatchLog.Abandoned);
        }

        // The last save of a game that goes: its position and how it ended (finished if it reached its end)
        private void Retire(string? id, Match match, string end)
        {
            if (_log == null || id == null) return;
            try
            {
                _log.Record(id, match.Snapshot(), DateTime.UtcNow, end);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Match log: the last save of {id} failed: {e.Message}");
            }
        }

        private string? BackToLobby(Entry entry, RoomMember member)
        {
            Match? match;
            lock (_lock) match = entry.Match;
            if (entry.Room.Phase == RoomPhase.Playing && match == null) return "The game is still starting.";
            string? refusal = entry.Room.BackToLobby(member.Id, match?.HasEnded ?? true);
            if (refusal != null) return refusal;
            string? id;
            lock (_lock)
            {
                entry.Match = null;
                entry.EndSave = null;
                entry.ClockMatch = null;
                id = entry.MatchId;
                entry.MatchId = null;
            }
            if (match != null) Retire(id, match, MatchLog.Abandoned);
            match?.Dispose();
            if (match != null) Volatile.Write(ref _trimDue, true);
            return null;
        }

        private static JsonObject Person(RoomMember m, DateTime now) => new()
        {
            ["member"] = m.Id,
            ["name"] = m.Name,
            ["discord"] = m.Discord,
            ["connected"] = m.Connections > 0,
            // How long the member has been gone (seconds, as of this view): the page counts down to the bot from it
            ["goneFor"] = m.GoneSince is DateTime gone ? Math.Round((now - gone).TotalSeconds, 1) : null,
            // A bot plays the member's seat until they return
            ["botPlays"] = m.BotStandsIn,
        };

        /// <summary>
        /// What a member's page shows of the room: the code and link, the phase, who is host and who the page is, the seats
        /// and the watchers, the bots and whether it is locked
        /// </summary>
        private JsonObject RoomView(Entry entry, RoomMember member, string link)
        {
            Room room = entry.Room;
            DateTime now = DateTime.UtcNow;
            List<RoomMember> members = [.. room.Members];
            JsonArray seats = [];
            for (int seat = 0; seat < Room.SeatCount; seat++) seats.Add(members.Find(m => m.Seat == seat) is RoomMember m ? Person(m, now) : null);
            return new JsonObject
            {
                ["code"] = room.Code,
                ["link"] = link,
                ["phase"] = room.Phase == RoomPhase.Lobby ? "lobby" : "playing",
                ["you"] = member.Id,
                ["host"] = room.HostId,
                ["bots"] = LevelName(room.Bots),
                ["botLevels"] = new JsonArray([.. _config.BotLevels.Select(l => (JsonNode)LevelName(l))]),
                ["paused"] = _config.Paused,
                ["locked"] = room.Locked,
                ["public"] = room.Public,
                ["discord"] = room.InstanceId != null,
                ["map"] = new JsonObject { ["seed"] = room.MapSeed, ["centerDesert"] = room.CenterDesert },
                // The decision time (seconds, 0 for no limit)
                ["decisionTime"] = room.DecisionSeconds,
                // Seconds until a quiet room closes, once it says so
                ["closesIn"] = room.ClosesIn(now) is double left ? Math.Round(left, 1) : null,
                ["seats"] = seats,
                ["watchers"] = new JsonArray([.. members.Where(m => m.Seat == null).Select(m => (JsonNode)Person(m, now))]),
                // An admin watching unseen (not among the members)
                ["unseen"] = members.All(m => m.Id != member.Id),
                // How long a seat waits for its player before a bot takes it: on the game's turn, otherwise (seconds)
                ["graces"] = new JsonObject { ["turn"] = (_rules.TurnGrace < _rules.GameGrace ? _rules.TurnGrace : _rules.GameGrace).TotalSeconds, ["game"] = _rules.GameGrace.TotalSeconds },
            };
        }
        #endregion

        #region Timer and admins
        // The decision time: each seat the game waits on gets the room's decision time (its own moves start it over), and
        // once it runs out the room's bot finishes that player's turn (Match.FinishTurn: it ends the turn, declines an offer
        // and makes only the choices the rules force), after which the seat is the player's again. Only for a player who is
        // there (one who left gets the bot by the graces anyway). finishing: the seats whose turn the match finishes now
        private void DecisionClock(Entry entry, Match match, int[] waiting, SeatKind[] desired, bool[] finishing, DateTime now)
        {
            if (entry.ClockMatch != match)
            {
                entry.ClockMatch = match;
                entry.Deciding.Clear();
                entry.OutOfTime.Clear();
                entry.Finishing.Clear();
            }
            (int version, int mover) = match.LastMove();
            // A seat whose turn the bot finished starts over with a clock of its own, also if the game waits on it again
            // already (a discard after the next player's seven): the clock that ran out is spent
            foreach (int seat in entry.Finishing.Where(s => !finishing[s]).ToList())
            {
                entry.Finishing.Remove(seat);
                entry.Deciding.Remove(seat);
                entry.OutOfTime.Remove(seat);
            }
            foreach (int seat in entry.Deciding.Keys.Where(s => !waiting.Contains(s)).ToList())
            {
                entry.Deciding.Remove(seat);
                entry.OutOfTime.Remove(seat);
            }
            TimeSpan limit = entry.Room.DecisionSeconds * _rules.DecisionUnit;
            foreach (int seat in waiting)
            {
                // A seat's clock starts when the game begins to wait on it and again with each of its own moves (another
                // seat's move, an answer to a trade or a discard, doesn't give it more time)
                if (!entry.Deciding.TryGetValue(seat, out var clock) || clock.version != version && mover == seat)
                {
                    entry.Deciding[seat] = clock = (now, version);
                    entry.OutOfTime.Remove(seat);
                }
                if (limit > TimeSpan.Zero && desired[seat] == SeatKind.Human && now - clock.since > limit) entry.OutOfTime.Add(seat);
            }
        }

        // Whether a game's bots wait for its players: none of those who play a seat has a page open (watchers alone don't
        // count), in a room a player opened (an admin's plays with bots only as well, as does a game of bots only)
        private static bool WaitsForPlayers(Entry entry) => !entry.Room.AdminMade && entry.Room.PlayersAway;

        // The bots play only while someone who plays a seat is there: otherwise the game pauses until one comes back, so a
        // game left to its bots (with a watcher keeping the room open) costs nothing. A game an agent's failure paused goes
        // on again with a new agent, every few seconds at most
        private void KeepPlayersPace(Entry entry, Match match, DateTime now)
        {
            if (match.HasEnded) return;
            bool wait = WaitsForPlayers(entry), paused = match.Playback.Paused;
            if (wait && !paused)
            {
                entry.PausedForPlayers = true;
                match.Handle(RoomSession, new SetPlayback(match.Playback with { Paused = true }));
            }
            else if (!wait && paused)
            {
                // At once after the room's own pause, after an agent's failure (the match paused itself) not too often
                if (!entry.PausedForPlayers && now - entry.ResumedAt < ResumeInterval) return;
                entry.PausedForPlayers = false;
                entry.ResumedAt = now;
                match.Handle(RoomSession, new SetPlayback(match.Playback with { Paused = false }));
            }
        }

        private static readonly TimeSpan ResumeInterval = TimeSpan.FromSeconds(10);

        // A running game's save in the match log, once the checkpoint's time has passed and it changed since the last
        private void Checkpoint(Entry entry, DateTime now)
        {
            if (_log == null) return;
            Match? match;
            string? id;
            lock (_lock)
            {
                (match, id) = (entry.Match, entry.MatchId);
                // A game that has ended is saved at once, a running one every checkpoint's time
                if (match == null || id == null || now - entry.SavedAt < _checkpoint && !match.HasEnded) return;
                if (match.Record.Version == entry.SavedVersion) return;
                entry.SavedVersion = match.Record.Version;
                entry.SavedAt = now;
            }
            _log.Record(id, match.Snapshot(), now, null);
        }

        /// <summary>
        /// Lets members go who are gone, gives each game the seats its room asks for (a bot for a player gone too long, the
        /// player again once back), and closes rooms nobody has been in for the idle time
        /// </summary>
        private void Tick()
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                DateTime now = DateTime.UtcNow;
                List<Entry> entries;
                lock (_lock) entries = [.. _rooms.Values];
                foreach (Entry entry in entries)
                {
                    try
                    {
                        int version = entry.Room.Version;
                        bool changed = entry.Room.Tick(now);
                        Match? match;
                        lock (_lock) match = entry.Match;
                        if (match != null && entry.Room.Phase == RoomPhase.Playing)
                        {
                            // The seats the game waits on get a bot sooner (the turn's grace): every seat that may act, also
                            // several at once (the discards after a seven)
                            int[] waiting = match.WaitingOn;
                            SeatKind[] desired = entry.Room.DesiredSeats(now, waiting), seats = match.Seats;
                            bool[] finishing = match.OutOfTimeSeats;
                            DecisionClock(entry, match, waiting, desired, finishing, now);
                            for (int seat = 0; seat < seats.Length; seat++)
                            {
                                // A player who left gets the room's bot for good (also in the middle of a turn out of time)
                                if (desired[seat] != SeatKind.Human)
                                {
                                    if (desired[seat] != seats[seat] || finishing[seat]) match.Handle(RoomSession, new SetSeat(seat, desired[seat]));
                                }
                                // A player out of time: the bot finishes the turn, and the match gives the seat back
                                else if (finishing[seat]) continue;
                                else if (seats[seat] != SeatKind.Human) match.Handle(RoomSession, new SetSeat(seat, SeatKind.Human));
                                else if (entry.OutOfTime.Contains(seat) && match.FinishTurn(seat, entry.Room.Bots)) entry.Finishing.Add(seat);
                            }
                            KeepPlayersPace(entry, match, now);
                        }
                        if (changed) Signal(entry);
                        Checkpoint(entry, now);
                        // A lobby nobody is in goes after the lobby's grace, a game after the idle time (its players may come
                        // back)
                        // (not a room an admin opened, which waits for its players or plays with bots only)
                        TimeSpan idle = entry.Room.Phase == RoomPhase.Lobby ? _rules.LobbyGrace : TimeSpan.FromMinutes(_config.IdleMinutes);
                        if (!entry.Room.AdminMade && Close(entry, null, ifIdle: (now, idle))) continue;
                        // A room without a game (its lobby, or its game ended) closes after a while without anything happening,
                        // saying so a few minutes before
                        // A game whose bots wait for its players counts as none: watchers alone don't keep it open for good
                        bool withoutGame = entry.Room.Phase == RoomPhase.Lobby || match?.HasEnded == true || match != null && WaitsForPlayers(entry);
                        if (entry.Room.CheckStale(now, withoutGame, _rules.StaleAfter, _rules.StaleWarning).close)
                            Close(entry, "This game closed after a while without anything happening.");
                        else if (entry.Room.Version != version) Signal(entry);
                    }
                    catch (Exception)
                    {
                        // A room whose tick failed stays as it was, the others go on, and the next tick tries again
                    }
                }
                // Memory back to the system once no game runs any more (after one went), at most every few minutes
                if (Volatile.Read(ref _trimDue) && now - _trimmed >= _trimInterval)
                {
                    bool running;
                    lock (_lock) running = _rooms.Values.Any(e => e.Match is Match m && !m.HasEnded);
                    if (!running)
                    {
                        Volatile.Write(ref _trimDue, false);
                        _trimmed = now;
                        _trim();
                    }
                }
                // Who played the games that ended long enough ago goes, once an hour
                if (_log != null && now - _pruned > TimeSpan.FromHours(1))
                {
                    _pruned = now;
                    _log.Prune(now);
                }
            }
            finally
            {
                Volatile.Write(ref _ticking, 0);
            }
        }

        /// <summary>
        /// Removes a room: its pages are told why (if anyone is still there), its game ends. With ifIdle only if nobody has
        /// been in for that time, checked together with the removal, so a page joining just then isn't sent away. Whether it
        /// removed the room (not if it was gone already or isn't idle)
        /// </summary>
        private bool Close(Entry entry, string? reason, (DateTime now, TimeSpan idle)? ifIdle = null, string end = MatchLog.Abandoned)
        {
            Match? match;
            string? id;
            lock (_lock)
            {
                if (ifIdle is (DateTime now, TimeSpan idle) && !entry.Room.IsIdle(now, idle)) return false;
                if (!_rooms.Remove(entry.Room.Code)) return false;
                foreach (string instance in entry.Instances) _instances.Remove(instance);
                match = entry.Match;
                entry.Match = null;
                id = entry.MatchId;
                entry.MatchId = null;
            }
            ClosePages(entry, _ => true, reason ?? "This game closed.");
            if (match != null) Retire(id, match, end);
            match?.Dispose();
            if (match != null) Volatile.Write(ref _trimDue, true);
            return true;
        }

        private void ClosePages(Entry entry, Func<Page, bool> which, string reason)
        {
            List<Page> pages;
            lock (_lock) pages = entry.Pages.Where(which).ToList();
            foreach (Page page in pages)
            {
                page.End(Protocol.Serialize(new ClosedEvent(reason)));
                page.Closing.CancelAfter(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// Every room for the admins: code, phase, when it opened, the bots, the members with their seats and whether they are
        /// connected, and during a game its round and the points of each seat
        /// </summary>
        public JsonArray Overview()
        {
            List<Entry> entries;
            lock (_lock) entries = [.. _rooms.Values.OrderBy(e => e.Created)];
            JsonArray rooms = [];
            foreach (Entry entry in entries)
            {
                Room room = entry.Room;
                Match? match;
                lock (_lock) match = entry.Match;
                JsonObject? game = null;
                if (match?.Progress() is (int round, int[] points, bool ended))
                    game = new JsonObject { ["round"] = round, ["points"] = new JsonArray([.. points.Select(p => (JsonNode)p)]), ["ended"] = ended, ["seats"] = new JsonArray([.. match.Seats.Select(k => (JsonNode)Seats.Name(k))]) };
                rooms.Add(new JsonObject
                {
                    ["code"] = room.Code,
                    ["phase"] = room.Phase == RoomPhase.Lobby ? "lobby" : "playing",
                    ["opened"] = entry.Created.ToString("O"),
                    ["discord"] = room.InstanceId != null,
                    ["bots"] = LevelName(room.Bots),
                    ["locked"] = room.Locked,
                    ["public"] = room.Public,
                    ["admin"] = room.AdminMade,
                    ["host"] = room.HostId,
                    ["members"] = new JsonArray([.. room.Members.Select(m => (JsonNode)new JsonObject
                    {
                        ["member"] = m.Id,
                        ["name"] = m.Name,
                        ["seat"] = m.Seat,
                        ["discord"] = m.Discord,
                        ["connected"] = m.Connections > 0,
                    })]),
                    ["game"] = game,
                });
            }
            return rooms;
        }

        /// <summary>
        /// Closes a room for an admin: false if there is none with the code
        /// </summary>
        /// <summary>
        /// The level a room gets for the one it would have: itself while it is on, otherwise the highest level below it that is
        /// on, otherwise the lowest that is on
        /// </summary>
        private SeatKind Allowed(SeatKind wanted)
        {
            SeatKind[] on = _config.BotLevels;
            if (on.Contains(wanted)) return wanted;
            for (int level = Array.IndexOf(Room.BotLevels, wanted) - 1; level >= 0; level--)
                if (on.Contains(Room.BotLevels[level])) return Room.BotLevels[level];
            return Room.BotLevels.First(on.Contains);
        }

        /// <summary>
        /// The admins' settings: whether new games are paused, the bot levels that are on and all there are
        /// </summary>
        public JsonObject Settings() => new()
        {
            ["paused"] = _config.Paused,
            ["botLevels"] = new JsonArray([.. _config.BotLevels.Select(l => (JsonNode)LevelName(l))]),
            ["allBotLevels"] = new JsonArray([.. LevelNames.Select(n => (JsonNode)n)]),
        };

        /// <summary>
        /// An admin's change of the settings ({"paused": true} and/or {"botLevels": ["easy", "medium"]}): saved with the
        /// configuration, then every room's bots moved to a level that is on (a running game's bot seats follow at the next
        /// tick) and every page shown the new lobby. The reason it was refused, or null
        /// </summary>
        public string? ChangeSettings(JsonNode? request)
        {
            if (request is not JsonObject body) return "Send the settings as a JSON object.";
            bool? paused = null;
            SeatKind[]? levels = null;
            if (body["paused"] is JsonNode pause)
            {
                if (pause is not JsonValue value || !value.TryGetValue(out bool yes)) return "paused is true or false.";
                paused = yes;
            }
            if (body["botLevels"] is JsonNode chosen)
            {
                if (chosen is not JsonArray list) return "botLevels is a list of levels.";
                HashSet<SeatKind> on = [];
                foreach (JsonNode? name in list)
                {
                    int level = Array.IndexOf(LevelNames, Text(name));
                    if (level < 0) return "There is no such bot level.";
                    on.Add(Room.BotLevels[level]);
                }
                if (on.Count == 0) return "At least one bot level stays on.";
                levels = [.. Room.BotLevels.Where(on.Contains)];
            }
            List<Entry> entries;
            lock (_lock)
            {
                if (paused is bool p) _config.Paused = p;
                if (levels != null) _config.BotLevels = levels;
                _settings++;
                entries = [.. _rooms.Values];
            }
            _save?.Invoke();
            foreach (Entry entry in entries)
            {
                entry.Room.ChangeBots(Allowed(entry.Room.Bots));
                Signal(entry);
            }
            return null;
        }

        // An admin's new game: its bots, map, decision time and whether it is listed
        private sealed record AdminGame(SeatKind Bots, (uint seed, bool centerDesert)? Map, int DecisionSeconds, bool Public);

        /// <summary>
        /// Opens a game for an admin, with nobody in it ({"public": true, "bots": "easy", "map": {"seed": 7, "centerDesert":
        /// true}, "decisionTime": 30, "start": true}, each optional): its code, or why it was refused (as for a bad request).
        /// Started, its seats are all the room's bots. Also while new games are paused, which keeps only the players' out
        /// </summary>
        public (string? code, string? refusal) CreateByAdmin(JsonNode? request)
        {
            if (request is not JsonObject body) return (null, "Send the game as a JSON object.");
            SeatKind bots = Allowed(_config.DefaultBots);
            if (body["bots"] is JsonNode level)
            {
                int index = Array.IndexOf(LevelNames, Text(level));
                if (index < 0) return (null, "There is no such bot.");
                if (!_config.BotLevels.Contains(Room.BotLevels[index])) return (null, "That bot level is switched off right now.");
                bots = Room.BotLevels[index];
            }
            (uint seed, bool centerDesert)? map = null;
            if (body["map"] is JsonNode chosen)
            {
                if (ParseMap(chosen) is not (uint, bool) parsed) return (null, SeedRefusal);
                map = parsed;
            }
            int seconds = 0;
            if (body["decisionTime"] is JsonNode time && (time is not JsonValue value || !value.TryGetValue(out seconds) || !Room.DecisionTimes.Contains(seconds)))
                return (null, "There is no such decision time.");
            bool listed = false, start = false;
            if (body["public"] is JsonNode publicFlag && (publicFlag is not JsonValue p || !p.TryGetValue(out listed))) return (null, "public is true or false.");
            if (body["start"] is JsonNode startFlag && (startFlag is not JsonValue s || !s.TryGetValue(out start))) return (null, "start is true or false.");
            Entry? created;
            lock (_lock) created = CreateLocked(null, null, DateTime.UtcNow, admin: new AdminGame(bots, map, seconds, listed));
            if (created == null) return (null, "All tables are taken right now.");
            if (start && StartByAdmin(created.Room.Code) is (_, string refusal)) return (created.Room.Code, refusal);
            return (created.Room.Code, null);
        }

        /// <summary>
        /// An admin starts a room's game, also with nobody seated (the room's bots then play every seat): whether there was such
        /// a room, and why the start was refused
        /// </summary>
        public (bool found, string? refusal) StartByAdmin(string code)
        {
            Entry? entry;
            lock (_lock) _rooms.TryGetValue(code, out entry);
            if (entry == null) return (false, null);
            string? refusal;
            entry.Gate.Wait();
            try
            {
                refusal = StartGame(entry, entry.Room.StartByAdmin());
            }
            finally
            {
                entry.Gate.Release();
            }
            if (refusal == null)
            {
                entry.Room.Touch(DateTime.UtcNow);
                Signal(entry);
            }
            return (true, refusal);
        }

        /// <summary>
        /// The public games a newcomer can take a seat in (listed, in their lobby, not locked, a seat free), oldest first, as
        /// anyone may see them: code, how many sit, bots, decision time and map, never a name. Kept for a moment, so many
        /// pages asking cost little
        /// </summary>
        public string PublicGames()
        {
            DateTime now = DateTime.UtcNow;
            lock (_lock)
            {
                if (_publicList is (string json, DateTime at) && now - at < _publicCache) return json;
            }
            List<Entry> entries;
            lock (_lock) entries = [.. _rooms.Values.OrderBy(e => e.Created)];
            JsonArray games = [];
            foreach (Entry entry in entries)
            {
                Room room = entry.Room;
                if (!room.Public || room.Locked || room.Phase != RoomPhase.Lobby) continue;
                int seated = room.Members.Count(m => m.Seat != null);
                if (seated >= Room.SeatCount) continue;
                games.Add(new JsonObject
                {
                    ["code"] = room.Code,
                    ["seated"] = seated,
                    ["bots"] = LevelName(room.Bots),
                    ["decisionTime"] = room.DecisionSeconds,
                    ["map"] = new JsonObject { ["seed"] = room.MapSeed, ["centerDesert"] = room.CenterDesert },
                });
                if (games.Count >= MaxPublicGames) break;
            }
            string made = new JsonObject { ["games"] = games }.ToJsonString();
            lock (_lock) _publicList = (made, now);
            return made;
        }

        private const int MaxPublicGames = 20;

        /// <summary>
        /// Closes the rooms still in their lobby, or all of them (running games too). How many closed
        /// </summary>
        public int CloseRooms(bool lobbiesOnly)
        {
            List<Entry> entries;
            lock (_lock) entries = [.. _rooms.Values.Where(e => !lobbiesOnly || e.Room.Phase == RoomPhase.Lobby)];
            return entries.Count(entry => Close(entry, "An admin closed this game.", end: MatchLog.ClosedByAdmin));
        }

        /// <summary>
        /// The admins' list of the games, newest first, in pages (MatchLog.List); an empty one without a match log
        /// </summary>
        public JsonObject Matches(string? before, int limit)
        {
            if (_log == null) return new JsonObject { ["matches"] = new JsonArray(), ["more"] = false, ["playerDataDays"] = _config.PlayerDataDays, ["enabled"] = false };
            // The running games first, then the list: the log's lock is never taken inside this host's or the other way round
            HashSet<string> live;
            lock (_lock) live = [.. _rooms.Values.Select(e => e.MatchId).OfType<string>()];
            JsonObject list = _log.List(before, limit, live.Contains);
            list["enabled"] = true;
            return list;
        }

        /// <summary>
        /// A game's save file for an admin: the position now for a running game, the last save for one that ended; null if
        /// there is no such game
        /// </summary>
        public async Task<string?> SaveTextAsync(string id)
        {
            if (_log == null) return null;
            Match? match;
            lock (_lock) match = _rooms.Values.FirstOrDefault(e => e.MatchId == id)?.Match;
            if (match != null) return MatchLog.SaveTextOf(match.Snapshot());
            return await _log.SaveText(id);
        }

        // The admins' watch links: a ticket for a room, good once within a minute
        private readonly Dictionary<string, (string code, DateTime until)> _tickets = [];
        private static readonly TimeSpan TicketLife = TimeSpan.FromMinutes(1);

        /// <summary>
        /// A ticket for an admin to watch a room unseen (the page under the room's link brings it in its hello), or null if
        /// there is no such room
        /// </summary>
        public string? WatchTicket(string code)
        {
            DateTime now = DateTime.UtcNow;
            lock (_lock)
            {
                if (!_rooms.ContainsKey(code)) return null;
                foreach (string stale in _tickets.Where(t => t.Value.until <= now).Select(t => t.Key).ToList()) _tickets.Remove(stale);
                string ticket = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                _tickets[ticket] = (code, now + TicketLife);
                return ticket;
            }
        }

        public bool CloseRoom(string code)
        {
            Entry? entry;
            lock (_lock) _rooms.TryGetValue(code, out entry);
            if (entry == null) return false;
            Close(entry, "An admin closed this game.", end: MatchLog.ClosedByAdmin);
            return true;
        }
        #endregion

        internal static JsonObject? Parse(string text)
        {
            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        internal static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

        private static string Error(string message) => new JsonObject { ["type"] = "error", ["message"] = message }.ToJsonString();

        public async ValueTask DisposeAsync()
        {
            List<Entry> entries;
            lock (_lock)
            {
                _disposed = true;
                entries = [.. _rooms.Values];
            }
            await _timer.DisposeAsync();
            foreach (Entry entry in entries) Close(entry, "The server stopped.", end: MatchLog.Stopped);
            // Every last save on disk before the server goes
            if (_log != null) await _log.DisposeAsync();
        }
    }
}
