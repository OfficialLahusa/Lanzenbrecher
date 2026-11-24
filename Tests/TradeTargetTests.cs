using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using SelfPlayCollector;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using static Tests.FreeTradeTests;

namespace Tests
{
    /// <summary>
    /// The data of a trade evaluation head (SelfPlayCollector trade-targets): the trades an agent with a value function
    /// judges for an offer (TradeOffers.OfferCandidates), and a run's recorded positions with every such trade and partner,
    /// checked against the games replayed from their save files and the net run on each position directly
    /// </summary>
    public class TradeTargetTests
    {
        private const ResourceCardType Lumber = ResourceCardType.Lumber, Brick = ResourceCardType.Brick, Ore = ResourceCardType.Ore;

        private static string Terms((CardSet<ResourceCardType> give, CardSet<ResourceCardType> get) terms) =>
            string.Concat(CardTypeExtensions.ResourceTypes.Select(type => $"{type.GetAbbreviation()}{terms.give.Get(type)}")) + ">"
            + string.Concat(CardTypeExtensions.ResourceTypes.Select(type => $"{type.GetAbbreviation()}{terms.get.Get(type)}"));

        [Fact]
        public void TheTradesJudgedForAnOfferAreEveryTradeOfTheHandToEveryoneNotAboutToWin()
        {
            (GameState state, sbyte active) = MainPhase(seed: 3);
            CardSet<ResourceCardType> hand = Cards((Lumber, 3), (Brick, 1), (Ore, 1));
            state.Players[active].ResourceCards = hand;

            // Every trade up to three cards a side the hand can pay, in the order TradeOffers lists them, to all three others
            (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, active);
            Assert.Equal(To(Seat(active, 1), Seat(active, 2), Seat(active, 3)), recipients);
            Assert.Equal(TradeOffers.Candidates(hand, false, false, false, 3).Select(Terms), candidates.Select(Terms));
            Assert.True(candidates.Count > 100, "up to three cards a side");

            // An agent with a value function offers one of them, to the same players
            Func<IReadOnlyList<GameState>, double[]> handValues = states =>
                states.SelectMany(s => s.Players.Select(p => (double)TradeDecisions.HandValue(p.ResourceCards))).ToArray();
            var offer = new TradeOffers().Decide(new GameState(state), active, _ => [new GameState(state)], handValues);
            Assert.NotNull(offer);
            Assert.Equal(recipients, offer.Recipients);
            Assert.Contains(Terms((offer.Give, offer.Get)), candidates.Select(Terms));

            // A player about to win by its public points gets none, hidden victory point cards don't count
            GameState leader = new GameState(state);
            leader.Players[Seat(active, 2)].VictoryPoints.SettlementPoints = 8;
            leader.Players[Seat(active, 3)].VictoryPoints.SettlementPoints = 6;
            leader.Players[Seat(active, 3)].VictoryPoints.DevelopmentCardPoints = 3;
            Assert.Equal(To(Seat(active, 1), Seat(active, 3)), TradeOffers.OfferCandidates(leader, active).recipients);

            // Nothing where no offer can be made: without the rule, before the roll, off turn, with free roads to place, when
            // about to win, when everyone else is, with an empty hand
            GameState off = new GameState(state);
            off.Settings.FreeTrade = false;
            GameState roll = new GameState(state);
            roll.Turn.MustRoll = true;
            GameState roads = new GameState(state);
            roads.Players[active].BuildingStock.FreeRoads = 1;
            GameState winning = new GameState(state);
            winning.Players[active].VictoryPoints.SettlementPoints = 8;
            GameState alone = new GameState(state);
            for (int offset = 1; offset < 4; offset++) alone.Players[Seat(active, offset)].VictoryPoints.SettlementPoints = 8;
            GameState empty = new GameState(state);
            empty.Players[active].ResourceCards = new CardSet<ResourceCardType>();
            foreach ((string name, GameState position, sbyte seat) in new[] { ("rule off", off, active), ("before the roll", roll, active),
                ("off turn", state, Seat(active, 1)), ("free roads", roads, active), ("about to win", winning, active),
                ("everyone about to win", alone, active), ("empty hand", empty, active) })
            {
                (byte none, var nothing) = TradeOffers.OfferCandidates(position, seat);
                Assert.True(none == 0 && nothing.Count == 0, name);
            }
        }

