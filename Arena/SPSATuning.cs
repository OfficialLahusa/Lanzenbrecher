using Agents;
using Agents.Inference;
using Common;
using System.Collections.Concurrent;
using System.Globalization;

namespace Arena
{
    internal sealed record SPSASettings
    {
        /// <summary>
        /// The agent tuned: its values of the tuned options are the start, its other options stay
        /// </summary>
        public required AgentSpec Agent { get; init; }
        public required IReadOnlyList<TunedParameter> Parameters { get; init; }

        // Iterations per MCTS decision (a tuning needs an iteration budget: its games run at once)
        public long Iterations { get; init; } = 800;

        // Games played at once (null: as in a mirror duel of the agent against itself, see AgentSpec.GamesFor)
        public int? Parallel { get; init; }
        public int MaxPairs { get; init; } = 100_000;
        public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(2);

        // SPSA's shift of the sides and step per pair, on positions from 0 to 1 (see SPSA)
        public double Shift { get; init; } = 0.1;
        public double Step { get; init; } = 0.0006;

        // Pair n plays the maps of seed SeedBase + n, and the directions come from SeedBase too
        public int SeedBase { get; init; } = 30_000;

        public InferenceProvider Provider { get; init; } = InferenceProvider.Auto;

        public int GamesAtOnce => Math.Max(1, Math.Min(2 * MaxPairs, Parallel ?? AgentSpec.GamesFor(Agent.BatchFor(Iterations))));
    }

    /// <summary>
    /// A game of a tuning: the seats' agents in, the winner's name out (null without a winner) with a few words on the game
    /// for the log
    /// </summary>
    internal delegate string? TuningGame(int game, AgentSpec[] seats, CancellationToken cancellation, out string details);

    /// <summary>
    /// SPSA tuning of an agent's search options (see SPSA) in mirror games of the agent against itself: every pair of games
    /// plays one map twice, the plus side in seats 1 and 3, then in seats 2 and 4, against the minus side, both fixed when
    /// the pair's first game starts. Each finished pair updates the position, while other pairs are still being played with
    /// the sides they started with. Stops after MaxPairs or MaxDuration, and games still running then are cancelled and their
    /// pairs not counted. The log has a line per game, one per pair with its sides and the position after the update, and
    /// at the end the mean of the second half of the updates as the options to give the agent.
    /// </summary>
    internal sealed class SPSATuning(SPSASettings settings, TextWriter log, TuningGame? play = null)
    {
        private readonly object _lock = new();
        private readonly Dictionary<int, Pair> _pairs = [];
        private int _games, _failedGames;

        /// <summary>
        /// A pair's direction and its two sides (positions and agents), and the plus side's share of each game when played
        /// </summary>
        private sealed record Pair(int[] Direction, double[] PlusPosition, double[] MinusPosition, AgentSpec Plus, AgentSpec Minus)
        {
            public double?[] Scores { get; } = new double?[2];
        }

        /// <summary>
        /// The net calls of the merged leaf batches after the tuning (none with a stand-in for the games)
        /// </summary>
        public MergedLeaves Merged { get; private set; }

        /// <summary>
        /// The agent with the tuned options at the values of the given positions, under another name
        /// </summary>
        public static AgentSpec Side(AgentSpec agent, string name, IReadOnlyList<TunedParameter> parameters, IReadOnlyList<double> positions)
        {
            AgentSpec side = agent with { Name = name };
            for (int i = 0; i < parameters.Count; i++)
                side = parameters[i].Apply(side, parameters[i].ValueAt(positions[i]));
            return side;
        }

        /// <summary>
        /// The positions of the agent's own values of the tuned options (a value outside its range can't start)
        /// </summary>
        public static double[] StartOf(AgentSpec agent, IReadOnlyList<TunedParameter> parameters) => parameters.Select(parameter =>
        {
            double value = parameter.ValueIn(agent), position = parameter.PositionOf(value);
            return position is >= 0 and <= 1 ? position
                : throw new ArgumentException(FormattableString.Invariant($"The agent's {parameter.Option} {value} lies outside the range tuned, {parameter}."));
        }).ToArray();

