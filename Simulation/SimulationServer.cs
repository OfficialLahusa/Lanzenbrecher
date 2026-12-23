using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Simulation
{
    /// <summary>
    /// Hosts a match over WebSockets: each connection says hello with a token, gets a role, the match's snapshot and then its
    /// events (admins also the connections, the tokens and the server), and sends commands that the match checks against its
    /// role. A client that hosts a game runs one next to its LocalSimulation, both on the same match. With the web client it
    /// also serves the page, and with rooms (RoomHost) the public games, the Discord activity's sign-in and the admins' page.
    /// </summary>
    public sealed class SimulationServer : IAsyncDisposable
    {
        private sealed class Connection
        {
            public required WebSocket Socket { get; init; }
            public required SessionInfo Session { get; init; }
            // Not single-reader: only the general unbounded channel can count its queue
            public Channel<string> Outgoing { get; } = Channel.CreateUnbounded<string>();
            public CancellationTokenSource Closing { get; } = new();
            public string? TokenHash { get; init; }
        }

        /// <summary>
        /// A page's word that it took the last view ({"type": "seen"}): only then is the next one built. Waiting for the
        /// socket's queue alone isn't enough, since the system's buffers take many views before a send waits.
        /// </summary>
        internal sealed class Seen
        {
            public static readonly Seen Signal = new();
        }

        // A connection that falls this far behind with reading is closed instead of buffering without end
        private const int MaxQueuedMessages = 10_000;
        // How often a web connection's next view checks whether the page took the last one
        private static readonly TimeSpan ViewPoll = TimeSpan.FromMilliseconds(20);
        private const int MaxHelloBytes = 16 * 1024;
        private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

        private readonly Match _match;
        private readonly ServerConfig _config;
        private readonly string? _configPath;
        private readonly X509Certificate2? _certificate;
        private readonly WebApplication _app;
        private readonly object _lock = new();
        private readonly Dictionary<string, Connection> _connections = [];
        private readonly LoginThrottle _throttle;
        private readonly RoomHost? _rooms;

        // Sessions that may come back with their ID: the token hash they came with and their session
        private readonly Dictionary<string, (string? tokenHash, SessionInfo session)> _known = [];
        private int _nextId;
        private int _pending;

        public int Port { get; private set; }
        public bool Secure => _certificate != null;
        /// <summary>
        /// The address of the match on this machine (an IP, since "localhost" may try IPv6 first, where Kestrel doesn't listen)
        /// </summary>
        public Uri Uri => new($"{(Secure ? "wss" : "ws")}://{(IPAddress.Parse(_config.BindAddress).AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[::1]" : "127.0.0.1")}:{Port}{Protocol.Path}");
        public ServerConfig Config => _config;

        /// <summary>
        /// The most messages waiting to be sent to one connection (for tests)
        /// </summary>
        internal int LongestSendQueue
        {
            get
            {
                lock (_lock) return _connections.Values.Select(c => c.Outgoing.Reader.Count).DefaultIfEmpty(0).Max();
            }
        }
        public string? CertificateFingerprint => _certificate != null ? ServerCertificates.Fingerprint(_certificate) : null;

        /// <summary>
        /// The public rooms, if the configuration has them
        /// </summary>
        public RoomHost? Rooms => _rooms;

        public IReadOnlyList<SessionInfo> Sessions
        {
            get { lock (_lock) return _connections.Values.Select(c => c.Session).ToList(); }
        }

        public IReadOnlyList<TokenInfo> Tokens => _config.TokenInfos();

        public ServerInfo Info => new(Port, _config.BindAddress, Secure, CertificateFingerprint, _config.AllowAnonymousSpectators, _config.AllowRemoteAdmins);

        private SimulationServer(Match match, ServerConfig config, string? configPath, X509Certificate2? certificate, WebApplication app, RoomHostOptions? rooms)
        {
            _match = match;
            _config = config;
            _configPath = configPath;
            _certificate = certificate;
            _app = app;
            _throttle = new LoginThrottle(config.MaxFailedLogins, TimeSpan.FromSeconds(config.LockoutSeconds));
            _rooms = config.Rooms != null ? new RoomHost(config, _throttle, rooms, SaveConfig, MatchLogFolder(config.Rooms, configPath)) : null;
        }

        // The match log's folder: as the configuration names it, relative to the configuration file's folder (none without a
        // file, unless the name is a full path)
        private static string? MatchLogFolder(RoomsConfig rooms, string? configPath)
        {
            if (rooms.MatchLog is not string folder || folder.Length == 0) return null;
            if (System.IO.Path.IsPathRooted(folder)) return folder;
            return configPath != null ? System.IO.Path.GetFullPath(folder, System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(configPath))!) : null;
        }

        /// <param name="configPath">Where token and option changes are saved, or null to keep them in memory</param>
        public static Task<SimulationServer> StartAsync(Match match, ServerConfig config, string? configPath = null) => StartAsync(match, config, configPath, null);

        internal static async Task<SimulationServer> StartAsync(Match match, ServerConfig config, string? configPath, RoomHostOptions? rooms)
        {
            X509Certificate2? certificate = config.Certificate
                ?? (config.CertificatePath != null ? ServerCertificates.LoadOrCreate(config.CertificatePath, config.CertificatePassword) : null);

            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            if (certificate != null) builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.UseKestrel(options =>
            {
                options.Limits.MaxConcurrentUpgradedConnections = config.MaxConnections;
                // Room for the plain requests besides the WebSockets (upgraded ones count apart): a proxy in front keeps a pool
                // of its own connections open
                options.Limits.MaxConcurrentConnections = config.MaxConnections + (config.Rooms != null ? 128 : 16);
                options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
                options.Listen(IPAddress.Parse(config.BindAddress), config.Port, listen =>
                {
                    if (certificate != null) listen.UseHttps(certificate);
                });
            });
            WebApplication app = builder.Build();

            SimulationServer server = new SimulationServer(match, config, configPath, certificate, app, rooms);
            // Behind cloudflared on this machine: the visitor's address and scheme from its headers, read only from this
            // machine (the defaults trust loopback alone), so the lockouts and the admins' check see the visitor
            if (config.BehindLocalProxy)
                app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
            // What a browser may do with every answer (SecurityHeaders): the strict headers first, the pages put their own
            app.Use((context, next) =>
            {
                SecurityHeaders.Apply(context);
                return next(context);
            });
            // Discord's proxy may pass requests on with its /.proxy prefix: only the activity's own paths, anything else
            // under it (the admins' page and API above all) isn't there
            if (server._rooms?.DiscordOrigin != null)
                app.Use(async (context, next) =>
                {
                    if (context.Request.Path.StartsWithSegments("/.proxy", out PathString rest))
                    {
                        PathString path = rest.HasValue ? rest : "/";
                        if (!IsActivityPath(path))
                        {
                            context.Response.StatusCode = 404;
                            return;
                        }
                        context.Request.Path = path;
                    }
                    await next(context);
                });
            // The endpoints are matched here, after the paths are as the server knows them
            app.UseRouting();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(60) });
            // The web client's files (Web/ with the client's atlas and fonts, copied next to the program as wwwroot), if there
            string webRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (Directory.Exists(webRoot))
            {
                PhysicalFileProvider files = new(webRoot);
                WebPage page = WebPage.Load(webRoot);
                app.Use((context, next) => page.ServeAsync(context, () => next(context), server._rooms, config.WebDebug));
                // The scripts under this build's path, cached for good; every file also as itself, revalidated at every load (by
                // its ETag), so a page never runs scripts older than the server's
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = $"/v/{page.Build}", OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable" });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files, OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache" });
            }
            if (config.ServeMatch)
            {
                app.Map(Protocol.Path, server.HandleAsync);
                app.Map(Protocol.WebPath, server.HandleWebAsync);
            }
            if (server._rooms != null)
            {
                app.Map(RoomPath, server.HandleRoomAsync);
                app.Map("/api/admin/rooms", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/rooms/settings", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/rooms/close", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/rooms/create", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/rooms/{code}/start", server.HandleAdminRoomsAsync);
                app.Map("/api/rooms/public", server.HandlePublicGamesAsync);
                app.Map("/api/admin/rooms/{code}/close", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/rooms/{code}/watch", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/announce", server.HandleAdminRoomsAsync);
                app.Map("/api/admin/matches", server.HandleAdminMatchesAsync);
                app.Map("/api/admin/matches/{id}/{what}", server.HandleAdminMatchesAsync);
                if (server._rooms.DiscordOrigin != null) app.Map("/api/discord/token", server.HandleDiscordTokenAsync);
            }
            match.HostCommand += server.OnHostCommand;

            await app.StartAsync();
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            server.Port = new Uri(address.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost")).Port;

            // A client hosting this match is its admin too: it learns about the server through the match
            server.NotifyAdmins();
            return server;
        }

        private async Task HandleAsync(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Lanzenbrecher match: connect with a WebSocket.");
                return;
            }

            // Browsers always send an Origin, the clients never do: a web page can't open the match behind the user's back
            if (!string.IsNullOrEmpty(context.Request.Headers.Origin))
            {
                context.Response.StatusCode = 403;
                return;
            }

            if (Interlocked.Increment(ref _pending) > _config.MaxConnections)
            {
                Interlocked.Decrement(ref _pending);
                context.Response.StatusCode = 503;
                return;
            }

            try
            {
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                await ServeAsync(context, socket, web: false);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        }

        /// <summary>
        /// The web client's connection: only from the page this server serves (the browser's Origin is the server's own) under
        /// a name that is this server's (see IsKnownHost), then the same hello and tokens as the match's clients, and views of
        /// the game instead of its events
        /// </summary>
        private async Task HandleWebAsync(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Lanzenbrecher web client: connect with a WebSocket.");
                return;
            }

            // Browsers send the page's origin: a page from anywhere else can't open the match behind the user's back, nor one
            // whose name only points here for the moment
            if (!IsOwnOrigin(context.Request) || !IsKnownHost(context.Request.Host, _config.WebHosts))
            {
                context.Response.StatusCode = 403;
                return;
            }

            if (Interlocked.Increment(ref _pending) > _config.MaxConnections)
            {
                Interlocked.Decrement(ref _pending);
                context.Response.StatusCode = 503;
                return;
            }

            try
            {
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                await ServeAsync(context, socket, web: true);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        }

        /// <summary>
        /// Whether a request's Origin is the server itself (scheme, host and port of the request), as for a page it served
        /// </summary>
        internal static bool IsOwnOrigin(HttpRequest request)
        {
            string? origin = request.Headers.Origin;
            return !string.IsNullOrEmpty(origin) && string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether a page's host name is this server's: an IP address, localhost, or a name the configuration lists. Under
        /// any other name the page may be someone else's whose name was pointed here for a moment (DNS rebinding): its Origin
        /// matches its Host, yet it could lock this machine's logins out or fill the server's connections.
        /// </summary>
        internal static bool IsKnownHost(HostString host, IEnumerable<string> names)
        {
            // Without the port, and an IPv6 address without its brackets
            string name = host.Host;
            if (name.Length > 1 && name[0] == '[' && name[^1] == ']') name = name[1..^1];
            if (name.Length == 0) return false;
            return IPAddress.TryParse(name, out _) || string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase)
                || names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The public rooms' connection
        /// </summary>
        public const string RoomPath = "/room";

        /// <summary>
        /// Whether a path is one the Discord activity reaches through Discord's proxy (under its /.proxy prefix): the page,
        /// the rooms' connection, the sign-in, the open games, and the page's files (scripts, fonts and atlas, art, sounds,
        /// icons). Nothing else: Cloudflare Access guards /admin and /api/admin as such, and the same paths under the prefix
        /// would pass it by
        /// </summary>
        internal static bool IsActivityPath(PathString path) =>
            path == "/" || path == "/index.html" || path == RoomPath || path == "/api/discord/token" || path == "/api/rooms/public"
            || path.StartsWithSegments("/v") || path.StartsWithSegments("/res") || path.StartsWithSegments("/img") || path.StartsWithSegments("/sounds")
            || path.StartsWithSegments("/icons");

        /// <summary>
        /// A connection to the rooms: from a page this server served under one of its names, from the Discord activity's pages
        /// (which Discord's proxy serves under the app's own origin), or from a client without a page (the C# client), which
        /// sends no Origin. Browsers always send one, so no page can pass for a client, and a client is a guest as any other.
        /// </summary>
        private async Task HandleRoomAsync(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Lanzenbrecher rooms: connect with a WebSocket.");
                return;
            }
            bool client = string.IsNullOrEmpty(context.Request.Headers.Origin);
            if (!client && !IsRoomOrigin(context.Request) || !IsKnownHost(context.Request.Host, _config.WebHosts))
            {
                context.Response.StatusCode = 403;
                return;
            }
            bool fromDiscord = !client && _rooms?.DiscordOrigin is string discord && string.Equals(context.Request.Headers.Origin, discord, StringComparison.OrdinalIgnoreCase);
            await _rooms!.HandleAsync(context, fromDiscord, client);
        }

        private bool IsRoomOrigin(HttpRequest request) => IsOwnOrigin(request)
            || _rooms?.DiscordOrigin is string discord && string.Equals(request.Headers.Origin, discord, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The activity's page trades the code it got from Discord for the user's token here, where the app's secret is
        /// </summary>
        private async Task HandleDiscordTokenAsync(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!HttpMethods.IsPost(context.Request.Method))
            {
                context.Response.StatusCode = 405;
                return;
            }
            if (!IsRoomOrigin(context.Request) || !IsKnownHost(context.Request.Host, _config.WebHosts))
            {
                context.Response.StatusCode = 403;
                return;
            }
            string? code = null;
            if (context.Request.ContentLength is null or <= 4096)
            {
                using StreamReader reader = new(context.Request.Body);
                char[] buffer = new char[4097];
                int read = await reader.ReadBlockAsync(buffer, context.RequestAborted);
                if (read <= 4096 && RoomHost.Parse(new string(buffer, 0, read)) is JsonObject body && body["code"] is JsonValue value && value.TryGetValue(out string? text)) code = text;
            }
            string? token = code != null ? await _rooms!.ExchangeCodeAsync(code, context.RequestAborted) : null;
            context.Response.ContentType = "application/json";
            if (token == null) context.Response.StatusCode = 400;
            await context.Response.WriteAsync((token != null ? new JsonObject { ["access_token"] = token } : new JsonObject { ["error"] = "Discord didn't accept the sign-in." }).ToJsonString());
        }

        /// <summary>
        /// The admins' view of the rooms: GET /api/admin/rooms lists them with the settings and the server's figures. POST
        /// /api/admin/rooms/settings changes the settings, /create opens a room, /close closes many, /CODE/start, /CODE/close
        /// and /CODE/watch act on one, and /api/admin/announce writes to every room's chat. With an admin's token as a bearer
        /// token, from this machine unless remote admins are allowed, and wrong tokens count as failed logins.
        /// </summary>
        private async Task HandleAdminRoomsAsync(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            (int status, string? refusal) = AuthorizeAdmin(context.Request, context.Connection.RemoteIpAddress ?? IPAddress.None);
            string path = context.Request.Path.Value ?? "";
            JsonObject answer;
            if (refusal != null)
            {
                await Task.Delay(250);
                answer = new JsonObject { ["error"] = refusal };
            }
            else if (HttpMethods.IsGet(context.Request.Method) && path == "/api/admin/rooms")
            {
                answer = new JsonObject { ["rooms"] = _rooms!.Overview(), ["settings"] = _rooms.Settings(), ["server"] = ServerStats() };
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path == "/api/admin/rooms/settings")
            {
                // {"paused": true} and/or {"botLevels": ["easy", "medium"]}
                (status, answer) = _rooms!.ChangeSettings(await ReadSmallJsonAsync(context)) is string wrong
                    ? (400, new JsonObject { ["error"] = wrong })
                    : (200, new JsonObject { ["settings"] = _rooms.Settings() });
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path == "/api/admin/announce")
            {
                // {"text": "..."}: the server's line in every room's chat
                string? text = RoomHost.Text((await ReadSmallJsonAsync(context))?["text"]);
                (status, answer) = RoomChat.CheckAnnouncement(text) is string wrong
                    ? (400, new JsonObject { ["error"] = wrong })
                    : (200, new JsonObject { ["rooms"] = _rooms!.Announce(text!) });
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path == "/api/admin/rooms/close")
            {
                // {"which": "lobbies"} closes the rooms in their lobby, {"which": "all"} every room, running games too
                (status, answer) = RoomHost.Text((await ReadSmallJsonAsync(context))?["which"]) switch
                {
                    "lobbies" => (200, new JsonObject { ["closed"] = _rooms!.CloseRooms(lobbiesOnly: true) }),
                    "all" => (200, new JsonObject { ["closed"] = _rooms!.CloseRooms(lobbiesOnly: false) }),
                    _ => (400, new JsonObject { ["error"] = "Close which rooms: lobbies or all?" }),
                };
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path == "/api/admin/rooms/create")
            {
                // A game with nobody in it, listed or not, started with bots only or waiting for players
                (string? made, string? wrong) = _rooms!.CreateByAdmin(await ReadSmallJsonAsync(context));
                (status, answer) = made == null ? (400, new JsonObject { ["error"] = wrong })
                    : wrong != null ? (500, new JsonObject { ["code"] = made, ["error"] = wrong })
                    : (200, new JsonObject { ["code"] = made, ["link"] = _rooms.Link(context.Request, made) });
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path.EndsWith("/start", StringComparison.Ordinal) && context.Request.RouteValues["code"] is string started
                && RoomCodes.Normalize(started) is string startCode)
            {
                (bool found, string? wrong) = _rooms!.StartByAdmin(startCode);
                (status, answer) = !found ? (404, new JsonObject { ["error"] = "There is no game with this code." })
                    : wrong != null ? (400, new JsonObject { ["error"] = wrong })
                    : (200, new JsonObject { ["started"] = startCode });
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path.EndsWith("/watch", StringComparison.Ordinal) && context.Request.RouteValues["code"] is string watched
                && RoomCodes.Normalize(watched) is string watchCode)
            {
                // A ticket to watch the room unseen, and the room's link with it
                (status, answer) = _rooms!.WatchTicket(watchCode) is string ticket
                    ? (200, new JsonObject { ["ticket"] = ticket, ["link"] = $"/{watchCode}?ticket={ticket}" })
                    : (404, new JsonObject { ["error"] = "There is no game with this code." });
            }
            else if (HttpMethods.IsPost(context.Request.Method) && path.EndsWith("/close", StringComparison.Ordinal) && context.Request.RouteValues["code"] is string typed
                && RoomCodes.Normalize(typed) is string code)
            {
                (status, answer) = _rooms!.CloseRoom(code) ? (200, new JsonObject { ["closed"] = code }) : (404, new JsonObject { ["error"] = "There is no game with this code." });
            }
            else
            {
                (status, answer) = (404, new JsonObject { ["error"] = "There is no such request." });
            }
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(answer.ToJsonString());
        }

        /// <summary>
        /// The public games anyone may join (GET /api/rooms/public): codes and settings, no names, from a list kept for a moment
        /// </summary>
        private async Task HandlePublicGamesAsync(HttpContext context)
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.StatusCode = 405;
                return;
            }
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(_rooms!.PublicGames());
        }

        /// <summary>
        /// The admins' match log: GET /api/admin/matches lists the games (newest first, ?before=ID for older ones, ?limit=N up
        /// to 200), GET /api/admin/matches/ID/save gives a game's save file to open in the C# client (Load game), GET
        /// /api/admin/matches/ID/log its moves as the game's log reads them. With an admin's token, as the rooms' view.
        /// </summary>
        private async Task HandleAdminMatchesAsync(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            (int status, string? refusal) = AuthorizeAdmin(context.Request, context.Connection.RemoteIpAddress ?? IPAddress.None);
            JsonObject answer;
            string? id = context.Request.RouteValues["id"] as string, what = context.Request.RouteValues["what"] as string;
            if (refusal != null)
            {
                await Task.Delay(250);
                answer = new JsonObject { ["error"] = refusal };
            }
            else if (!HttpMethods.IsGet(context.Request.Method))
            {
                (status, answer) = (405, new JsonObject { ["error"] = "Only GET." });
            }
            else if (id == null)
            {
                string? before = context.Request.Query["before"];
                int limit = int.TryParse(context.Request.Query["limit"], out int asked) ? Math.Clamp(asked, 1, 200) : 50;
                answer = _rooms!.Matches(string.IsNullOrEmpty(before) ? null : before, limit);
            }
            else if (what is "save" or "log" && await _rooms!.SaveTextAsync(id) is string save)
            {
                if (what == "save")
                {
                    context.Response.ContentType = "application/x-yaml; charset=utf-8";
                    context.Response.Headers.ContentDisposition = $"attachment; filename=\"lanzenbrecher-{id}.yaml\"";
                    await context.Response.WriteAsync(save);
                    return;
                }
                answer = new JsonObject { ["lines"] = MatchLog.Lines(save) };
            }
            else
            {
                (status, answer) = (404, new JsonObject { ["error"] = "There is no such game." });
            }
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(answer.ToJsonString());
        }

        private static readonly DateTime StartedAt = DateTime.UtcNow;

        /// <summary>
        /// How the server process fares, for the admins: its memory in use, the GC's heap and what it holds committed, and
        /// how long it runs
        /// </summary>
        internal static JsonObject ServerStats()
        {
            using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
            GCMemoryInfo gc = GC.GetGCMemoryInfo();
            const double MB = 1024 * 1024;
            return new JsonObject
            {
                ["memoryMB"] = Math.Round(self.WorkingSet64 / MB),
                ["gcHeapMB"] = Math.Round(gc.HeapSizeBytes / MB),
                ["gcCommittedMB"] = Math.Round(gc.TotalCommittedBytes / MB),
                ["serverGC"] = System.Runtime.GCSettings.IsServerGC,
                ["uptimeMinutes"] = Math.Round((DateTime.UtcNow - StartedAt).TotalMinutes),
                // The .NET runtime the server runs on (a self-contained release carries its own, see Server/deploy/README.md)
                ["runtime"] = Environment.Version.ToString(),
            };
        }

        /// <summary>
        /// A request's body as JSON, if it is small (4 KB at most) and JSON, otherwise null
        /// </summary>
        private static async Task<JsonNode?> ReadSmallJsonAsync(HttpContext context)
        {
            if (context.Request.ContentLength is > 4096) return null;
            using StreamReader reader = new(context.Request.Body);
            char[] buffer = new char[4097];
            int read = await reader.ReadBlockAsync(buffer, context.RequestAborted);
            return read <= 4096 ? RoomHost.Parse(new string(buffer, 0, read)) : null;
        }

        private (int status, string? refusal) AuthorizeAdmin(HttpRequest request, IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            // A page from elsewhere can't send the header without the browser asking first, which this server never allows;
            // a page that does send an Origin must be this server's own
            if (!string.IsNullOrEmpty(request.Headers.Origin) && !IsOwnOrigin(request)) return (403, "Not from this page.");
            if (_throttle.LockedFor(address) is TimeSpan wait) return (429, $"Too many failed logins from this address; try again in {Math.Ceiling(wait.TotalSeconds)} s.");
            string? header = request.Headers.Authorization;
            if (header == null || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return (401, "An admin token is needed.");
            TokenEntry? token = _config.Find(header["Bearer ".Length..].Trim());
            if (token == null)
            {
                _throttle.Failed(address);
                return (401, "The token is not valid.");
            }
            if (token.Role != Role.Admin)
            {
                _throttle.Failed(address);
                return (403, "This token isn't an admin's.");
            }
            if (!IPAddress.IsLoopback(address) && !_config.AllowRemoteAdmins)
                return (403, "Admins can't log in from other computers on this server (AllowRemoteAdmins is off).");
            _throttle.Succeeded(address);
            return (200, null);
        }

        private async Task ServeAsync(HttpContext context, WebSocket socket, bool web)
        {
            string? helloText;
            using (CancellationTokenSource helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                helloTimeout.CancelAfter(HelloTimeout);
                try
                {
                    helloText = await ReceiveAsync(socket, helloTimeout.Token, MaxHelloBytes);
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                {
                    return;
                }
            }
            if (helloText == null) return;

            Hello hello;
            try
            {
                hello = Protocol.DeserializeHello(helloText);
            }
            catch (Exception)
            {
                await RefuseAsync(socket, "Invalid hello.");
                return;
            }
            if (Protocol.VersionMismatch(hello.Version, otherIsServer: false) is string mismatch)
            {
                await RefuseAsync(socket, mismatch);
                return;
            }

            IPAddress address = context.Connection.RemoteIpAddress ?? IPAddress.None;
            (SessionInfo? session, string? tokenHash, string? refusal) = Authenticate(hello, address);
            if (session == null)
            {
                // A pause before each refusal slows down guessing further
                await Task.Delay(250);
                await RefuseAsync(socket, refusal!);
                return;
            }

            Connection connection = new Connection { Socket = socket, Session = session, TokenHash = tokenHash };
            if (web)
            {
                await ServeWebAsync(connection);
                return;
            }
            Action<MatchEvent, string?> listener = (e, to) =>
            {
                if (!Match.IsFor(to, session)) return;
                connection.Outgoing.Writer.TryWrite(Protocol.Serialize(e));
                if (connection.Outgoing.Reader.Count > MaxQueuedMessages) connection.Closing.Cancel();
            };

            lock (_lock)
            {
                _connections[session.Id] = connection;
                _known[session.Id] = (tokenHash, session);
            }

            // Welcome and snapshot first (an admin also gets the server and its tokens), then the events from that point on
            _match.Subscribe(session, listener, snapshot =>
            {
                connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new WelcomeEvent(session)));
                connection.Outgoing.Writer.TryWrite(Protocol.Serialize(snapshot));
                if (session.Role == Role.Admin)
                {
                    connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new ServerInfoEvent(Info)));
                    connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new TokensEvent(_config.TokenInfos())));
                }
            });
            SendSessionsToAdmins();

            Task sending = SendLoopAsync(connection);
            try
            {
                while (!connection.Closing.IsCancellationRequested)
                {
                    string? text = await ReceiveAsync(socket, connection.Closing.Token, _config.MaxMessageBytes);
                    if (text == null) break;
                    try
                    {
                        _match.Handle(session, Protocol.DeserializeCommand(text));
                    }
                    catch (Exception e)
                    {
                        connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new ErrorEvent($"Invalid command: {e.Message}")));
                    }
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // The connection broke or was closed
            }
            finally
            {
                _match.Published -= listener;
                lock (_lock) _connections.Remove(session.Id);
                connection.Outgoing.Writer.TryComplete();
                await sending;
                SendSessionsToAdmins();
            }
        }

        /// <summary>
        /// Serves a web client: the session's events applied to its own copy of the match away from the match's thread, and a
        /// view of that copy (WebView) sent whenever no further events wait and the page has said it took the last one, so a
        /// burst of moves costs one view and a page that is behind gets the latest position instead of a queue of old ones. The
        /// page's moves come as descriptions (WebMoves), matched on the same thread against that copy's position and handed to
        /// the match as the session's moves, which the match checks as any client's. The match's errors go to the page as
        /// notes.
        /// </summary>
        private async Task ServeWebAsync(Connection connection)
        {
            SessionInfo session = connection.Session;
            // The match's events and the page's moves, in the order they came
            Channel<object> work = Channel.CreateUnbounded<object>();
            Action<MatchEvent, string?> listener = (e, to) =>
            {
                if (!Match.IsFor(to, session)) return;
                work.Writer.TryWrite(e);
                if (work.Reader.Count > MaxQueuedMessages) connection.Closing.Cancel();
            };

            lock (_lock)
            {
                _connections[session.Id] = connection;
                _known[session.Id] = (connection.TokenHash, session);
            }
            _match.Subscribe(session, listener, snapshot =>
            {
                work.Writer.TryWrite(new WelcomeEvent(session));
                work.Writer.TryWrite(snapshot);
            });
            SendSessionsToAdmins();

            // Whose hidden information the page shows, as the C# client's Viewer in Play mode: a seat's own, everything for an
            // admin, nobody's for a spectator (the client of a remote spectator opens in Spectate mode, which the page doesn't
            // have yet: there the same public view shows each hand as its unknown cards); everything once the game has ended
            byte[] online = [80, 220, 120, 255];
            WebViewer who = session.Role switch
            {
                Role.Player or Role.Agent => new WebViewer(session.Seat, HumanSeat: session.Seat, Network: $"Online as seat {session.Seat + 1}", NetworkDot: online),
                Role.Admin => new WebViewer(null, Network: "Online as admin", NetworkDot: online),
                _ => new WebViewer(Common.BeliefTracker.Public, Network: "Watching online", NetworkDot: online),
            };
            Task viewing = Task.Run(async () =>
            {
                ClientGame game = new();
                bool changed = false, unseen = false;
                try
                {
                    while (true)
                    {
                        // A new view once the page has taken the last one; until then the events wait here and are applied
                        // in turn, so the next view shows all of them (a page that stops reading is closed by the listener
                        // once too many wait)
                        if (changed && !unseen && connection.Outgoing.Reader.Count == 0)
                        {
                            connection.Outgoing.Writer.TryWrite(new JsonObject { ["type"] = "view", ["view"] = WebView.Build(game, who) }.ToJsonString());
                            changed = false;
                            unseen = true;
                        }
                        if (changed && !unseen) await Task.Delay(ViewPoll, connection.Closing.Token);
                        else if (!await work.Reader.WaitToReadAsync(connection.Closing.Token)) break;

                        while (work.Reader.TryRead(out object? item))
                        {
                            if (item is Seen) unseen = false;
                            else if (item is ErrorEvent refusal)
                                connection.Outgoing.Writer.TryWrite(new JsonObject { ["type"] = "error", ["message"] = refusal.Message }.ToJsonString());
                            else if (item is MatchEvent e)
                            {
                                game.Apply(e);
                                changed |= ChangesView(e);
                            }
                            else if (item is JsonNode move)
                            {
                                // Only a seat's own moves, and only one the position allows now; a malformed description is
                                // refused like an impossible one, without closing the connection
                                Common.Actions.Action? action = null;
                                try
                                {
                                    if (who.HumanSeat is int seat && session.Role == Role.Player) action = WebMoves.Find(game.Record.State, seat, move);
                                }
                                catch (Exception error) when (error is FormatException or InvalidOperationException or ArgumentException) { }
                                if (action != null) _match.Handle(session, new PlayMove(action));
                                else connection.Outgoing.Writer.TryWrite(new JsonObject { ["type"] = "error", ["message"] = "That move isn't possible now." }.ToJsonString());
                                if (connection.Outgoing.Reader.Count > MaxQueuedMessages) connection.Closing.Cancel();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // The connection closed
                }
                catch (Exception e)
                {
                    // As an ErrorEvent, which the page keeps after the connection closed, unlike a refused move's passing note
                    connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new ErrorEvent($"The view failed: {e.Message}")));
                    connection.Closing.Cancel();
                }
            });

            Task sending = SendLoopAsync(connection.Socket, connection.Outgoing.Reader, connection.Closing, waitForPeer: true);
            try
            {
                while (!connection.Closing.IsCancellationRequested)
                {
                    string? text = await ReceiveAsync(connection.Socket, connection.Closing.Token, _config.MaxMessageBytes);
                    if (text == null) break;
                    // After the server's close the page's last words are read, not acted on
                    if (connection.Socket.State != WebSocketState.Open) continue;
                    // Only {"type": "move", "move": {...}} and {"type": "seen"}; anything else, JSON or not, is refused without
                    // closing
                    JsonObject? move = null;
                    string? kind = null;
                    try
                    {
                        if (JsonNode.Parse(text) is JsonObject message && message["type"] is JsonValue type && type.TryGetValue(out kind) && kind == "move")
                            move = message["move"] as JsonObject;
                    }
                    catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                    {
                        (move, kind) = (null, null);
                    }
                    if (kind == "seen") work.Writer.TryWrite(Seen.Signal);
                    else if (move != null) work.Writer.TryWrite(move.DeepClone());
                    else connection.Outgoing.Writer.TryWrite(new JsonObject { ["type"] = "error", ["message"] = "Invalid message." }.ToJsonString());
                    // A page that sends without reading the answers is closed once too many wait
                    if (connection.Outgoing.Reader.Count > MaxQueuedMessages) connection.Closing.Cancel();
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // The connection broke or was closed
            }
            finally
            {
                _match.Published -= listener;
                lock (_lock) _connections.Remove(session.Id);
                work.Writer.TryComplete();
                await viewing;
                connection.Outgoing.Writer.TryComplete();
                await sending;
                SendSessionsToAdmins();
            }
        }

        /// <summary>
        /// Whether an event may change what the page shows; the agents' searches and evaluations, the connections, the tokens
        /// and the server's settings don't, so they bring no new view (searches come several times a second while a bot thinks)
        /// </summary>
        internal static bool ChangesView(MatchEvent e) =>
            e is not (SearchEvent or EvaluationEvent or SessionsEvent or TokensEvent or TokenCreatedEvent or ServerInfoEvent or WelcomeEvent or ErrorEvent);

        /// <summary>
        /// The session a hello asks for, if its token allows it: a token's role and seat, a spectator without a token if
        /// allowed, and the earlier session for a reconnect with the same token. Addresses with too many failed logins are
        /// locked out for a while, and admins only log in from this machine unless the configuration allows other computers.
        /// </summary>
        internal (SessionInfo? session, string? tokenHash, string? refusal) Authenticate(Hello hello, IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (_throttle.LockedFor(address) is TimeSpan wait)
                return (null, null, $"Too many failed logins from this address; try again in {Math.Ceiling(wait.TotalSeconds)} s.");

            if (!Enum.IsDefined(hello.Role)) return (null, null, "Unknown role.");
            TokenEntry? token = _config.Find(hello.Token);
            if (hello.Token != null && token == null)
            {
                _throttle.Failed(address);
                return (null, null, "The token is not valid.");
            }

            Role role;
            int? seat = null;
            if (token != null)
            {
                // A token admits its own role, an admin's also a spectator. A seat's token opens no spectator session,
                // which would follow every hand of the game
                bool allowed = hello.Role == token.Role || hello.Role == Role.Spectator && token.Role == Role.Admin;
                if (!allowed)
                {
                    _throttle.Failed(address);
                    return (null, null, $"The token admits a {token.Role.ToString().ToLower()}, not a {hello.Role.ToString().ToLower()}.");
                }
                role = hello.Role;
                if (role is Role.Player or Role.Agent) seat = token.Seat ?? hello.Seat;
                if (role is Role.Player or Role.Agent && seat is not (>= 0 and < 4)) return (null, null, "A player needs a seat.");
                if (role == Role.Admin && !IPAddress.IsLoopback(address) && !_config.AllowRemoteAdmins)
                    return (null, null, "Admins can't log in from other computers on this server (AllowRemoteAdmins is off).");
                _throttle.Succeeded(address);
            }
            else if (hello.Role == Role.Spectator && _config.AllowAnonymousSpectators)
            {
                role = Role.Spectator;
            }
            else
            {
                return (null, null, hello.Role == Role.Spectator ? "This match needs a token to watch." : "A token is needed for this role.");
            }

            string name = ServerConfig.CleanLabel(hello.Name);
            lock (_lock)
            {
                if (_connections.Count >= _config.MaxConnections) return (null, null, "The server is full.");

                // A reconnect keeps its session, if the same token comes back with it
                if (hello.SessionId != null && _known.TryGetValue(hello.SessionId, out var known) && known.tokenHash == token?.Hash
                    && known.session.Role == role && !_connections.ContainsKey(hello.SessionId))
                    return (known.session with { Address = address.ToString() }, token?.Hash, null);

                string id = $"s{++_nextId}-{ServerConfig.NewToken()[..8]}";
                return (new SessionInfo(id, name.Length > 0 ? name : "Guest", role, seat, address.ToString()), token?.Hash, null);
            }
        }

        #region Admin
        /// <summary>
        /// A new token for a role; the token itself is returned once, the configuration keeps its hash
        /// </summary>
        public (TokenInfo info, string token) CreateToken(Role role, int? seat, string? label)
        {
            (TokenEntry entry, string token) = _config.AddToken(role, seat, label);
            SaveConfig();
            _match.Notify(new TokensEvent(_config.TokenInfos()), Match.Admins);
            return (entry.Info, token);
        }

        /// <summary>
        /// Removes a token and closes every connection that logged in with it
        /// </summary>
        public bool RevokeToken(string id)
        {
            string? hash = _config.RemoveToken(id);
            if (hash == null) return false;
            SaveConfig();

            List<Connection> affected;
            lock (_lock)
            {
                affected = _connections.Values.Where(c => c.TokenHash == hash).ToList();
                foreach (string session in _known.Where(k => k.Value.tokenHash == hash).Select(k => k.Key).ToList()) _known.Remove(session);
            }
            foreach (Connection connection in affected) Close(connection, "Your token was revoked");
            _match.Notify(new TokensEvent(_config.TokenInfos()), Match.Admins);
            return true;
        }

        public void SetAllowAnonymousSpectators(bool allow)
        {
            _config.AllowAnonymousSpectators = allow;
            SaveConfig();
            _match.Notify(new ServerInfoEvent(Info), Match.Admins);
        }

        private void SaveConfig()
        {
            if (_configPath != null) _config.Save(_configPath);
        }

        private void NotifyAdmins()
        {
            _match.Notify(new ServerInfoEvent(Info), Match.Admins);
            _match.Notify(new TokensEvent(_config.TokenInfos()), Match.Admins);
            SendSessionsToAdmins();
        }

        private void SendSessionsToAdmins()
        {
            List<SessionInfo> sessions;
            lock (_lock) sessions = _connections.Values.Select(c => c.Session).ToList();
            _match.Notify(new SessionsEvent(sessions), Match.Admins);
        }

        /// <summary>
        /// Runs a command the match passed on after checking that the sender is an admin. Called while the match is locked.
        /// </summary>
        private void OnHostCommand(SessionInfo sender, Command command)
        {
            try
            {
                switch (command)
                {
                    case KickSession kick:
                        Connection? connection;
                        lock (_lock)
                        {
                            _connections.TryGetValue(kick.SessionId, out connection);
                            _known.Remove(kick.SessionId);
                        }
                        if (connection != null) Close(connection, $"Closed by {sender.Name}");
                        break;

                    case CreateToken create:
                        (TokenInfo info, string token) = CreateToken(create.Role, create.Seat, create.Label);
                        _match.Notify(new TokenCreatedEvent(info, token), sender.Id);
                        break;

                    case RevokeToken revoke:
                        if (!RevokeToken(revoke.Id)) _match.Notify(new ErrorEvent("There is no such token."), sender.Id);
                        break;

                    case SetServerOptions options:
                        SetAllowAnonymousSpectators(options.AllowAnonymousSpectators);
                        break;
                }
            }
            catch (ArgumentException e)
            {
                _match.Notify(new ErrorEvent(e.Message), sender.Id);
            }
        }

        private static void Close(Connection connection, string reason)
        {
            connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new ClosedEvent(reason)));
            connection.Outgoing.Writer.TryComplete();
            connection.Closing.CancelAfter(TimeSpan.FromSeconds(2));
        }
        #endregion

        private static Task SendLoopAsync(Connection connection) => SendLoopAsync(connection.Socket, connection.Outgoing.Reader, connection.Closing);

        /// <summary>
        /// The same for an outbox, which counts each message until it has been sent
        /// </summary>
        internal static Task SendLoopAsync(WebSocket socket, Outbox outbox, CancellationTokenSource closing, bool waitForPeer = false) =>
            SendLoopAsync(socket, outbox.Reader, closing, waitForPeer, outbox.Sent);

        /// <summary>
        /// Sends the queued messages until the queue completes, then the close (or the answer to the peer's), and cancels
        /// closing. With waitForPeer the receiving side reads on after this side's close until the peer answers it, a few
        /// seconds at most: what the peer sent meanwhile (a page's word for a view, a click), left unread, would make this
        /// side reset the connection, and the peer would lose the last messages with it. Browsers answer a close at once, the
        /// C# client doesn't, so only pages wait.
        /// </summary>
        internal static async Task SendLoopAsync(WebSocket socket, ChannelReader<string> outgoing, CancellationTokenSource closing, bool waitForPeer = false, Action<string>? sent = null)
        {
            bool closeSent = false;
            try
            {
                await foreach (string message in outgoing.ReadAllAsync(closing.Token))
                {
                    if (socket.State != WebSocketState.Open) break;
                    try
                    {
                        await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, closing.Token);
                    }
                    finally
                    {
                        sent?.Invoke(message);
                    }
                }
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                    closeSent = true;
                }
            }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The connection is gone
            }
            finally
            {
                try
                {
                    if (waitForPeer && closeSent && socket.State == WebSocketState.CloseSent) closing.CancelAfter(CloseTimeout);
                    else closing.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Closed already
                }
            }
        }

        /// <param name="extra">More for the refused (the room's code of a game the guest hosts already), beside the reason</param>
        internal static async Task RefuseAsync(WebSocket socket, string reason, JsonObject? extra = null)
        {
            // A peer that never answers the close must not keep its connection's slot: after a few seconds the socket is
            // dropped, or a handful of silent peers would fill the server
            using CancellationTokenSource timeout = new(CloseTimeout);
            try
            {
                string message = Protocol.Serialize(new ErrorEvent(reason));
                if (extra != null)
                {
                    JsonObject merged = JsonNode.Parse(message)!.AsObject();
                    foreach ((string key, JsonNode? value) in extra) merged[key] = value?.DeepClone();
                    message = merged.ToJsonString();
                }
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, timeout.Token);
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Refused", timeout.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                socket.Abort();
            }
        }

        // How long closing a socket waits for the peer's answer
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// One whole text message, or null once the socket closes. A message over the limit closes the socket.
        /// </summary>
        internal static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken cancellation, int maxBytes)
        {
            // A buffer from the pool: a stream of tiny messages must not cost a new 64 KB each
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                return await ReceiveAsync(socket, cancellation, maxBytes, buffer);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken cancellation, int maxBytes, byte[] buffer)
        {
            using MemoryStream message = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cancellation);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (message.Length + result.Count > maxBytes)
                {
                    // As in RefuseAsync: a peer that never answers the close is dropped after a few seconds
                    using CancellationTokenSource timeout = new(CloseTimeout);
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too big", timeout.Token);
                    }
                    catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                    {
                        socket.Abort();
                    }
                    return null;
                }
                message.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _match.HostCommand -= OnHostCommand;
            List<Connection> connections;
            lock (_lock) connections = _connections.Values.ToList();
            foreach (Connection connection in connections)
            {
                connection.Outgoing.Writer.TryWrite(Protocol.Serialize(new ClosedEvent("The server stopped")));
                connection.Outgoing.Writer.TryComplete();
            }
            _match.Notify(new ServerInfoEvent(null), Match.Admins);
            if (_rooms != null) await _rooms.DisposeAsync();
            await Task.Delay(100);
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// Counts failed logins per address and locks an address out for a while after too many. An IPv6 address counts with
    /// its whole /64, which one connection gets to pick its addresses from.
    /// </summary>
    internal sealed class LoginThrottle(int maxFailures, TimeSpan lockout)
    {
        private readonly Dictionary<IPAddress, (int failures, DateTime first, DateTime? lockedUntil)> _addresses = [];
        private DateTime _pruned = DateTime.MinValue;

        /// <summary>
        /// The address a limit counts: IPv4 as it is (also when mapped into IPv6), IPv6 as its /64
        /// </summary>
        public static IPAddress Key(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address;
            byte[] bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes);
        }

        public TimeSpan? LockedFor(IPAddress address)
        {
            address = Key(address);
            lock (_addresses)
            {
                if (!_addresses.TryGetValue(address, out var entry) || entry.lockedUntil is not DateTime until) return null;
                TimeSpan left = until - DateTime.UtcNow;
                if (left > TimeSpan.Zero) return left;
                _addresses.Remove(address);
                return null;
            }
        }

        public void Failed(IPAddress address)
        {
            address = Key(address);
            lock (_addresses)
            {
                DateTime now = DateTime.UtcNow;
                // The count goes on within its window or while locked out, and starts anew after either has run out
                bool counting = _addresses.TryGetValue(address, out var e) && (e.lockedUntil is DateTime until ? until > now : now - e.first < lockout);
                (int failures, DateTime first, DateTime? lockedUntil) entry = counting ? e : (0, now, null);
                entry.failures++;
                if (entry.failures >= maxFailures && entry.lockedUntil is null) entry.lockedUntil = now + lockout;
                _addresses[address] = entry;

                // Entries that count for nothing any more go, at most once a minute, so the table can't grow without end and a
                // full one doesn't cost a scan at every failure
                if (_addresses.Count > 10_000 && now - _pruned > TimeSpan.FromMinutes(1))
                {
                    _pruned = now;
                    foreach (IPAddress old in _addresses.Where(a => a.Value.lockedUntil is DateTime until ? until <= now : now - a.Value.first > lockout).Select(a => a.Key).ToList())
                        _addresses.Remove(old);
                }
            }
        }

        public void Succeeded(IPAddress address)
        {
            address = Key(address);
            lock (_addresses)
            {
                if (_addresses.TryGetValue(address, out var entry) && entry.lockedUntil == null) _addresses.Remove(address);
            }
        }
    }
}