        [Fact]
        public void ARowIsEveryRecipientWhoHoldsTheAskedCardsForEveryCandidate()
        {
            (GameState state, sbyte active) = MainPhase(seed: 5);
            state.Players[active].ResourceCards = Cards((Lumber, 2), (Ore, 1));
            sbyte leader = Seat(active, 1), poor = Seat(active, 2), other = Seat(active, 3);
            // A player about to win takes no offer; one without cards takes none it can't pay
            state.Players[leader].VictoryPoints.SettlementPoints = 8;
            state.Players[poor].ResourceCards = Cards((Brick, 1));

            (var candidates, var rows) = TradeTargets.Rows(state, active);
            var expected = new List<(int, int)>();
            for (int c = 0; c < candidates.Count; c++)
            {
                foreach (sbyte partner in new[] { poor, other })
                    if (state.Players[partner].ResourceCards.Contains(candidates[c].get)) expected.Add((c, partner));
            }
            Assert.Equal(expected.OrderBy(r => r.Item1).ThenBy(r => r.Item2), rows);
            Assert.Contains(rows, r => r.partner == poor);
            Assert.DoesNotContain(rows, r => r.partner == leader || r.partner == active);
        }

        [Fact]
        public void CommandLineReadsTheOptionsAndRejectsBadValues()
        {
            TradeTargetSettings defaults = TradeTargetSettings.Parse(["run", "out"]);
            Assert.Equal("run", defaults.RunDirectory);
            Assert.Equal("out", defaults.OutputDirectory);
            Assert.Equal(20000, defaults.Positions);
            Assert.Equal(1UL, defaults.Seed);

            TradeTargetSettings set = TradeTargetSettings.Parse(["run", "out", "--positions", "50", "--model", "net.onnx", "--provider", "cpu",
                "--nets", "3", "--batch", "512", "--concurrent", "4", "--seed", "9"]);
            Assert.Equal((50, "net.onnx", InferenceProvider.CPU, 3, 512, 4, 9UL),
                (set.Positions, set.ModelPath, set.Provider, set.Nets, set.BatchRows, set.Concurrent, set.Seed));

            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run"]));
            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run", "--positions", "5"]));
            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run", "out", "--positions", "0"]));
            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run", "out", "--batch", "0"]));
            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run", "out", "--provider", "tpu"]));
            Assert.Throws<ArgumentException>(() => TradeTargetSettings.Parse(["run", "out", "--colour", "red"]));
        }

