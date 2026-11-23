using Agents;
using Agents.Inference;
using Agents.MCTS;
using Arena;
using Common;

namespace Tests
{
    /// <summary>
    /// The Gumbel root (Danihelka et al., 2022, as mctx's gumbel_muzero_root_action_selection): candidates drawn without
    /// replacement by prior and Gumbel noise, the budget spread by Sequential Halving, the move played the best of the last
    /// candidates. The table and the scores against hand-computed values, the tree's searches with the tiny policy net.
    /// </summary>
    public class GumbelRootTests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        [Fact]
        public void TheConsideredVisitsFollowSequentialHalving()
        {
            // mctx's get_sequence_of_considered_visits by hand. 4 moves, 16 simulations: log2 4 = 2 rounds, the first
            // gives each of the 4 int(16 / (2 * 4)) = 2 visits, the second each of 2 int(16 / (2 * 2)) = 4
            Assert.Equal(new int[] { 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5 }, GumbelRoot.ConsideredVisits(4, 16, 16));
            // 3 moves, 10 simulations: ceil(log2 3) = 2, the first round 1 visit each, then 2 moves 2 visits a round
            Assert.Equal(new int[] { 0, 0, 0, 1, 1, 2, 2, 3, 3, 4 }, GumbelRoot.ConsideredVisits(3, 10, 10));
            Assert.Equal(new int[] { 0, 0, 1, 1, 2, 2 }, GumbelRoot.ConsideredVisits(2, 6, 6));
            // One move takes every visit
            Assert.Equal(new int[] { 0, 1, 2, 3, 4 }, GumbelRoot.ConsideredVisits(1, 5, 5));

            // 16 moves, 800 simulations: 16 x 12, 8 x 25, 4 x 50, 2 x 100 visits, then the last two go on in pairs
            int[] sequence = GumbelRoot.ConsideredVisits(16, 800, 800);
            Assert.Equal(800, sequence.Length);
            for (int i = 0; i < 192; i++) Assert.Equal(i / 16, sequence[i]);
            Assert.Equal(12, sequence[192]);
            Assert.Equal(36, sequence[391]);
            Assert.Equal(37, sequence[392]);
            Assert.Equal(86, sequence[591]);
            Assert.Equal(87, sequence[592]);
            Assert.Equal(186, sequence[791]);
            Assert.Equal(new int[] { 187, 187, 188, 188, 189, 189, 190, 190 }, sequence[792..]);
        }

        [Fact]
        public void TheSequenceGoesOnPastTheBudgetWithTheLastTwo()
        {
            // A batched search can run a few iterations past its budget: the table goes on as mctx's loop would, its first
            // entries unchanged (the rounds are sized by the budget, not by the length)
            int[] budget = GumbelRoot.ConsideredVisits(16, 800, 800);
            int[] longer = GumbelRoot.ConsideredVisits(16, 800, 900);
            Assert.Equal(budget, longer[..800]);
            Assert.Equal(new int[] { 191, 191, 192, 192 }, longer[800..804]);
            Assert.Equal(GumbelRoot.ConsideredVisits(4, 16, 16), GumbelRoot.ConsideredVisits(4, 16, 20)[..16]);

            Assert.Throws<ArgumentOutOfRangeException>(() => GumbelRoot.ConsideredVisits(0, 16, 16));
            Assert.Throws<ArgumentOutOfRangeException>(() => GumbelRoot.ConsideredVisits(4, 0, 16));
            Assert.Throws<ArgumentOutOfRangeException>(() => GumbelRoot.ConsideredVisits(4, 16, -1));
        }

