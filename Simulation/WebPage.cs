using Microsoft.AspNetCore.Http;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Simulation
{
    /// <summary>
    /// The web client's page as the server hands it out: index.html with what the page needs to know first (this build of
    /// the files, whether there are rooms, the room of a link, the Discord app), the preview a chat shows for a room's link,
    /// and the scripts under a path of this build, so a browser (or Discord's proxy, which drops the page's cache headers)
    /// never mixes the scripts of two builds. The build is named by the files themselves, so a change to any of them gives
    /// a new path.
    /// </summary>
    internal sealed class WebPage
    {
        private readonly string _index;
        private readonly string? _admin;

        public string Build { get; }

        private WebPage(string index, string? admin, string build)
        {
            _index = index;
            _admin = admin;
            Build = build;
        }

        public static WebPage Load(string root)
        {
            // Every file's path and bytes, in a fixed order
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\n"));
                hash.AppendData(File.ReadAllBytes(file));
            }
            string build = Convert.ToHexString(hash.GetHashAndReset())[..12].ToLowerInvariant();
            string admin = Path.Combine(root, "admin.html");
            return new WebPage(File.ReadAllText(Path.Combine(root, "index.html")), File.Exists(admin) ? File.ReadAllText(admin) : null, build);
        }

        /// <summary>
        /// Serves the page for "/", "/index.html" and a room's link ("/K7QX4" in either case), and the admins' page for
        /// "/admin". Anything else goes on, as does a path the server maps itself ("/match" reads as a code) and a socket's
        /// handshake
        /// </summary>
        public async Task ServeAsync(HttpContext context, Func<Task> next, RoomHost? rooms, bool debug = false)
        {
            HttpRequest request = context.Request;
            string path = request.Path.Value ?? "";
            string? html = null;
            if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && context.GetEndpoint() == null && !context.WebSockets.IsWebSocketRequest)
            {
                if (path is "/" or "/index.html") html = Render(_index, null, rooms, request, debug);
                else if (path == "/admin" && _admin != null) html = Render(_admin, null, rooms, request, debug);
                else if (path.Length > 1 && path.IndexOf('/', 1) < 0 && RoomCodes.Normalize(path[1..]) is string code) html = Render(_index, code, rooms, request, debug);
            }
            if (html == null)
            {
                await next();
                return;
            }
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            // What the page may load and who may frame it (SecurityHeaders)
            SecurityHeaders.ForPage(context, admin: path == "/admin");
            if (HttpMethods.IsGet(request.Method)) await context.Response.WriteAsync(html);
        }

        private string Render(string template, string? room, RoomHost? rooms, HttpRequest request, bool debug)
        {
            JsonObject config = new()
            {
                ["build"] = Build,
                ["rooms"] = rooms != null,
                ["room"] = room,
                ["discordClientId"] = rooms?.DiscordClientId,
                ["maintenance"] = rooms?.Paused == true,
            };
            // The page's switches for tests on a test server (ServerConfig.WebDebug), only when on
            if (debug) config["debug"] = true;
            // The default encoder writes <, > and & as escapes, so the JSON can't end the script element
            StringBuilder head = new($"<script type=\"application/json\" id=\"lanzenbrecher-config\">{config.ToJsonString()}</script>\n");
            // A room's link shows the same preview whether the room is open or not: otherwise plain requests would tell a
            // script which codes are open, past the lockout that wrong codes bring on /room
            if (room != null && rooms != null)
            {
                const string description = "Play against strong bots, alone or with friends. Open the link to join this game.";
                head.Append(Meta("og:title", $"Join game {room} of Lanzenbrecher"));
                head.Append(Meta("og:description", description));
                head.Append(Meta("og:url", rooms.Link(request, room)));
                head.Append(Meta("og:site_name", "Lanzenbrecher"));
                head.Append(Meta("og:type", "website"));
                head.Append($"<meta name=\"description\" content=\"{WebUtility.HtmlEncode(description)}\">\n");
            }
            return template.Replace("src=\"src/", $"src=\"/v/{Build}/src/").Replace("</head>", head + "</head>");
        }

        private static string Meta(string property, string content) => $"<meta property=\"{property}\" content=\"{WebUtility.HtmlEncode(content)}\">\n";
    }
}
