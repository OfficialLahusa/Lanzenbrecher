namespace Common
{
    /// <summary>
    /// Random numbers from a 32-bit seed that the page computes alike (Mulberry32, Web/src/mapgen.js), for maps whose
    /// preview a page draws itself: the same seed gives the same numbers in both, bit for bit. Not for anything secret.
    /// </summary>
    public sealed class SeededRandom(uint seed)
    {
        private uint _state = seed;

        /// <summary>
        /// The next 32 random bits
        /// </summary>
        public uint Next()
        {
            unchecked
            {
                _state += 0x6D2B79F5;
                uint t = _state;
                t = (t ^ (t >> 15)) * (1 | t);
                t = (t + (t ^ (t >> 7)) * (61 | t)) ^ t;
                return t ^ (t >> 14);
            }
        }

        /// <summary>
        /// A number from 0 to n - 1: the next 32 bits scaled to n (the page's floor(bits / 2^32 * n), which is exact)
        /// </summary>
        public int Below(int n) => (int)(((ulong)Next() * (ulong)n) >> 32);
    }
}
