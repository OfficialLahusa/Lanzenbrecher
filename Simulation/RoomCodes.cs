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

        public static string New() => string.Create(Length, 0, (code, _) =>
        {
            for (int i = 0; i < code.Length; i++) code[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        });

        /// <summary>
        /// The code in a text as typed or taken from a link (either case, spaces around it), or null if it isn't one
        /// </summary>
        public static string? Normalize(string? text)
        {
            string? code = text?.Trim().ToUpperInvariant();
            return code is { Length: Length } && code.All(c => Alphabet.Contains(c)) ? code : null;
        }
    }
}
