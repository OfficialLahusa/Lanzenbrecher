using System.Security.Cryptography;

namespace Simulation
{
    /// <summary>
    /// The codes that name a room in its invite link (play.lanzenbrecher.de/K7QX4): five letters and digits, leaving out the
    /// ones easily mixed up (0 and O, 1, I and L), so a code read out in a voice chat comes through. 31^5, about 29 million
    /// codes, drawn at random: with a handful of rooms open, a guessed code almost never finds one, and wrong codes count as
    /// failed logins.
    /// </summary>
    public static class RoomCodes
    {
        public const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
        public const int Length = 5;

        /// <summary>
        /// The server's own paths that read as a code ("/match"): never drawn, so a room's link never leads there
        /// </summary>
        internal static readonly IReadOnlySet<string> Reserved = new[] { Protocol.Path, Protocol.WebPath, SimulationServer.RoomPath, "/admin" }
            .Select(path => Normalize(path[1..])).OfType<string>().ToHashSet();

        public static string New() => New(RandomNumberGenerator.GetInt32);

        /// <summary>
        /// A code from the given draws (an index below the alphabet's length each), drawn again while it is reserved
        /// </summary>
        internal static string New(Func<int, int> draw)
        {
            while (true)
            {
                char[] code = new char[Length];
                for (int i = 0; i < code.Length; i++) code[i] = Alphabet[draw(Alphabet.Length)];
                string text = new(code);
                if (!Reserved.Contains(text)) return text;
            }
        }

        /// <summary>
        /// The code in a text as typed or taken from a link (either case, spaces around it), or null if it isn't one
        /// </summary>
        public static string? Normalize(string? text)
        {
            string? code = text?.Trim().ToUpperInvariant();
            return code is { Length: Length } && code.All(c => Alphabet.Contains(c)) ? code : null;
        }

        /// <summary>
        /// A text that shows a room's code (its title, its link), with the code as stars while it is hidden (on a stream)
        /// </summary>
        public static string Mask(string text, string code, bool hidden) => hidden && code.Length > 0 ? text.Replace(code, new string('*', code.Length)) : text;

        /// <summary>
        /// Whether a room's code is hidden: by the setting, except in a public game, whose code the start pages list anyway
        /// (before the room's first view, by the setting alone)
        /// </summary>
        public static bool Hidden(bool setting, RoomInfo? room) => setting && room?.Public != true;
    }
}
