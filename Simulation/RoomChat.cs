using System.Text;
using System.Text.Json.Nodes;

namespace Simulation
{
    /// <summary>
    /// A line of a room's chat: a member's message (with their name and seat as they were then, a watcher without a seat)
    /// or the server's announcement
    /// </summary>
    public sealed record ChatLine(string Kind, string? Member, string Name, int? Seat, string Text, DateTime At)
    {
        public const string Player = "player", Announcement = "announcement";

        public JsonObject ToJson() => new()
        {
            ["kind"] = Kind,
            ["member"] = Member,
            ["name"] = Name,
            ["seat"] = Seat,
            ["text"] = Text,
            ["at"] = At.ToUniversalTime().ToString("O"),
        };

        /// <summary>
        /// A line as the server sends it (ToJson)
        /// </summary>
        public static ChatLine Parse(JsonNode json) => new((string?)json["kind"] ?? Player, (string?)json["member"], (string?)json["name"] ?? "",
            (int?)json["seat"], (string?)json["text"] ?? "", DateTime.Parse((string?)json["at"] ?? "2000-01-01T00:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime());

        /// <summary>
        /// The message a page or client gets: {"type": "chat", "messages": [...]}, oldest first
        /// </summary>
        public static string Message(IEnumerable<ChatLine> lines, bool backlog = false)
        {
            JsonObject message = new() { ["type"] = "chat", ["messages"] = new JsonArray([.. lines.Select(l => (JsonNode)l.ToJson())]) };
            // The recent lines a newcomer gets, which came before (an announcement among them isn't news any more)
            if (backlog) message["backlog"] = true;
            return message.ToJsonString();
        }
    }

    /// <summary>
    /// A room's chat: what its members say, live to everyone in the room. Only the recent lines are kept, in memory, for
    /// those who join later or come back; nothing is written anywhere, and the lines go with the room. A member who sends
    /// too fast is held back for a moment. Thread-safe.
    /// </summary>
    public sealed class RoomChat
    {
        public const int MaxLength = 200, MaxAnnouncementLength = 300, Backlog = 50, Burst = 5;

        /// <summary>
        /// How long until a member may send one more message after a burst
        /// </summary>
        public static readonly TimeSpan Refill = TimeSpan.FromSeconds(1);

        private readonly object _lock = new();
        private readonly List<ChatLine> _lines = [];
        // Each member's allowance: messages they may still send, and when it was last counted
        private readonly Dictionary<string, (double left, DateTime at)> _allowance = [];

        /// <summary>
        /// A message as it is shown: line breaks, tabs and other controls as spaces (or dropped), the marks that turn text
        /// around dropped, runs of spaces as one, trimmed
        /// </summary>
        public static string Clean(string? text)
        {
            if (text == null) return "";
            StringBuilder clean = new(text.Length);
            foreach (char c in text)
            {
                // The embedding, override and isolate marks of bidirectional text
                if (c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') continue;
                if (char.IsControl(c))
                {
                    if (char.IsWhiteSpace(c)) clean.Append(' ');
                    continue;
                }
                clean.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }
            string spaced = clean.ToString();
            while (spaced.Contains("  ")) spaced = spaced.Replace("  ", " ");
            return spaced.Trim();
        }

        /// <summary>
        /// A member's message: the line everyone gets, or why it was refused (nothing in it, too long, sent too fast)
        /// </summary>
        public (ChatLine? line, string? refusal) Say(string member, string name, int? seat, string? text, DateTime now)
        {
            string clean = Clean(text);
            if (clean.Length == 0) return (null, "Write something first.");
            if (clean.Length > MaxLength) return (null, $"A message has at most {MaxLength} characters.");
            lock (_lock)
            {
                (double left, DateTime at) = _allowance.TryGetValue(member, out var known) ? known : (Burst, now);
                left = Math.Min(Burst, left + (now - at).TotalSeconds / Refill.TotalSeconds);
                if (left < 1)
                {
                    _allowance[member] = (left, now);
                    return (null, "You're sending messages too fast. Wait a moment.");
                }
                _allowance[member] = (left - 1, now);
                ChatLine line = new(ChatLine.Player, member, name, seat, clean, now);
                Keep(line);
                return (line, null);
            }
        }

        /// <summary>
        /// Why an announcement can't go out (nothing in it, too long), or null
        /// </summary>
        public static string? CheckAnnouncement(string? text)
        {
            string clean = Clean(text);
            if (clean.Length == 0) return "Write something first.";
            return clean.Length > MaxAnnouncementLength ? $"An announcement has at most {MaxAnnouncementLength} characters." : null;
        }

        /// <summary>
        /// The server's announcement in this room (checked with CheckAnnouncement before)
        /// </summary>
        public ChatLine Announce(string text, DateTime now)
        {
            ChatLine line = new(ChatLine.Announcement, null, "Server", null, Clean(text), now);
            lock (_lock) Keep(line);
            return line;
        }

        /// <summary>
        /// The recent lines, oldest first
        /// </summary>
        public IReadOnlyList<ChatLine> Recent
        {
            get { lock (_lock) return [.. _lines]; }
        }

        private void Keep(ChatLine line)
        {
            _lines.Add(line);
            if (_lines.Count > Backlog) _lines.RemoveRange(0, _lines.Count - Backlog);
        }
    }
}