        [Fact]
        public void TheScoresAreNoisePlusTheImprovedPolicysLogits()
        {
            // Nothing visited: every move's completed value is the root value, so the noise and the prior rank them
            double[] fresh = GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [0, 0, 0], [double.NaN, double.NaN, double.NaN], 0.4, 0.1, null, [0, 0, 0]);
            Assert.Equal(Math.Log(0.5) + 50 * 0.1 * 0.4, fresh[0], 6);
            Assert.Equal(0, GumbelRoot.Choose([0, 0, 0], 0, fresh));
            double[] noisy = GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [0, 0, 0], [double.NaN, double.NaN, double.NaN], 0.4, 0.1, null, [0, 1.0, 0]);
            Assert.Equal(1, GumbelRoot.Choose([0, 0, 0], 0, noisy));

            // Visited moves count with their values, the unvisited one with v_mix = (root + N * prior-weighted mean) / (1 + N)
            // = (0.45 + 20 * 0.4375) / 21, all at (50 + most visits) * 0.1 = 6
            double[] scores = GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [10, 10, 0], [0.40, 0.50, double.NaN], 0.45, 0.1, null, [0, 0, 0]);
            Assert.Equal(Math.Log(0.5) + 6 * 0.40, scores[0], 6);
            Assert.Equal(Math.Log(0.3) + 6 * 0.50, scores[1], 6);
            Assert.Equal(Math.Log(0.2) + 6 * (9.2 / 21), scores[2], 6);
            // Only the moves at the considered count compete
            Assert.Equal(1, GumbelRoot.Choose([10, 10, 0], 10, scores));
            Assert.Equal(2, GumbelRoot.Choose([10, 10, 0], 0, scores));
            Assert.Equal(-1, GumbelRoot.Choose([10, 10, 0], 5, scores));

            // A move whose visits are all in flight has no value yet: it counts as unvisited, v_mix = (0.5 + 4 * 0.6) / 5,
            // and the scale takes the most visits of the moves with values, (50 + 4) * 0.1
            double[] pending = GumbelRoot.Scores([0.5f, 0.5f], [4, 2], [0.6, double.NaN], 0.5, 0.1, null, [0, 0]);
            Assert.Equal(Math.Log(0.5) + 5.4 * 0.6, pending[0], 6);
            Assert.Equal(Math.Log(0.5) + 5.4 * 0.58, pending[1], 6);

            // Normalized to the tree's range and clipped to [0, 1]
            double[] normalized = GumbelRoot.Scores([0.5f, 0.5f], [10, 10], [0.30, 0.45], 0.35, 0.1, new MinMaxStats.Range(0.2, 0.4), [0, 0]);
            Assert.Equal(Math.Log(0.5) + 6 * 0.5, normalized[0], 6);
            Assert.Equal(Math.Log(0.5) + 6 * 1.0, normalized[1], 6);

            // The final move: the best score among the most visited
            Assert.Equal(1, GumbelRoot.Final([10, 10, 3], [1.0, 2.0, 5.0]));
            Assert.Equal(0, GumbelRoot.Final([11, 10, 3], [1.0, 2.0, 5.0]));

            Assert.Throws<ArgumentException>(() => GumbelRoot.Scores([0.5f, 0.5f], [1, 1], [0.5], 0.5, 0.1, null, [0, 0]));
            Assert.Throws<ArgumentException>(() => GumbelRoot.Scores([0.5f, 0.5f], [1, 1], [0.5, 0.5], 0.5, 0.1, null, [0]));
        }

        [Fact]
        public void TheSearchRescalesTheRootMovesValuesAsMctx()
        {
            // mctx's rescale_values: the root moves' completed values mapped to their own min and max, so the best counts as
            // 1 and the worst as 0 however narrow their band. Completed [0.40, 0.50, v_mix 9.2 / 21] => [0, 1, 0.381]
            double[] rescaled = GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [10, 10, 0], [0.40, 0.50, double.NaN], 0.45, 0.1, null, [0, 0, 0], rescale: true);
            Assert.Equal(Math.Log(0.5) + 6 * 0.0, rescaled[0], 6);
            Assert.Equal(Math.Log(0.3) + 6 * 1.0, rescaled[1], 6);
            Assert.Equal(Math.Log(0.2) + 6 * ((9.2 / 21 - 0.40) / 0.10), rescaled[2], 6);

            // The unvisited move's v_mix counts in the min and max: here it lies above the visited ones and is the 1.
            // v_mix = (0.9 + 2 * 0.41) / 3 with the visited at 0.40 and 0.42 (prior-weighted mean 0.41), scale (50 + 1) * 0.1
            double[] above = GumbelRoot.Scores([0.25f, 0.25f, 0.5f], [1, 1, 0], [0.40, 0.42, double.NaN], 0.9, 0.1, null, [0, 0, 0], rescale: true);
            double vmix = (0.9 + 2 * 0.41) / 3;
            Assert.Equal(Math.Log(0.25), above[0], 6);
            Assert.Equal(Math.Log(0.25) + 5.1 * (0.02 / (vmix - 0.40)), above[1], 6);
            Assert.Equal(Math.Log(0.5) + 5.1 * 1.0, above[2], 6);

            // All values equal (nothing visited yet): every move gets 0 without dividing by zero, so prior and noise rank them
            double[] flat = GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [0, 0, 0], [double.NaN, double.NaN, double.NaN], 0.4, 0.1, null, [0, 0.7, 0], rescale: true);
            Assert.Equal(Math.Log(0.5), flat[0], 6);
            Assert.Equal(Math.Log(0.3) + 0.7, flat[1], 6);
            Assert.Equal(Math.Log(0.2), flat[2], 6);

            // A range given beside it changes nothing: the rescaling takes the moves' own band
            Assert.Equal(rescaled, GumbelRoot.Scores([0.5f, 0.3f, 0.2f], [10, 10, 0], [0.40, 0.50, double.NaN], 0.45, 0.1, new MinMaxStats.Range(0.2, 0.4), [0, 0, 0], rescale: true));
            // The search does it by default, at mctx's value scale
            var search = new MCTSSearch(new DirectEvaluator(new StateValueNet(PolicyModelPath, provider: InferenceProvider.CPU)), new StateVectorizer(), 16, parallelSelection: false);
            Assert.True(search.GumbelRescaleValues);
            Assert.Equal(0.1, search.GumbelValueScale);
        }

        [Fact]
        public void HalvingKeepsTheBestCandidatesByScore()
        {
            // 8 moves with equal priors, 4 candidates, 16 simulations, fixed values per move: the first round visits the 4
            // with the most noise (0, 5, 2, 7) twice each, never the others however good they are; the second round keeps
            // the 2 with the best noise + scaled value at 2 visits (factor 5.2): 7 (0.4 + 3.12) and 2 (0.5 + 2.86), not 5
            // (0.7 + 2.6) or 0 (0.8 + 2.08)
            float[] priors = Enumerable.Repeat(1f / 8, 8).ToArray();
            double[] noise = [0.8, 0.1, 0.5, 0.3, 0.0, 0.7, 0.2, 0.4];
            double[] truth = [0.40, 0.9, 0.55, 0.9, 0.9, 0.50, 0.9, 0.60];
            uint[] visits = Simulate(priors, noise, truth, 4, 16);
            Assert.Equal(new uint[] { 2, 0, 6, 0, 0, 2, 0, 6 }, visits);
            double[] values = visits.Select((v, i) => v > 0 ? truth[i] : double.NaN).ToArray();
            Assert.Equal(7, GumbelRoot.Final(visits, GumbelRoot.Scores(priors, visits, values, 0.5, 0.1, null, noise)));
        }

        /// <summary>
        /// The root's selections of a search whose moves return fixed values, through GumbelRoot's table, scores and choice
        /// </summary>
        private static uint[] Simulate(float[] priors, double[] noise, double[] truth, int considered, int budget)
        {
            int[] table = GumbelRoot.ConsideredVisits(considered, budget, budget);
            uint[] visits = new uint[priors.Length];
            foreach (int visit in table)
            {
                double[] values = visits.Select((v, i) => v > 0 ? truth[i] : double.NaN).ToArray();
                int chosen = GumbelRoot.Choose(visits, (uint)visit, GumbelRoot.Scores(priors, visits, values, 0.5, 0.1, null, noise));
                Assert.True(chosen >= 0);
                visits[chosen]++;
            }
            return visits;
        }

        [Fact]
        public void TheNoiseDrawsTheFirstCandidateByThePrior()
        {
            // Gumbel-max: argmax(log p + g) with g standard Gumbel is a draw from p
            double[] logits = [Math.Log(0.6), Math.Log(0.3), Math.Log(0.1)];
            int[] first = new int[3];
            Random random = new(17);
            const int draws = 20000;
            for (int d = 0; d < draws; d++)
            {
                double[] g = GumbelRoot.Noise(3, 1.0, random);
                first[Enumerable.Range(0, 3).MaxBy(i => logits[i] + g[i])]++;
            }
            Assert.InRange(first[0] / (double)draws, 0.58, 0.62);
            Assert.InRange(first[1] / (double)draws, 0.28, 0.32);
            Assert.InRange(first[2] / (double)draws, 0.08, 0.12);

            // Scaled by its factor; without noise all zeros and nothing drawn from the source
            Random a = new(3), b = new(3);
            double[] half = GumbelRoot.Noise(4, 0.5, a);
            double[] full = GumbelRoot.Noise(4, 1.0, b);
            for (int i = 0; i < 4; i++) Assert.Equal(full[i] / 2, half[i], 9);
            Random untouched = new(9);
            Assert.All(GumbelRoot.Noise(5, 0, untouched), g => Assert.Equal(0.0, g));
            Assert.Equal(new Random(9).Next(), untouched.Next());
        }

        /// <summary>
        /// The counts the table gives after its first `selections` entries: each entry gives one more visit to a move at
        /// that count. The order among the moves is left open, so this is the sorted multiset.
        /// </summary>
        internal static uint[] ExpectedCounts(int considered, int budget, long selections, int moves)
        {
            int[] table = GumbelRoot.ConsideredVisits(Math.Min(considered, moves), budget, (int)selections);
            uint[] counts = new uint[moves];
            foreach (int visit in table)
            {
                int i = Array.IndexOf(counts, (uint)visit);
                Assert.True(i >= 0, $"no move at {visit} visits");
                counts[i]++;
            }
            return [.. counts.OrderDescending()];
        }

        private static (GameState state, StateValueNet net) FirstPlacement(int seed)
        {
            TestUtil.Seed(seed);
            return (TestUtil.NewGame(), new StateValueNet(PolicyModelPath, provider: InferenceProvider.CPU));
        }

        [Theory]
        [InlineData(16, false, 800)]
        [InlineData(64, true, 1024)]
        [InlineData(8, false, 100)]
        public void ARootSearchSpendsItsVisitsAsTheTableSays(int batch, bool parallel, int iterations)
        {
            // The first initial placement (a move per free intersection): the root's own visits of this search follow the
            // table exactly, also with the selection on all cores (one root choice at a time, counted as it is made)
            (GameState state, StateValueNet net) = FirstPlacement(4131);
            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), batch, parallel) { GumbelConsidered = 16 };
            MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
            search.Run(tree, 0, iterations);

            MCTSNode[] children = [.. tree.RootNode.Children];
            Assert.True(children.Length > 20);
            uint[] visits = tree.GumbelVisits!;
            Assert.Equal(children.Length, visits.Length);
            // Every iteration but the root's own first evaluations went to a root move
            long selections = visits.Sum(v => (long)v);
            Assert.InRange(selections, iterations - batch, (long)search.LastSearch!.Iterations);
            Assert.Equal(ExpectedCounts(16, iterations, selections, children.Length), visits.OrderDescending());
            // A fresh tree: the search's visits are all the children have
            for (int c = 0; c < children.Length; c++) Assert.Equal(children[c].VisitCount, visits[c]);

            // Without noise the candidates are the 16 moves with the highest priors
            float lowestVisited = children.Where((_, c) => visits[c] > 0).Min(child => child.Prior);
            float highestUnvisited = children.Where((_, c) => visits[c] == 0).Max(child => child.Prior);
            Assert.True(lowestVisited > highestUnvisited);
            Assert.Equal(16, visits.Count(v => v > 0));
        }

        [Fact]
        public void TheGumbelRootCountsOnlyItsOwnVisits()
        {
            // A tree searched before (here by PUCT, as when it is reused): the Gumbel root's schedule counts only its own
            // selections, so the visits of the earlier search shift neither the table nor the scale
            (GameState state, StateValueNet net) = FirstPlacement(4132);
            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false);
            MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
            search.Run(tree, 0, 400);
            Assert.Null(tree.GumbelVisits);
            uint[] before = tree.RootNode.Children.Select(child => child.VisitCount).ToArray();
            Assert.True(before.Sum(v => (long)v) > 300);

            search.GumbelConsidered = 16;
            search.Run(tree, 0, 800);
            uint[] own = tree.GumbelVisits!;
            MCTSNode[] children = [.. tree.RootNode.Children];
            for (int c = 0; c < children.Length; c++) Assert.Equal(children[c].VisitCount - before[c], own[c]);
            long selections = own.Sum(v => (long)v);
            // The root is expanded already, so every iteration goes to a root move
            Assert.Equal(search.LastSearch!.Iterations, selections);
            Assert.Equal(ExpectedCounts(16, 800, selections, children.Length), own.OrderDescending());
        }

        [Fact]
        public void TheFinalMoveIsTheBestOfTheLastCandidates()
        {
            // After the search the tree plays the best of the most visited moves by noise (if the final move takes it) +
            // log prior + scaled completed value of the root's decider, rescaled to the root moves' own band (mctx)
            (GameState state, StateValueNet net) = FirstPlacement(4133);
            int decider = state.Turn.PlayerIndex;
            bool noiseChangedTheCandidates = false, noiseDecidedTheFinal = false;
            var runs = new List<(double, bool, int)> { (0.0, false, 1), (1.0, false, 3) };
            for (int seed = 10; seed < 18; seed++) runs.Add((1.0, true, seed));
            foreach ((double noiseScale, bool finalNoise, int seed) in runs)
            {
                // 401 iterations one at a time: the root's own first one and 400 root choices, after which the table leaves
                // the last two candidates tied (with 399 one would lead by a visit and the noise could not decide)
                var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 1, parallelSelection: false)
                {
                    GumbelConsidered = 16, GumbelNoiseScale = noiseScale, GumbelFinalNoise = finalNoise, NoiseRandom = new Random(seed),
                };
                MCTSTree tree = new(new GameState(state), (sbyte)decider, 1.414, model: OpponentModel.MaxN);
                search.Run(tree, 0, 401);

                MCTSNode[] children = [.. tree.RootNode.Children];
                uint[] visits = tree.GumbelVisits!;
                Assert.Equal(400, visits.Sum(v => (long)v));
                Assert.Equal(2, visits.Count(v => v == visits.Max()));
                // The children are the legal moves in order here (no winning move), so the noise maps one to one
                double[] noise = tree.GumbelSettings!.Noise;
                Assert.Equal(children.Length, noise.Length);
                if (noiseScale == 0) Assert.All(noise, g => Assert.Equal(0.0, g));
                float[] priors = children.Select(child => child.Prior).ToArray();
                double[] values = children.Select(child => child.ResolvedVisitCount == 0 ? double.NaN : child.PlayerScore(decider) / child.ResolvedVisitCount).ToArray();
                double root = tree.RootNode.PlayerScore(decider) / tree.RootNode.ResolvedVisitCount;
                double[] scores = GumbelRoot.Scores(priors, visits, values, root, search.GumbelValueScale, null,
                    finalNoise ? noise : new double[noise.Length], rescale: true);
                int expected = GumbelRoot.Final(visits, scores);
                Assert.True(tree.GetMostPromisingMove().IsSameDecision(children[expected].LastAction!), $"noise {noiseScale}, final noise {finalNoise}");
                // Where the noise picks another of the last candidates than the scores alone, a final move without it fails above
                if (finalNoise)
                {
                    double[] plain = GumbelRoot.Scores(priors, visits, values, root, search.GumbelValueScale, null, new double[noise.Length], rescale: true);
                    noiseDecidedTheFinal |= GumbelRoot.Final(visits, plain) != expected;
                }

                // With noise the candidates are no longer simply the highest priors
                if (noiseScale > 0)
                {
                    float lowestVisited = children.Where((_, c) => visits[c] > 0).Min(child => child.Prior);
                    float highestUnvisited = children.Where((_, c) => visits[c] == 0).Max(child => child.Prior);
                    noiseChangedTheCandidates |= lowestVisited < highestUnvisited;
                }
            }
            Assert.True(noiseChangedTheCandidates);
            Assert.True(noiseDecidedTheFinal, "the noise never decided the final move, so a final move without it goes untested");
        }

        [Fact]
        public void TheRootRanksByTheDecidersNormalizedValuesAndTheNoise()
        {
            // The scores the tree ranks its root moves by, during and after the search: noise + log prior + scaled completed
            // value of the root's decider on the search's own visits, rescaled to the root moves' own band by default
            // (mctx) or normalized to the decider's range in the tree. Another seat's values, the other scaling, raw values or
            // a missing noise give other scores, so each of those would fail here
            (GameState state, StateValueNet net) = FirstPlacement(4137);
            int decider = state.Turn.PlayerIndex;
            bool seatDiffers = false, otherScalingDiffers = false, rawDiffers = false;
            foreach (bool rescale in new[] { true, false })
                foreach (int iterations in new[] { 48, 400 })
                {
                    var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false)
                    {
                        GumbelConsidered = 16, GumbelNoiseScale = 1, NoiseRandom = new Random(iterations), GumbelRescaleValues = rescale,
                    };
                    MCTSTree tree = new(new GameState(state), (sbyte)decider, 1.414, model: OpponentModel.MaxN);
                    search.Run(tree, 0, iterations);

                    MCTSNode[] children = [.. tree.RootNode.Children];
                    uint[] visits = tree.GumbelVisits!;
                    float[] priors = children.Select(child => child.Prior).ToArray();
                    double[] noise = tree.GumbelSettings!.Noise;
                    Assert.Contains(noise, g => g != 0);
                    // scaling: "moves" (rescaled to the root moves' band), "tree" (the decider's range in the tree) or "raw"
                    double[] Expected(int player, string scaling, bool withNoise)
                    {
                        double[] values = children.Select(child => child.ResolvedVisitCount == 0 ? double.NaN : child.PlayerScore(player) / child.ResolvedVisitCount).ToArray();
                        double root = tree.RootNode.PlayerScore(player) / tree.RootNode.ResolvedVisitCount;
                        return GumbelRoot.Scores(priors, visits, values, root, search.GumbelValueScale, scaling == "tree" ? tree.PlayerBounds![player].GetRange() : null,
                            withNoise ? noise : new double[noise.Length], rescale: scaling == "moves");
                    }
                    static bool Differ(double[] a, double[] b) => a.Zip(b).Any(pair => Math.Abs(pair.First - pair.Second) > 1e-6);
                    string own = rescale ? "moves" : "tree";
                    foreach (bool withNoise in new[] { true, false })
                    {
                        double[] actual = tree.CurrentGumbelScores(withNoise)!;
                        double[] expected = Expected(decider, own, withNoise);
                        for (int c = 0; c < children.Length; c++) Assert.Equal(expected[c], actual[c], 9);
                        seatDiffers |= Differ(Expected((decider + 1) % 4, own, withNoise), actual);
                        otherScalingDiffers |= Differ(Expected(decider, rescale ? "tree" : "moves", withNoise), actual);
                        rawDiffers |= Differ(Expected(decider, "raw", withNoise), actual);
                    }
                    Assert.Contains(Enumerable.Range(0, children.Length), c => Math.Abs(tree.CurrentGumbelScores(true)![c] - tree.CurrentGumbelScores(false)![c]) > 1e-6);
                }
            Assert.True(seatDiffers);
            Assert.True(otherScalingDiffers);
            Assert.True(rawDiffers);

            // A PUCT search has none
            var puct = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false);
            MCTSTree plain = new(new GameState(state), (sbyte)decider, 1.414, model: OpponentModel.MaxN);
            puct.Run(plain, 0, 64);
            Assert.Null(plain.CurrentGumbelScores(true));
        }

        [Fact]
        public void WithoutTheGumbelRootTheSearchIsPUCTAsBefore()
        {
            // A seeded search on one thread repeats exactly: after a Gumbel search with the same MCTSSearch and the option
            // turned off again, a PUCT search grows the same tree as with a search that never had it
            (GameState state, StateValueNet net) = FirstPlacement(4134);
            uint[] Searched(MCTSSearch search)
            {
                MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(5));
                search.Run(tree, 0, 400);
                Assert.Null(tree.GumbelVisits);
                return tree.RootNode.Children.Select(child => child.VisitCount).ToArray();
            }
            uint[] plain = Searched(new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false));

            var toggled = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { GumbelConsidered = 16, GumbelNoiseScale = 1 };
            MCTSTree gumbel = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(5));
            toggled.Run(gumbel, 0, 400);
            Assert.NotNull(gumbel.GumbelVisits);
            toggled.GumbelConsidered = 0;
            toggled.GumbelNoiseScale = 0;
            Assert.Equal(plain, Searched(toggled));

            // The same tree searched again by PUCT drops the Gumbel root's state, and so does moving the root on
            toggled.Run(gumbel, 0, 64);
            Assert.Null(gumbel.GumbelVisits);
            toggled.GumbelConsidered = 16;
            toggled.Run(gumbel, 0, 64);
            Assert.NotNull(gumbel.GumbelVisits);
            MCTSNode next = gumbel.RootNode.Children.First(child => child.IsExpanded);
            GameState after = new(gumbel.RootState);
            next.LastAction!.Clone().Apply(after);
            gumbel.ReRoot(next, after);
            Assert.Null(gumbel.GumbelVisits);
            Assert.Null(gumbel.GumbelSettings);
        }

        [Fact]
        public void TheGumbelRootRefusesWhatItCannotDo()
        {
            (GameState state, StateValueNet net) = FirstPlacement(4135);
            sbyte owner = (sbyte)state.Turn.PlayerIndex;
            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { GumbelConsidered = 16 };

            // Its table needs the budget in iterations
            Assert.Throws<InvalidOperationException>(() => search.Run(new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.MaxN), 0.5, 0));
            // The Gumbel noise replaces the Dirichlet noise, both at once is a mistake
            search.RootNoiseWeight = 0.25;
            Assert.Throws<InvalidOperationException>(() => search.Run(new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.MaxN), 0, 64));
            search.RootNoiseWeight = 0;
            // It ranks by the decider's own values, which only MaxN records for every player
            Assert.Throws<InvalidOperationException>(() => search.Run(new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Random), 0, 64));
            Assert.Throws<InvalidOperationException>(() => search.Run(new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Paranoid), 0, 64));
            // Not in the information set tree yet
            Assert.Throws<NotSupportedException>(() => search.Run(new ISMCTSTree(state, new BeliefTracker(owner, state)), 0, 64));
            Assert.Throws<ArgumentOutOfRangeException>(() => search.GumbelConsidered = -1);
            Assert.Throws<ArgumentOutOfRangeException>(() => search.GumbelNoiseScale = -1);
            Assert.Throws<ArgumentOutOfRangeException>(() => search.GumbelValueScale = 0);

            // The search runs fine after the refusals
            MCTSTree tree = new(new GameState(state), owner, 1.414, model: OpponentModel.MaxN);
            search.Run(tree, 0, 64);
            Assert.NotNull(tree.GumbelVisits);
        }

        [Fact]
        public void AnAgentSpecReadsTheGumbelRoot()
        {
            // gr is read before the one-letter g (the reuse decay); 0, PUCT at the root, is the default and not shown
            AgentSpec spec = AgentSpec.Parse("T=a.onnx=gr16=g0.5");
            Assert.Equal(16, spec.GumbelConsidered);
            Assert.Equal(0.5, spec.ReuseDecay);
            Assert.Equal("T a.onnx MaxN gr16 g0.5", spec.ToString());
            Assert.Equal(0, AgentSpec.Parse("T=a.onnx").GumbelConsidered);
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse("T=a.onnx=gr0"));

            // The agent it creates searches with it: the root's moves follow the table, and its next decision too
            (GameState state, StateValueNet net) = FirstPlacement(4136);
            var agent = (MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}=gr16").Create((sbyte)state.Turn.PlayerIndex, state, net, 200, 0);
            Assert.Equal(16, agent.GumbelConsidered);
            agent.Act(state);
            uint[] visits = agent.CurrentTree!.GumbelVisits!;
            Assert.Equal(ExpectedCounts(16, 200, visits.Sum(v => (long)v), visits.Length), visits.OrderDescending());

            // It needs an iteration budget, and the open-hand tree
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gr16").Create(0, state, net, 0, 0.5));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gr16=d4").Create(0, state, net, 64, 0));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gr16=is").Create(0, state, net, 64, 0));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gr16=Paranoid").Create(0, state, net, 64, 0));
        }
    }
}