        [Fact]
        public void EveryTradeAndPartnerOfARecordedPositionComesWithTheNetsValueAfterIt()
        {
            string modelPath = TestUtil.FixturePath("ValueNet", "placements_tiny.onnx");
            string root = Path.Combine(Path.GetTempPath(), "lanzenbrecher-tradetargets-" + Guid.NewGuid().ToString("N"));
            try
            {
                SelfPlaySettings settings = new()
                {
                    Games = 3, ConcurrentGames = 3, LeavesPerBatch = 8, FullIterations = 16, FastIterations = 8, FullSearchProbability = 1,
                    TemperatureMoves = 10, MaxActions = 400, ModelPath = modelPath, Nets = 1, BatchRows = 64, Provider = InferenceProvider.CPU,
                    Seed = 21, OutputDirectory = root, Name = "run",
                };
                SelfPlayCollector.SelfPlayCollector collector = new(settings, TextWriter.Null);
                Assert.Equal(0, collector.Collect().Errors);
                string directory = collector.RunDirectory;
                var games = ReadCSV(Path.Combine(directory, "games.csv")).ToDictionary(game => game["game"]);
                var samples = ReadCSV(Path.Combine(directory, "samples.csv"));

                // Every recorded position, replayed, with free trade switched on: those where the actor on turn could offer
                var eligible = new HashSet<(long game, int action)>();
                foreach (var sample in samples)
                {
                    GameState state = Replay(directory, games[sample["game"]], int.Parse(sample["action"]), settings.CenterDesert);
                    state.Settings.FreeTrade = true;
                    if (TradeOffers.OfferCandidates(state, (sbyte)int.Parse(sample["actor"])).candidates.Count > 0)
                        eligible.Add((long.Parse(sample["game"]), int.Parse(sample["action"])));
                }
                Assert.True(eligible.Count > 30, $"only {eligible.Count} positions where an offer was possible");

                string output = Path.Combine(root, "trades");
                TradeTargetSettings targets = TradeTargetSettings.Parse([directory, output, "--positions", "25", "--model", modelPath, "--provider", "cpu",
                    "--nets", "1", "--batch", "64", "--concurrent", "4", "--seed", "3"]);
                Assert.Equal(25, TradeTargets.Run(targets, TextWriter.Null));

                StateValueNet net = new StateValueNet(modelPath, provider: InferenceProvider.CPU);
                IStateVectorizer vectorizer = Vectorizers.For(net, 0);
                int dim = vectorizer.FeatureDim;
                var positions = ReadCSV(Path.Combine(output, TradeTargets.PositionsFile));
                float[] features = ReadFloats(Path.Combine(output, TradeTargets.FeaturesFile));
                byte[] hands = File.ReadAllBytes(Path.Combine(output, TradeTargets.HandsFile));
                float[] baseValues = ReadFloats(Path.Combine(output, TradeTargets.BaseValuesFile));
                short[] terms = ReadShorts(Path.Combine(output, TradeTargets.TermsFile));
                float[] afterValues = ReadFloats(Path.Combine(output, TradeTargets.AfterValuesFile));
                Assert.Equal(25, positions.Count);
                Assert.Equal(25 * dim, features.Length);
                Assert.Equal(25 * 4 * 5, hands.Length);
                Assert.Equal(25 * 4, baseValues.Length);
                long rows = positions.Sum(p => long.Parse(p["rows"]));
                Assert.Equal(rows * TradeTargets.TermColumns, terms.Length);
                Assert.Equal(rows * 4, afterValues.Length);

                // Drawn from the eligible positions only, each once, sorted by game and action
                var keys = positions.Select(p => (long.Parse(p["game"]), int.Parse(p["action"]))).ToList();
                Assert.All(keys, key => Assert.Contains(key, eligible));
                Assert.Equal(keys.Count, keys.Distinct().Count());
                Assert.Equal(keys.OrderBy(k => k.Item1).ThenBy(k => k.Item2), keys);
                // At random, not the first ones of the run
                Assert.NotEqual(eligible.OrderBy(k => k.game).ThenBy(k => k.action).Take(25), keys);

                long first = 0;
                bool someTradeMatters = false;
                for (int p = 0; p < positions.Count; p++)
                {
                    var position = positions[p];
                    GameState original = Replay(directory, games[position["game"]], int.Parse(position["action"]), settings.CenterDesert);
                    GameState state = new GameState(original);
                    state.Settings.FreeTrade = true;
                    sbyte actor = (sbyte)int.Parse(position["actor"]);
                    Assert.Equal(state.Turn.PlayerIndex, actor);
                    Assert.Equal(state.Turn.RoundCounter, int.Parse(position["round"]));
                    Assert.Equal(first, long.Parse(position["first_row"]));

                    // The features the net sees, which the switched-on rule doesn't change, and every player's hand
                    float[] expected = new float[dim], plain = new float[dim];
                    vectorizer.VectorizeInto(state, expected);
                    vectorizer.VectorizeInto(original, plain);
                    Assert.Equal(plain, expected);
                    Assert.Equal(expected, features.AsSpan(p * dim, dim).ToArray());
                    for (int seat = 0; seat < 4; seat++)
                        for (int t = 0; t < 5; t++)
                            Assert.Equal(state.Players[seat].ResourceCards.Get(CardTypeExtensions.ResourceTypes[t]), hands[(p * 4 + seat) * 5 + t]);

                    // The rows: per candidate in TradeOffers' order, each recipient who holds the asked cards, in seat order
                    (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, actor);
                    var expectedRows = new List<(int candidate, int partner)>();
                    for (int c = 0; c < candidates.Count; c++)
                        for (int partner = 0; partner < 4; partner++)
                            if ((recipients & 1 << partner) != 0 && state.Players[partner].ResourceCards.Contains(candidates[c].get))
                                expectedRows.Add((c, partner));
                    Assert.Equal(expectedRows.Count, int.Parse(position["rows"]));

                    // The net's values before and after each trade, as the agent's utilities
                    var after = expectedRows.Select(r => TradeDecisions.AfterTrade(state, actor, r.partner, candidates[r.candidate].give, candidates[r.candidate].get)).ToList();
                    double[] direct = Utilities(net, vectorizer, [state, .. after]);
                    for (int i = 0; i < 4; i++) Assert.Equal(direct[i], baseValues[p * 4 + i], 5);
                    for (int r = 0; r < expectedRows.Count; r++)
                    {
                        long row = first + r;
                        (int c, int partner) = expectedRows[r];
                        Assert.Equal(c, terms[row * TradeTargets.TermColumns]);
                        Assert.Equal(partner, terms[row * TradeTargets.TermColumns + 1]);
                        for (int t = 0; t < 5; t++)
                        {
                            ResourceCardType type = CardTypeExtensions.ResourceTypes[t];
                            Assert.Equal((int)candidates[c].give.Get(type), terms[row * TradeTargets.TermColumns + 2 + t]);
                            Assert.Equal((int)candidates[c].get.Get(type), terms[row * TradeTargets.TermColumns + 7 + t]);
                        }
                        for (int i = 0; i < 4; i++) Assert.Equal(direct[(r + 1) * 4 + i], afterValues[row * 4 + i], 5);
                    }

                    // What the agent judges in one world, rebuilt from the file by its rule, is what TradeOffers computes
                    double[] judged = TradeOffers.ExpectedGains([state], actor, recipients, candidates, states => Utilities(net, vectorizer, states));
                    double[] fromFile = new double[candidates.Count];
                    for (int r = 0; r < expectedRows.Count; r++)
                    {
                        long row = first + r;
                        int c = terms[row * TradeTargets.TermColumns], partner = terms[row * TradeTargets.TermColumns + 1];
                        double gain = afterValues[row * 4 + actor] - baseValues[p * 4 + actor], partnerGain = afterValues[row * 4 + partner] - baseValues[p * 4 + partner];
                        if (partnerGain > TradeDecisions.ValueMargin && gain > TradeDecisions.ValueMargin && gain > fromFile[c]) fromFile[c] = gain;
                    }
                    for (int c = 0; c < candidates.Count; c++) Assert.Equal(judged[c], fromFile[c], 5);
                    someTradeMatters |= judged.Any(g => g > 0);
                    first += expectedRows.Count;
                }
                Assert.True(someTradeMatters, "no trade is worth anything, so the gains go untested");

                // The settings, the net and the counts beside the data; an existing output is never overwritten
                using (JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "metadata.json"))))
                {
                    JsonElement result = metadata.RootElement.GetProperty("result");
                    Assert.Equal(25, result.GetProperty("positions").GetInt32());
                    Assert.Equal(rows, result.GetProperty("rows").GetInt64());
                    Assert.Equal(dim, metadata.RootElement.GetProperty("feature_dim").GetInt32());
                    Assert.Equal(64, metadata.RootElement.GetProperty("model").GetProperty("sha256").GetString()!.Length);
                }
                Assert.Throws<IOException>(() => TradeTargets.Run(targets, TextWriter.Null));