        /// <summary>
        /// Tunes until MaxPairs pairs are played or MaxDuration has passed and returns the SPSA with its updates
        /// </summary>
        public SPSA Run(CancellationToken cancellation = default)
        {
            IReadOnlyList<TunedParameter> parameters = settings.Parameters;
            var spsa = new SPSA(parameters, StartOf(settings.Agent, parameters), settings.Shift, settings.Step, settings.SeedBase);
            int parallel = settings.GamesAtOnce;
            // Without a stand-in the games are played: every side searches with the agent's net, the leaf batches merged across games
            SideNets? nets = play == null ? AgentSpec.Nets(settings.Agent, settings.Agent, settings.Provider, settings.Iterations, parallel).challenger : null;
            TuningGame game = play ?? RealGame(nets!);

            Write($"[spsa] {settings.Agent}, tuning {string.Join(", ", parameters)}; start {Values(spsa.Start)}; shift {Number(settings.Shift)} and step "
                + $"{Number(settings.Step)} on positions from 0 to 1; {settings.Iterations} iterations per decision, {parallel} games at once"
                + (nets != null ? MergedLeaves.Describe(nets, nets) : "")
                + $"; maps and directions from seed {settings.SeedBase}; at most {settings.MaxPairs} pairs and {settings.MaxDuration.TotalMinutes:F0} min");

            // The searches print every decision, the tuning's lines go to the log
            TextWriter console = Console.Out;
            if (play == null) Console.SetOut(TextWriter.Null);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            stop.CancelAfter(settings.MaxDuration);
            try
            {
                var queue = new ConcurrentQueue<int>(Enumerable.Range(0, 2 * settings.MaxPairs));
                // Dedicated threads: the searches block on their evaluations, which would starve the thread pool
                var threads = Enumerable.Range(0, parallel).Select(_ => new Thread(() =>
                {
                    while (!stop.IsCancellationRequested && queue.TryDequeue(out int index))
                    {
                        try
                        {
                            Pair pair = PairOf(index / 2, spsa);
                            // The plus side in seats 1 and 3 in the pair's first game, in seats 2 and 4 in its second
                            AgentSpec[] seats = index % 2 == 0 ? [pair.Plus, pair.Minus, pair.Plus, pair.Minus] : [pair.Minus, pair.Plus, pair.Minus, pair.Plus];
                            string? winner = game(index, seats, stop.Token, out string details);
                            Record(index, pair, winner, details, spsa);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception e)
                        {
                            Interlocked.Increment(ref _failedGames);
                            Write($"game {index + 1} failed: {e.Message}");
                        }
                    }
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
            }
            finally
            {
                if (play == null) Console.SetOut(console);
                if (nets != null) Merged = MergedLeaves.Close(nets, nets);
            }

            if (Merged.Calls > 0) Write($"merged leaf batches: {Merged}");
            string reason = cancellation.IsCancellationRequested ? "cancelled" : stop.IsCancellationRequested ? "time limit" : "all pairs played";
            double[] mean = spsa.MeanOfSecondHalf();
            (int from, int to) = spsa.SecondHalf;
            string failed = _failedGames > 0 ? $" | {_failedGames} game{(_failedGames == 1 ? "" : "s")} failed" : "";
            Write($"{reason}: {_games} games, {spsa.Updates} pairs | now {Values(spsa.Position)} | "
                + (spsa.Updates > 0 ? $"mean of updates {from}-{to}: {Values(mean)}" : "no pair finished, the start stays") + failed);
            Write($"tuned options: {string.Join("=", parameters.Select((parameter, i) => parameter.OptionAt(parameter.ValueAt(mean[i]))))}");
            return spsa;
        }

        // The pair's sides, fixed by its first game from the position then (the second game plays the same)
        private Pair PairOf(int pair, SPSA spsa)
        {
            lock (_lock)
            {
                if (_pairs.TryGetValue(pair, out Pair? known)) return known;
                int[] direction = spsa.Direction(pair);
                (double[] plus, double[] minus) = spsa.Sides(direction);
                return _pairs[pair] = new Pair(direction, plus, minus,
                    Side(settings.Agent, $"{settings.Agent.Name}+", settings.Parameters, plus), Side(settings.Agent, $"{settings.Agent.Name}-", settings.Parameters, minus));
            }
        }

        private void Record(int game, Pair pair, string? winner, string details, SPSA spsa)
        {
            lock (_lock)
            {
                _games++;
                Write($"game {game + 1} ({_games} done): seats {(game % 2 == 0 ? "+ - + -" : "- + - +")}, winner {winner ?? "none"}, {details}");
                // The plus side's share of the game: a game without a winner counts half for each side
                pair.Scores[game % 2] = winner == pair.Plus.Name ? 1 : winner == pair.Minus.Name ? 0 : 0.5;
                if (pair.Scores[0] is not double first || pair.Scores[1] is not double second) return;

                double score = (first + second) / 2;
                spsa.Update(pair.Direction, score);
                _pairs.Remove(game / 2);
                Write($"pair {game / 2 + 1}: + {Values(pair.PlusPosition)}, - {Values(pair.MinusPosition)}, + scored {Number(score)} | update {spsa.Updates}: {Values(spsa.Position)}");
            }
        }

        /// <summary>
        /// A game's start on the calling thread: the map, and the dice and cards the thread draws from then on, from the
        /// pair's seed, the same in both games of a pair (as in MirrorDuel), no trades between players
        /// </summary>
        internal GameState NewGame(int game)
        {
            Utils.Random.SeedCurrentThread(settings.SeedBase + game / 2);
            var state = new GameState(MapGenerator.GenerateRandomClassic(), 4);
            state.Settings.FreeTrade = false;
            return state;
        }

        // The game of a seat list, from its start (NewGame) to the end
        private TuningGame RealGame(SideNets nets) => (int game, AgentSpec[] seats, CancellationToken cancellation, out string details) =>
        {
            GameState state = NewGame(game);
            GameState start = state;
            Agent[] agents = Seating.Create(4, seat => seats[seat].Create((sbyte)seat, start, nets.Net, settings.Iterations, 0, nets.Leaves,
                $"{game + 1}", settings.SeedBase + game), settings.SeedBase + game, Write);
            try
            {
                string? winner = MirrorDuel.Play(state, agents, seats, cancellation, out double seconds);
                details = FormattableString.Invariant($"VP {string.Join("/", state.Players.Select(p => p.VictoryPoints.Total))}, {state.Turn.RoundCounter} rounds, {seconds:F0}s");
                return winner;
            }
            finally
            {
                Seating.Close(agents, settings.SeedBase + game, Write);
            }
        };

        // The tuned options' values at positions, e.g. "c 1.414 pt 1 f 0.1"
        private string Values(double[] positions) =>
            string.Join(" ", settings.Parameters.Select((parameter, i) => $"{parameter.Option} {parameter.ValueAt(positions[i]).ToString("0.####", CultureInfo.InvariantCulture)}"));

        private static string Number(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

        private void Write(string line)
        {
            lock (log)
            {
                log.WriteLine($"{DateTime.Now:HH:mm} {line}");
                log.Flush();
            }
        }
    }
}
