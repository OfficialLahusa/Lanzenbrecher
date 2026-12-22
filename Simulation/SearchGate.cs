namespace Simulation
{
    /// <summary>
    /// The bots' searches of all rooms at once: at most so many at a time, and of the Hard ones (two seconds on every core,
    /// with the biggest trees) fewer still. A search waits for its turn, so its game's next move comes a little later when
    /// the server is busy, and however many rooms play, the server searches no more than that at once: the CPU load and the
    /// memory of the search trees stay bounded (a room's tree goes before its turn does, see Match.SearchEnded). A move with
    /// nothing to judge, such as a roll, needs no turn (Match.NothingToJudge).
    /// </summary>
    public sealed class SearchGate
    {
        private readonly SemaphoreSlim _all, _hard;
        private readonly int _searches, _hardSearches;

        public SearchGate(int searches, int hardSearches)
        {
            if (searches < 1 || hardSearches < 1) throw new ArgumentOutOfRangeException(nameof(searches), "At least one search of each kind.");
            (_searches, _hardSearches) = (searches, Math.Min(hardSearches, searches));
            _all = new SemaphoreSlim(_searches, _searches);
            _hard = new SemaphoreSlim(_hardSearches, _hardSearches);
        }

        /// <summary>
        /// Whether a bot of the kind searches as a Hard one
        /// </summary>
        public static bool IsHard(SeatKind kind) => kind is SeatKind.MCTSHard or SeatKind.PIMCHard;

        /// <summary>
        /// A turn to search for a bot of the kind, freed when disposed, or null if cancelled while waiting for it
        /// </summary>
        public IDisposable? Enter(SeatKind kind, CancellationToken cancellation)
        {
            bool hard = IsHard(kind);
            try
            {
                // A Hard search waits for its own turn first, holding no turn of the others meanwhile
                if (hard) _hard.Wait(cancellation);
                try
                {
                    _all.Wait(cancellation);
                }
                catch (OperationCanceledException)
                {
                    if (hard) _hard.Release();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            return new Turn(this, hard);
        }

        /// <summary>
        /// The searches running now, and the Hard ones among them (or waiting for their second turn)
        /// </summary>
        public (int searches, int hard) Running => (_searches - _all.CurrentCount, _hardSearches - _hard.CurrentCount);

        private sealed class Turn(SearchGate gate, bool hard) : IDisposable
        {
            private int _done;

            public void Dispose()
            {
                // Once, however often it is disposed
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                gate._all.Release();
                if (hard) gate._hard.Release();
            }
        }
    }
}
