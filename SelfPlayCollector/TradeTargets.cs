using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SelfPlayCollector
{
    /// <summary>
    /// Settings of the trade targets, from the command line: SelfPlayCollector trade-targets RUN_DIRECTORY OUTPUT [options]
    /// </summary>
    public sealed record TradeTargetSettings
    {
        public required string RunDirectory { get; init; }
        public required string OutputDirectory { get; init; }

        /// <summary>
        /// Positions to record, drawn at random from the run's recorded positions where the actor could make an offer
        /// </summary>
        public int Positions { get; init; } = 20000;

        public string? ModelPath { get; init; }
        public InferenceProvider Provider { get; init; } = InferenceProvider.Auto;
        public int Nets { get; init; } = 2;
        public int BatchRows { get; init; } = 1024;

        /// <summary>
        /// Positions judged at once; their trades share the value net batches
        /// </summary>
        public int Concurrent { get; init; } = 32;

        /// <summary>
        /// Seed of the drawn positions
        /// </summary>
        public ulong Seed { get; init; } = 1;

        public const string Usage = """
            Usage: SelfPlayCollector trade-targets RUN_DIRECTORY OUTPUT [options]

            The data of a trade evaluation head: draws recorded positions of a self-play run where the player on turn could
            make an offer if free trade were on, and writes for each every trade an agent with a value function looks at
            (TradeOffers.OfferCandidates: up to three cards for three) with every partner who holds the asked cards, and
            the net's utility of every player before and after each trade (TradeDecisions.AfterTrade), into the folder
            OUTPUT, which must not exist or be empty:
              positions.csv      game, action, round, actor, first_row, rows per position (sorted by game and action)
              features.f32       per position the net's input features, float32
              hands.u8           per position every player's resource cards (4 x 5, seat and resource order), uint8
              base_values.f32    per position every player's utility without a trade (4), float32
              terms.i16          per row candidate index, partner seat, cards given (5), cards asked for (5), int16
              after_values.f32   per row every player's utility after the trade (4), float32
            All little-endian; metadata.json holds the settings, the net and the commit.

              --positions N            Positions drawn from the run (default 20000)
              --model PATH             Net (default: the deployed model)
              --nets N                 Net sessions evaluating batches in turn (default 2)
              --batch N                Most rows per net batch (default 1024)
              --concurrent N           Positions judged at once (default 32)
              --provider cpu|dml|cuda  Where the net runs (default: the GPU if available)
              --seed S                 Seed of the drawn positions (default 1)
            """;

        public static TradeTargetSettings Parse(string[] args)
        {
            if (args.Length < 2 || args[0].StartsWith("--") || args[1].StartsWith("--"))
                throw new ArgumentException("trade-targets needs a run directory and an output folder.");
            TradeTargetSettings settings = new() { RunDirectory = args[0], OutputDirectory = args[1] };
            for (int i = 2; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                int IntValue() => int.Parse(Value(), CultureInfo.InvariantCulture);
                settings = args[i] switch
                {
                    "--positions" => settings with { Positions = IntValue() },
                    "--model" => settings with { ModelPath = Value() },
                    "--nets" => settings with { Nets = IntValue() },
                    "--batch" => settings with { BatchRows = IntValue() },
                    "--concurrent" => settings with { Concurrent = IntValue() },
                    "--provider" => settings with
                    {
                        Provider = Value() switch
                        {
                            "cpu" => InferenceProvider.CPU,
                            "dml" => InferenceProvider.DirectML,
                            "cuda" => InferenceProvider.CUDA,
                            string other => throw new ArgumentException($"Unknown provider \"{other}\" (cpu, dml or cuda)."),
                        }
                    },
                    "--seed" => settings with { Seed = ulong.Parse(Value(), CultureInfo.InvariantCulture) },
                    _ => throw new ArgumentException($"Unknown option \"{args[i]}\"."),
                };
            }
            settings.Validate();
            return settings;
        }

        public void Validate()
        {
            if (Positions < 1) throw new ArgumentException("--positions must be at least 1.");
            if (Nets < 1) throw new ArgumentException("--nets must be at least 1.");
            if (BatchRows < 1) throw new ArgumentException("--batch must be at least 1.");
            if (Concurrent < 1) throw new ArgumentException("--concurrent must be at least 1.");
        }
    }

    /// <summary>
    /// The trade targets (see TradeTargetSettings.Usage): the positions are drawn in two passes over the run's games (which
    /// recorded positions allow an offer, then the drawn ones rebuilt), judged by many workers whose net rows share the
    /// batches, and written in blocks in the order of game and action, so the same settings give the same rows
    /// </summary>
    public static class TradeTargets
    {
        public const string PositionsFile = "positions.csv", FeaturesFile = "features.f32", HandsFile = "hands.u8", BaseValuesFile = "base_values.f32",
            TermsFile = "terms.i16", AfterValuesFile = "after_values.f32";
        public const string PositionHeader = "game,action,round,actor,first_row,rows";

        /// <summary>
        /// Columns of terms.i16: candidate index, partner seat, five resources given, five asked for
        /// </summary>
        public const int TermColumns = 12;

        // Positions judged and written together, so the output keeps its order without holding every position's rows
        private const int Block = 256;

        // A recorded position: its game and action index, the round and the deciding seat the run recorded, and the state
        // with free trade on (null in the first pass, which only asks whether an offer is possible)
        private sealed record Position(long Game, int Action, int Round, int Actor, GameState? State);

        // One position's output
        private sealed record Judged(float[] Features, byte[] Hands, float[] BaseValues, short[] Terms, float[] AfterValues, int Rows);

        /// <summary>
        /// Runs it and returns the number of positions written; an existing output with files in it is never overwritten
        /// </summary>
        public static int Run(TradeTargetSettings settings, TextWriter log)
        {
            settings.Validate();
            string output = settings.OutputDirectory;
            if (File.Exists(output) || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new IOException($"The output \"{Path.GetFullPath(output)}\" already exists.");

            List<Position> positions = DrawPositions(settings);
            log.WriteLine($"{positions.Count} positions drawn from {settings.RunDirectory}");

            string modelPath = settings.ModelPath != null ? Path.GetFullPath(settings.ModelPath) : StateValueNet.DefaultModelPath;
            StateValueNet[] nets = Enumerable.Range(0, settings.Nets)
                .Select(_ => new StateValueNet(modelPath, provider: settings.Provider, fixedBatchSize: settings.BatchRows)).ToArray();
            // Trades are judged on full positions, which a net of the view layout would see from one seat's view
            if (Vectorizers.For(nets[0], 0) is ViewVectorizer)
                throw new InvalidOperationException("The trade targets judge full positions: a net of the view layout can't evaluate them.");
            int dim = nets[0].InputDim;

            Directory.CreateDirectory(output);
            var stopwatch = Stopwatch.StartNew();
            long rows = 0;
            using (BatchingEvaluator evaluator = new(nets, settings.BatchRows))
            using (StreamWriter positionLines = new(new FileStream(Path.Combine(output, PositionsFile), FileMode.CreateNew, FileAccess.Write)))
            using (BinaryWriter features = Writer(output, FeaturesFile), hands = Writer(output, HandsFile), baseValues = Writer(output, BaseValuesFile),
                terms = Writer(output, TermsFile), afterValues = Writer(output, AfterValuesFile))
            {
                positionLines.WriteLine(PositionHeader);
                // One input buffer per worker for a full batch, reused across its positions
                var buffers = new System.Collections.Concurrent.ConcurrentBag<float[]>();
                for (int start = 0; start < positions.Count; start += Block)
                {
                    int count = Math.Min(Block, positions.Count - start);
                    Judged[] judged = new Judged[count];
                    int next = -1;
                    Exception? failure = null;
                    async Task Worker()
                    {
                        float[] buffer = buffers.TryTake(out float[]? reused) ? reused : new float[settings.BatchRows * dim];
                        IStateVectorizer vectorizer = Vectorizers.For(nets[0], 0);
                        int index;
                        while (Volatile.Read(ref failure) == null && (index = Interlocked.Increment(ref next)) < count)
                        {
                            try
                            {
                                judged[index] = await JudgeAsync(positions[start + index], evaluator, vectorizer, settings.BatchRows, buffer).ConfigureAwait(false);
                            }
                            catch (Exception e)
                            {
                                Interlocked.CompareExchange(ref failure, e, null);
                            }
                        }
                        buffers.Add(buffer);
                    }
                    Task.WaitAll(Enumerable.Range(0, Math.Min(settings.Concurrent, count)).Select(_ => Task.Run(Worker)).ToArray());
                    if (failure != null) throw new InvalidOperationException("A position's trades failed.", failure);

                    // The block in order
                    for (int i = 0; i < count; i++)
                    {
                        Position position = positions[start + i];
                        Judged result = judged[i];
                        positionLines.WriteLine(string.Join(',', position.Game, position.Action, position.Round, position.Actor, rows, result.Rows));
                        foreach (float value in result.Features) features.Write(value);
                        hands.Write(result.Hands);
                        foreach (float value in result.BaseValues) baseValues.Write(value);
                        foreach (short value in result.Terms) terms.Write(value);
                        foreach (float value in result.AfterValues) afterValues.Write(value);
                        rows += result.Rows;
                    }
                    log.Write($"\r{start + count}/{positions.Count} positions, {rows:N0} trades, {(start + count) / stopwatch.Elapsed.TotalSeconds:N0} positions/s   ");
                }
            }
            WriteMetadata(settings, modelPath, nets[0], dim, positions.Count, rows, stopwatch.Elapsed);
            log.WriteLine($"\r{positions.Count} positions with {rows:N0} trades judged in {stopwatch.Elapsed:hh\\:mm\\:ss}, written to {output}");
            return positions.Count;
        }

        private static BinaryWriter Writer(string directory, string name) =>
            new(new BufferedStream(new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write), 1 << 20));

        /// <summary>
        /// The trades an agent with a value function looks at for an offer, and the rows judged: per candidate in
        /// TradeOffers' order each recipient who holds the asked cards, in seat order, as ExpectedGains judges them
        /// </summary>
        internal static (List<(CardSet<ResourceCardType> give, CardSet<ResourceCardType> get)> candidates, List<(int candidate, int partner)> rows) Rows(GameState state, sbyte actor)
        {
            (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, actor);
            var rows = new List<(int candidate, int partner)>();
            for (int c = 0; c < candidates.Count; c++)
                for (int partner = 0; partner < state.Players.Length; partner++)
                    if ((recipients & 1 << partner) != 0 && state.Players[partner].ResourceCards.Contains(candidates[c].get))
                        rows.Add((c, partner));
            return (candidates, rows);
        }

        /// <summary>
        /// Every trade and partner of a position and the net's utilities before and after each, in batches of at most
        /// batchRows positions: the position itself first, then the position after each trade
        /// </summary>
        private static async Task<Judged> JudgeAsync(Position position, BatchingEvaluator evaluator, IStateVectorizer vectorizer, int batchRows, float[] buffer)
        {
            GameState state = position.State!;
            sbyte actor = (sbyte)position.Actor;
            (var candidates, var rows) = Rows(state, actor);

            int dim = vectorizer.FeatureDim, players = MCTSNode.PlayerCount, total = rows.Count + 1;
            float[] features = new float[dim];
            float[] utilities = new float[total * players];
            double[] utility = new double[players];
            for (int start = 0; start < total; start += batchRows)
            {
                int count = Math.Min(batchRows, total - start);
                for (int i = 0; i < count; i++)
                {
                    int s = start + i;
                    // The position itself, then the position after each trade with its partner
                    GameState judged = s == 0 ? state
                        : TradeDecisions.AfterTrade(state, actor, rows[s - 1].partner, candidates[rows[s - 1].candidate].give, candidates[rows[s - 1].candidate].get);
                    vectorizer.VectorizeInto(judged, buffer.AsSpan(i * dim, dim));
                }
                if (start == 0) buffer.AsSpan(0, dim).CopyTo(features);
                LeafValues values = await evaluator.EvaluateAsync(new DenseTensor<float>(buffer.AsMemory(0, count * dim), [count, dim]), withPlacements: false).ConfigureAwait(false);
                // Utilities as the agent judges trades (MCTSAgent.Utilities without placements): normalized win probabilities
                for (int i = 0; i < count; i++)
                {
                    MCTSSearch.LeafUtilities(values.WinProbabilities.AsSpan(i * players, players), default, 0, utility);
                    for (int p = 0; p < players; p++) utilities[(start + i) * players + p] = (float)utility[p];
                }
            }

            byte[] hands = new byte[players * 5];
            for (int p = 0; p < players; p++)
                for (int t = 0; t < 5; t++)
                    hands[p * 5 + t] = (byte)state.Players[p].ResourceCards.Get(CardTypeExtensions.ResourceTypes[t]);
            short[] terms = new short[rows.Count * TermColumns];
            for (int r = 0; r < rows.Count; r++)
            {
                (int c, int partner) = rows[r];
                terms[r * TermColumns] = (short)c;
                terms[r * TermColumns + 1] = (short)partner;
                for (int t = 0; t < 5; t++)
                {
                    terms[r * TermColumns + 2 + t] = (short)candidates[c].give.Get(CardTypeExtensions.ResourceTypes[t]);
                    terms[r * TermColumns + 7 + t] = (short)candidates[c].get.Get(CardTypeExtensions.ResourceTypes[t]);
                }
            }
            return new Judged(features, hands, utilities[..players], terms, utilities[players..], rows.Count);
        }

        /// <summary>
        /// The positions to judge: every recorded position where the actor could offer with free trade on, a seeded draw of
        /// them, rebuilt with free trade on and sorted by game and action
        /// </summary>
        private static List<Position> DrawPositions(TradeTargetSettings settings)
        {
            string directory = settings.RunDirectory;
            using JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "metadata.json")));
            bool centerDesert = metadata.RootElement.GetProperty("settings").GetProperty("center_desert").GetBoolean();
            if (metadata.RootElement.GetProperty("settings").GetProperty("hidden_information").GetBoolean())
                throw new InvalidOperationException("The trade targets judge full positions; this run was played under hidden information.");

            var records = new Dictionary<long, (ulong seed, int chunk, long offset, int length)>();
            foreach (string line in File.ReadLines(Path.Combine(directory, "games.csv")).Skip(1))
            {
                string[] f = line.Split(',');
                records[long.Parse(f[0], CultureInfo.InvariantCulture)] = (ulong.Parse(f[1], CultureInfo.InvariantCulture),
                    int.Parse(f[13], CultureInfo.InvariantCulture), long.Parse(f[14], CultureInfo.InvariantCulture), int.Parse(f[15], CultureInfo.InvariantCulture));
            }
            // game, action, round, actor of every recorded position
            var samples = new List<Position>();
            foreach (string line in File.ReadLines(Path.Combine(directory, "samples.csv")).Skip(1))
            {
                string[] f = line.Split(',', 6);
                samples.Add(new Position(long.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture),
                    int.Parse(f[3], CultureInfo.InvariantCulture), int.Parse(f[4], CultureInfo.InvariantCulture), null));
            }

            // First pass: which recorded positions allow an offer (no states kept); in the order of game and action, so the
            // draw doesn't depend on the threads
            var eligible = Replay(samples, records, directory, centerDesert, keep: false).OrderBy(p => p.Game).ThenBy(p => p.Action).ToList();
            Random random = new(Seeds.ToInt32(settings.Seed));
            var drawn = eligible.Select(p => (key: random.Next(), p)).OrderBy(x => x.key).ThenBy(x => x.p.Game).ThenBy(x => x.p.Action)
                .Take(settings.Positions).Select(x => x.p).ToList();
            // Second pass: the drawn ones with their states
            return Replay(drawn, records, directory, centerDesert, keep: true).OrderBy(p => p.Game).ThenBy(p => p.Action).ToList();
        }

        /// <summary>
        /// Replays the games of the given positions and returns those where the actor could make an offer with free trade on,
        /// with the state if asked
        /// </summary>
        private static List<Position> Replay(List<Position> samples, Dictionary<long, (ulong seed, int chunk, long offset, int length)> records,
            string directory, bool centerDesert, bool keep)
        {
            var byGame = samples.GroupBy(sample => sample.Game).ToArray();
            var found = new List<Position>[byGame.Length];
            try
            {
                Parallel.For(0, byGame.Length, g =>
                {
                    long game = byGame[g].Key;
                    if (!records.TryGetValue(game, out var record))
                        throw new InvalidOperationException($"Game {game} has positions but no line in games.csv.");
                    SaveFile saved = SelfPlayWriter.ReadRecord(directory, record.chunk, record.offset, record.length);
                    GameState state = SelfPlayGame.InitialState(record.seed, centerDesert);
                    var kept = new List<Position>();
                    int applied = 0;
                    foreach (Position sample in byGame[g].OrderBy(sample => sample.Action))
                    {
                        if (sample.Action > saved.PlayedActions.Count)
                            throw new InvalidOperationException($"Game {game}: the position at action {sample.Action} lies beyond the game's {saved.PlayedActions.Count} actions.");
                        while (applied < sample.Action) saved.PlayedActions[applied++].Apply(state);
                        // The replay must arrive where the run recorded the position
                        if (state.Turn.RoundCounter != sample.Round)
                            throw new InvalidOperationException($"Game {game}: action {sample.Action} replays to round {state.Turn.RoundCounter}, the run recorded round {sample.Round}.");
                        // The position as it would be with free trade on (the rule changes no feature)
                        GameState trading = new GameState(state);
                        trading.Settings.FreeTrade = true;
                        if (TradeOffers.OfferCandidates(trading, (sbyte)sample.Actor).recipients == 0) continue;
                        kept.Add(sample with { State = keep ? trading : null });
                    }
                    found[g] = kept;
                });
            }
            catch (AggregateException e)
            {
                // The first failed game's own exception, so the caller sees its message
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            }
            return found.SelectMany(kept => kept).ToList();
        }

        private static void WriteMetadata(TradeTargetSettings settings, string modelPath, StateValueNet net, int dim, int positions, long rows, TimeSpan elapsed)
        {
            string? version = typeof(TradeTargets).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            int plus = version?.IndexOf('+') ?? -1;
            var metadata = new
            {
                commit = plus >= 0 ? version![(plus + 1)..] : null,
                run = Path.GetFullPath(settings.RunDirectory),
                model = new { file = Path.GetFileName(modelPath), sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(modelPath))), provider = net.Provider.ToString() },
                feature_dim = dim,
                resources = CardTypeExtensions.ResourceTypes.Select(type => type.ToString()).ToArray(),
                term_columns = new[] { "candidate", "partner" }.Concat(CardTypeExtensions.ResourceTypes.Select(type => "give_" + type.ToString().ToLowerInvariant()))
                    .Concat(CardTypeExtensions.ResourceTypes.Select(type => "get_" + type.ToString().ToLowerInvariant())).ToArray(),
                utility = "normalized win probabilities, as MCTSAgent.Utilities without placements",
                settings = new
                {
                    positions = settings.Positions, nets = settings.Nets, batch_rows = settings.BatchRows, concurrent = settings.Concurrent,
                    seed = settings.Seed.ToString(CultureInfo.InvariantCulture), max_cards = 3,
                },
                result = new { positions, rows, seconds = Math.Round(elapsed.TotalSeconds, 1) },
            };
            File.WriteAllText(Path.Combine(settings.OutputDirectory, "metadata.json"), JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