                // The same settings draw the same positions; more positions than there are take them all
                string again = Path.Combine(root, "again");
                TradeTargets.Run(targets with { OutputDirectory = again }, TextWriter.Null);
                Assert.Equal(File.ReadAllBytes(Path.Combine(output, TradeTargets.TermsFile)), File.ReadAllBytes(Path.Combine(again, TradeTargets.TermsFile)));
                string all = Path.Combine(root, "all");
                Assert.Equal(eligible.Count, TradeTargets.Run(targets with { OutputDirectory = all, Positions = 100000 }, TextWriter.Null));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        // The agent's utilities (normalized win probabilities) of each position, the net run on them directly
        private static double[] Utilities(StateValueNet net, IStateVectorizer vectorizer, IReadOnlyList<GameState> states)
        {
            int dim = vectorizer.FeatureDim;
            double[] utilities = new double[states.Count * 4];
            float[] row = new float[dim];
            for (int s = 0; s < states.Count; s++)
            {
                vectorizer.VectorizeInto(states[s], row);
                float[] win = net.Run(new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(row.ToArray(), [1, dim]));
                MCTSSearch.LeafUtilities(win, default, 0, utilities.AsSpan(s * 4, 4));
            }
            return utilities;
        }

        private static GameState Replay(string directory, Dictionary<string, string> game, int action, bool centerDesert)
        {
            SaveFile save = SelfPlayWriter.ReadRecord(directory, int.Parse(game["record_chunk"]), long.Parse(game["record_offset"]), int.Parse(game["record_length"]));
            GameState state = SelfPlayGame.InitialState(ulong.Parse(game["seed"]), centerDesert);
            for (int i = 0; i < action; i++) save.PlayedActions[i].Apply(state);
            return state;
        }

        private static float[] ReadFloats(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            return Enumerable.Range(0, bytes.Length / 4).Select(i => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4))).ToArray();
        }

        private static short[] ReadShorts(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            return Enumerable.Range(0, bytes.Length / 2).Select(i => BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2))).ToArray();
        }

        private static List<Dictionary<string, string>> ReadCSV(string path)
        {
            string[] lines = File.ReadAllLines(path);
            string[] header = lines[0].Split(',');
            return lines.Skip(1).Select(line => header.Zip(line.Split(','), (k, v) => (k, v)).ToDictionary(p => p.k, p => p.v)).ToList();
        }
    }
}
