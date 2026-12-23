using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Simulation
{
    /// <summary>
    /// A token that admits a connection with a role (and for players and agents a seat). Only the token's hash is stored;
    /// the ID names the token in lists and for revoking it.
    /// </summary>
    public sealed record TokenEntry(string Hash, Role Role, int? Seat)
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
        public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;

        public TokenInfo Info => new(Id, Role, Seat, Label, Created);
    }

    /// <summary>
    /// What admins see of a token: everything but the secret
    /// </summary>
    public sealed record TokenInfo(string Id, Role Role, int? Seat, string Label, DateTimeOffset Created);

    /// <summary>
    /// What admins see of the server they are connected to
    /// </summary>
    public sealed record ServerInfo(int Port, string BindAddress, bool Secure, string? CertificateFingerprint, bool AllowAnonymousSpectators, bool AllowRemoteAdmins);

    /// <summary>
    /// How a server is reached and who may connect
    /// </summary>
    public sealed record ServerConfig
    {
        /// <summary>
        /// 0 picks a free port
        /// </summary>
        public int Port { get; init; } = 17017;

        /// <summary>
        /// The address to listen on: 127.0.0.1 for this machine only, 0.0.0.0 for the network
        /// </summary>
        public string BindAddress { get; init; } = "127.0.0.1";

        public List<TokenEntry> Tokens { get; init; } = [];

        /// <summary>
        /// Whether anyone may watch without a token (admins can switch it while the server runs)
        /// </summary>
        public bool AllowAnonymousSpectators { get; set; } = true;

        /// <summary>
        /// Whether admin tokens are accepted from other computers. Off by default: without TLS the token travels in plain text,
        /// so remote admins should only be allowed together with a certificate.
        /// </summary>
        public bool AllowRemoteAdmins { get; init; }

        /// <summary>
        /// A PFX file with the server's certificate for wss:// (created as a self-signed one if missing), or null for ws://
        /// </summary>
        public string? CertificatePath { get; init; }
        public string? CertificatePassword { get; init; }

        /// <summary>
        /// A certificate given in code (a client hosting with TLS, tests); takes precedence over CertificatePath
        /// </summary>
        [JsonIgnore]
        public X509Certificate2? Certificate { get; init; }

        /// <summary>
        /// Failed logins from one address before it is locked out, and for how long
        /// </summary>
        public int MaxFailedLogins { get; init; } = 5;
        public int LockoutSeconds { get; init; } = 300;

        public int MaxConnections { get; init; } = 64;

        /// <summary>
        /// Host names the web client may be loaded under besides this machine's addresses and localhost (e.g. the server's
        /// name in the network). Only these: a page under any other name may be someone else's, its name pointed here for a
        /// moment (DNS rebinding), and is refused.
        /// </summary>
        public List<string> WebHosts { get; init; } = [];

        /// <summary>
        /// Whether the page honors its switches for tests (?selftest, ?view, ?res, ?ss, ?mobile, ?window, ?perf) under any of its
        /// names: for a test server on the LAN. Off on a public server, where a room's link with ?selftest would play a
        /// friend's seat at random. On localhost the page honors them anyway (see Web/src/debug.js)
        /// </summary>
        public bool WebDebug { get; init; }

        /// <summary>
        /// The largest message a client may send (a loaded game with its history is far below this)
        /// </summary>
        public int MaxMessageBytes { get; init; } = 8 * 1024 * 1024;

        /// <summary>
        /// Public rooms with invite codes, for browsers and the Discord activity, or null for none
        /// </summary>
        public RoomsConfig? Rooms { get; init; }

        /// <summary>
        /// Whether the server sits behind a proxy on this machine (cloudflared) and takes the visitor's address and scheme
        /// from its X-Forwarded-For and X-Forwarded-Proto. Only requests from this machine are read that way, so nobody
        /// else can claim another address.
        /// </summary>
        public bool BehindLocalProxy { get; init; }

        /// <summary>
        /// Whether the server's own match is reachable: /match for the clients, /web for its page. A public server for the
        /// rooms alone turns it off.
        /// </summary>
        public bool ServeMatch { get; init; } = true;

        public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        /// <summary>
        /// A random token with 256 bits, URL-safe. A fast hash is enough for tokens this long: there is nothing to guess.
        /// </summary>
        public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

        private static string NewId() => Base64Url(RandomNumberGenerator.GetBytes(6));

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        /// <summary>
        /// The token entry a token matches, compared in constant time
        /// </summary>
        public TokenEntry? Find(string? token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 256) return null;
            byte[] hash = Encoding.ASCII.GetBytes(HashToken(token));
            lock (Tokens)
            {
                TokenEntry? found = null;
                // Every entry is compared, so the time doesn't tell which one matched
                foreach (TokenEntry entry in Tokens)
                    if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(entry.Hash), hash)) found ??= entry;
                return found;
            }
        }

        /// <summary>
        /// Adds a new token for a role; the token itself is returned once and only its hash kept
        /// </summary>
        public (TokenEntry entry, string token) AddToken(Role role, int? seat, string? label)
        {
            if (!Enum.IsDefined(role)) throw new ArgumentException($"Unknown role {role}");
            if (role is Role.Player or Role.Agent && seat is not (>= 0 and < 4)) throw new ArgumentException($"A {role.ToString().ToLower()} token needs a seat (1-4).");
            if (role is Role.Admin or Role.Spectator) seat = null;

            string token = NewToken();
            TokenEntry entry = new TokenEntry(HashToken(token), role, seat) { Id = NewId(), Label = CleanLabel(label) };
            lock (Tokens) Tokens.Add(entry);
            return (entry, token);
        }

        /// <summary>
        /// Removes a token; the hash of the removed one, or null if there was none with this ID
        /// </summary>
        public string? RemoveToken(string id)
        {
            lock (Tokens)
            {
                int index = Tokens.FindIndex(t => t.Id == id);
                if (index < 0) return null;
                string hash = Tokens[index].Hash;
                Tokens.RemoveAt(index);
                return hash;
            }
        }

        public List<TokenInfo> TokenInfos()
        {
            lock (Tokens) return Tokens.Select(t => t.Info).ToList();
        }

        /// <summary>
        /// A name or label from outside: no control characters, at most 40 characters
        /// </summary>
        public static string CleanLabel(string? text, int maxLength = 40)
        {
            if (text == null) return "";
            // No control, formatting (zero-width, bidirectional overrides) or line separator characters
            string clean = new string(text.Where(c => char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
            return clean.Length > maxLength ? clean[..maxLength].TrimEnd() : clean;
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        /// <summary>
        /// Loads a configuration; tokens from older files get IDs, which are saved right away so they stay the same
        /// </summary>
        public static ServerConfig Load(string path)
        {
            ServerConfig config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), JsonOptions) ?? new ServerConfig();
            if (config.Tokens.Any(t => string.IsNullOrEmpty(t.Id)))
            {
                for (int i = 0; i < config.Tokens.Count; i++)
                    if (string.IsNullOrEmpty(config.Tokens[i].Id)) config.Tokens[i] = config.Tokens[i] with { Id = NewId() };
                config.Save(path);
            }
            return config;
        }

        /// <summary>
        /// Saves the configuration, readable only by its owner where the file system has permissions
        /// </summary>
        public void Save(string path)
        {
            string json;
            lock (Tokens) json = JsonSerializer.Serialize(this, JsonOptions);
            WritePrivate(path, Encoding.UTF8.GetBytes(json));
        }

        /// <summary>
        /// Writes a file that only its owner may read (on Unix; Windows keeps the profile's permissions)
        /// </summary>
        internal static void WritePrivate(string path, byte[] content)
        {
            string temp = path + ".tmp";
            File.Delete(temp);
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(temp, content);
            }
            else
            {
                using FileStream stream = new FileStream(temp, new FileStreamOptions
                {
                    Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
                stream.Write(content);
            }
            File.Move(temp, path, true);
        }
    }
    /// <summary>
    /// The public rooms: how many at once (and per visitor's address, an IPv6 address with its /64), how many connections
    /// one address may hold, when a game nobody is in closes (a lobby nobody is in closes after the lobby's grace), the
    /// bots a new one gets, the address in its invite links (or the request's own), and Discord for the activity
    /// </summary>
    public sealed record RoomsConfig
    {
        public int MaxRooms { get; init; } = 4;
        public int MaxRoomsPerAddress { get; init; } = 2;
        public int MaxConnectionsPerAddress { get; init; } = 8;
        public int IdleMinutes { get; init; } = 5;
        public SeatKind DefaultBots { get; init; } = SeatKind.PIMCMedium;

        /// <summary>
        /// How many bot searches all rooms run at once, and how many of them Hard ones (two seconds on every core, with the
        /// biggest trees): a search waits for its turn beyond that, so however many rooms play, the CPU load and the trees'
        /// memory stay bounded
        /// </summary>
        public int MaxSearches { get; init; } = 2;
        public int MaxHardSearches { get; init; } = 1;

        /// <summary>
        /// The bot levels the hosts may pick, at least one: the admins switch levels off to spare the machine. A room on a
        /// level that goes off moves to the nearest lower level still on (or the lowest one on), the bots of a running game
        /// too. Set by the admins' page and saved with the configuration (replaced as a whole, never changed in place)
        /// </summary>
        public SeatKind[] BotLevels { get; set; } = [SeatKind.PIMCEasy, SeatKind.PIMCMedium, SeatKind.PIMCHard];

        /// <summary>
        /// No new rooms and no new games while set: running games go on, and open rooms still take newcomers. Set by the
        /// admins' page and saved with the configuration
        /// </summary>
        public bool Paused { get; set; }

        /// <summary>
        /// The address invite links start with (e.g. https://play.lanzenbrecher.de), or null for the one a page came from
        /// </summary>
        public string? PublicUrl { get; init; }

        /// <summary>
        /// The folder of the rooms' match log (MatchLog), relative to the configuration file's folder, or null for none
        /// </summary>
        public string? MatchLog { get; init; } = "matches";

        /// <summary>
        /// How many days after a game's end the match log keeps who played it (the names and the room's code); the game
        /// itself stays
        /// </summary>
        public int PlayerDataDays { get; init; } = 30;

        public DiscordConfig? Discord { get; init; }
    }

    /// <summary>
    /// The Discord app the activity belongs to: its ID (public), its secret (trades sign-in codes for tokens) and its bot's
    /// token (checks that a user is in an activity instance). The secrets live only in the server's configuration file.
    /// </summary>
    public sealed record DiscordConfig
    {
        public string ClientId { get; init; } = "";
        public string ClientSecret { get; init; } = "";
        public string BotToken { get; init; } = "";
        public string ApiBase { get; init; } = "https://discord.com/api";

        /// <summary>
        /// The origin of the activity's pages, which Discord's proxy serves under the app's own name
        /// </summary>
        public string Origin => $"https://{ClientId}.discordsays.com";
    }
}
