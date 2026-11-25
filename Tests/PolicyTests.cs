using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using Microsoft.ML.OnnxRuntime.Tensors;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The policy head: move encoding (ActionEncoding), priors on the tree and PUCT selection, and searches with a net that has
    /// a policy head. Uses a tiny untrained net (Fixtures/ValueNet/policy_tiny.onnx, exported by export_onnx.py from
    /// StateValueModule(1965, hidden=32, placement_weight=0.5, policy_weight=1, policy_types=19, policy_vocabulary=213,
    /// policy_dim=8)), so only the plumbing is tested, not playing strength.
    /// </summary>
    public class PolicyTests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");
        private static string PlainModelPath => TestUtil.FixturePath("ValueNet", "placements_tiny.onnx");
        // A tiny untrained v2.1 net with the hybrid policy head and a state with the logits PyTorch gives its moves, written
        // by Tests/Python/make_hybrid_fixture.py
        private static string HybridModelPath => TestUtil.FixturePath("ValueNet", "hybrid_tiny.onnx");
        private static string HybridFixturePath => TestUtil.FixturePath("ValueNet", "hybrid_tiny.json");

        private static string Encoded(Action action)
        {
            short[] tokens = new short[ActionEncoding.MaxTokens];
            float[] weights = new float[ActionEncoding.MaxTokens];
            int count = ActionEncoding.Encode(action, tokens, weights);
            return string.Join(" ", Enumerable.Range(0, count).Select(i => $"{tokens[i]}x{weights[i]}"));
        }

        [Fact]
        public void EveryLegalMoveHasAValidEncodingDistinctFromItsSiblings()
        {
            short[] tokens = new short[ActionEncoding.MaxTokens];
            float[] weights = new float[ActionEncoding.MaxTokens];
            var typesSeen = new HashSet<int>();
            for (int game = 0; game < 4; game++)
            {
                TestUtil.Seed(400 + game);
                GameState state = TestUtil.NewGame();
                TestUtil.PlayRandomGame(state, beforeApply: (s, _) =>
                {
                    List<Action> moves = MCTSTree.GetValidActions(s);
                    var encodings = new HashSet<string>();
                    foreach (Action move in moves)
                    {
                        int count = ActionEncoding.Encode(move, tokens, weights);
                        Assert.InRange(count, 1, ActionEncoding.MaxTokens);
                        Assert.InRange(tokens[0], 0, ActionEncoding.MoveTypeCount - 1);
                        for (int i = 1; i < count; i++)
                        {
                            Assert.InRange(tokens[i], ActionEncoding.MoveTypeCount, ActionEncoding.VocabularySize - 1);
                            Assert.True(weights[i] >= 1);
                        }
                        typesSeen.Add(tokens[0]);
                        Assert.True(encodings.Add(Encoded(move)), $"{move} encodes like a sibling");
                    }
                }, maxActions: 2000);
            }
            // The random games reach most move types
            Assert.True(typesSeen.Count >= 14, $"only {typesSeen.Count} move types seen");
        }

        [Fact]
        public void TheRobbedPlayerIsEncodedRelativeToTheMover()
        {
            var robber1 = new Common.Actions.RobberAction(1, 12, 3);
            var robber2 = new Common.Actions.RobberAction(2, 12, 0);
            var noVictim = new Common.Actions.RobberAction(2, 12, null);
            Assert.Equal(Encoded(robber1), Encoded(robber2));
            Assert.NotEqual(Encoded(robber2), Encoded(noVictim));
            Assert.Contains($"{ActionEncoding.VictimStart + 2}x1", Encoded(robber1));
        }

        [Fact]
        public void LogitsAreTheTypeQueryTimesTheWeightedTokenEmbeddings()
        {
            const int Dim = 2;
            float[] queries = new float[ActionEncoding.MoveTypeCount * Dim];
            float[] embeddings = new float[ActionEncoding.VocabularySize * Dim];
            int discard = (int)ActionEncoding.MoveType.Discard;
            queries[discard * Dim] = 1; queries[discard * Dim + 1] = 2;
            embeddings[discard * Dim] = 0.5f;                                    // the type token: 0.5
            int wool = ActionEncoding.DiscardedResourceStart + 2;
            embeddings[wool * Dim + 1] = 1;                                       // wool: 2 per card

            var cards = new CardSet<ResourceCardType>();
            cards.Add(ResourceCardType.Wool, 3);
            Action[] moves = [new Common.Actions.DiscardAction(0, cards), new Common.Actions.EndTurnAction(0)];
            float[] logits = new float[2];
            ActionEncoding.Logits(queries, embeddings, Dim, moves, logits);
            Assert.Equal(0.5f + 3 * 2, logits[0], 5);
            Assert.Equal(0f, logits[1], 5);

            ActionEncoding.Softmax(logits);
            Assert.Equal(1f, logits.Sum(), 5);
            Assert.True(logits[0] > 0.99f);
        }

        [Fact]
        public void APolicyQueryThatIsNotFiniteIsAnErrorWhereAMoveUsesIt()
        {
            // A NaN or an infinity in the queries (an FP16 export out of range) would turn the priors into NaNs: the logits
            // of the moves are checked, so a bad query of a type no move has passes, as it rates nothing
            const int Dim = 2;
            float[] embeddings = Enumerable.Range(0, ActionEncoding.VocabularySize * Dim).Select(i => i % 5 * 0.25f).ToArray();
            var cards = new CardSet<ResourceCardType>();
            cards.Add(ResourceCardType.Wool, 3);
            Action[] moves = [new Common.Actions.EndTurnAction(0), new Common.Actions.DiscardAction(0, cards)];
            int discard = (int)ActionEncoding.MoveType.Discard, roll = (int)ActionEncoding.MoveType.Roll;
            foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                float[] queries = Enumerable.Range(0, ActionEncoding.MoveTypeCount * Dim).Select(i => i % 3 - 1f).ToArray();
                queries[roll * Dim + 1] = bad;
                ActionEncoding.Logits(queries, embeddings, Dim, moves, new float[2]);
                queries[discard * Dim + 1] = bad;
                Assert.Contains("finite", Assert.Throws<InvalidOperationException>(() => ActionEncoding.Logits(queries, embeddings, Dim, moves, new float[2])).Message);
            }
        }

        [Fact]
        public void PriorsGoToTheChildrenBeforeOrAfterTheExpansion()
        {
            TestUtil.Seed(410);
            GameState state = TestUtil.EmptyNormalTurn(1);
            TestUtil.GiveCards(state, 1, ResourceCardType.Grain, 4);
            int moves = MCTSTree.GetValidActions(state).Count;
            float[] priors = Enumerable.Range(0, moves).Select(i => (i + 1f) / (moves * (moves + 1) / 2f)).ToArray();

            // Before: kept for the expansion
            MCTSTree before = new(new GameState(state), 1, 1.414, model: OpponentModel.MaxN);
            before.ApplyPriors(before.RootNode, priors);
            Assert.False(before.RootNode.IsExpanded);
            before.ExpandNode(before.RootNode, new GameState(state));
            Assert.Equal(priors, before.RootNode.Children.Select(child => child.Prior));
            Assert.True(before.RootNode.HasPolicyPriors);

            // After: uniform until they arrive
            MCTSTree after = new(new GameState(state), 1, 1.414, model: OpponentModel.MaxN) { UsesPolicy = true };
            after.ExpandNode(after.RootNode, new GameState(state));
            Assert.All(after.RootNode.Children, child => Assert.Equal(1f / moves, child.Prior, 5));
            Assert.False(after.RootNode.HasPolicyPriors);
            after.ApplyPriors(after.RootNode, priors);
            Assert.Equal(priors, after.RootNode.Children.Select(child => child.Prior));
            Assert.True(after.RootNode.HasPolicyPriors);
        }

        [Fact]
        public void PUCTFollowsThePriorsAndThenTheValues()
        {
            TestUtil.Seed(411);
            GameState state = TestUtil.EmptyNormalTurn(1);
            TestUtil.GiveCards(state, 1, ResourceCardType.Grain, 4);
            MCTSTree tree = new(new GameState(state), 1, 1.414, model: OpponentModel.MaxN);
            int moves = MCTSTree.GetValidActions(state).Count;
            float[] priors = new float[moves];
            priors[^1] = 0.9f;
            for (int i = 0; i < moves - 1; i++) priors[i] = 0.1f / (moves - 1);
            tree.ApplyPriors(tree.RootNode, priors);
            tree.ExpandNode(tree.RootNode, new GameState(state));
            MCTSNode[] children = tree.RootNode.Children.ToArray();
            tree.RootNode.IncrementVisitCount();

            // Nothing visited: the move with the high prior first
            Assert.Same(children[^1], tree.SelectChild(tree.RootNode));

            // It keeps losing for player 1, another move keeps winning: PUCT turns to the winner
            for (int i = 0; i < 50; i++)
            {
                tree.Backpropagate(children[^1], [0.25, 0, 0.375, 0.375]);
                tree.Backpropagate(children[0], [0, 1, 0, 0]);
            }
            Assert.Same(children[0], tree.SelectChild(tree.RootNode));
        }

        [Fact]
        public void TargetPruningDropsVisitsOnlyTheNoiseCaused()
        {
            TestUtil.Seed(415);
            GameState state = TestUtil.EmptyNormalTurn(1);
            TestUtil.GiveCards(state, 1, ResourceCardType.Grain, 4);
            MCTSTree tree = new(new GameState(state), 1, 1.414, model: OpponentModel.MaxN) { UsesPolicy = true };
            tree.ExpandNode(tree.RootNode, new GameState(state));
            MCTSNode[] children = tree.RootNode.Children.ToArray();
            Assert.True(children.Length >= 3);
            float[] clean = Enumerable.Repeat(1f / children.Length, children.Length).ToArray();

            // The best move wins for player 1, a second one as well, a third one loses but was visited a lot (by the noise)
            for (int i = 0; i < 50; i++) tree.Backpropagate(children[0], [0, 1, 0, 0]);
            for (int i = 0; i < 10; i++) tree.Backpropagate(children[1], [1, 0, 0, 0]);
            for (int i = 0; i < 10; i++) tree.Backpropagate(children[2], [0, 1, 0, 0]);

            uint[] pruned = tree.PrunedRootVisits(clean);
            Assert.Equal(50u, pruned[0]);
            // PUCT with these priors would have tried the losing move about twice at this root visit count
            Assert.InRange(pruned[1], 0u, 2u);
            Assert.Equal(10u, pruned[2]);
            Assert.All(pruned.Skip(3), visits => Assert.Equal(0u, visits));

            // Without priors on the tree (a UCT search) the visits stay as they are
            MCTSTree uct = new(new GameState(state), 1, 1.414, model: OpponentModel.MaxN);
            uct.ExpandNode(uct.RootNode, new GameState(state));
            uct.Backpropagate(uct.RootNode.Children[1], [1, 0, 0, 0]);
            Assert.Equal(1u, uct.PrunedRootVisits(clean)[1]);
        }

        [Fact]
        public void NetsWithAPolicyHeadGiveQueriesAndTheEmbeddingTable()
        {
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            Assert.NotNull(net.Policy);
            Assert.Equal(8, net.Policy!.Dim);
            Assert.Equal(ActionEncoding.VocabularySize * 8, net.Policy.Embeddings.Length);
            Assert.Equal(0, net.Policy.Places);
            Assert.Equal(ActionEncoding.MoveTypeCount * 8, net.Policy.QueryLength);
            Assert.Null(new StateValueNet(PlainModelPath, provider: InferenceProvider.CPU).Policy);

            TestUtil.Seed(412);
            GameState state = TestUtil.NewGame();
            DenseTensor<float> batch = new StateVectorizer().Vectorize(state);
            LeafValues values = net.Evaluate(batch, withPlacements: true, withPolicy: true);
            Assert.Equal(net.Policy.QueryLength, values.PolicyQueries!.Length);
            Assert.Equal(net.Run(batch), values.WinProbabilities);
        }

        [Fact]
        public void ANetOutputThatIsNotFiniteIsAnError()
        {
            // A NaN or an infinity from the net (a broken input, an FP16 export out of range) would sit in the tree as a
            // value or as priors without a word
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            TestUtil.Seed(414);
            DenseTensor<float> batch = new StateVectorizer().Vectorize(TestUtil.NewGame());
            batch.Buffer.Span[5] = float.NaN;
            Assert.Contains("finite", Assert.Throws<InvalidOperationException>(() => net.Run(batch)).Message);
            Assert.Throws<InvalidOperationException>(() => net.RunWithPlacements(batch));
            Assert.Throws<InvalidOperationException>(() => net.Evaluate(batch, withPlacements: false, withPolicy: false));

            // A finite input far out of the usual range passes
            batch.Buffer.Span[5] = 1e15f;
            net.Evaluate(batch, withPlacements: true, withPolicy: true);
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(float.NegativeInfinity)]
        public void TheFiniteCheckFindsEveryNonFiniteValue(float bad)
        {
            // The tiny nets' policy queries never overflow before their logits, so the check itself: every position, in the
            // vectorized part and in the rest after it
            Assert.Null(Record.Exception(() => StateValueNet.RequireFinite([float.MaxValue, -float.MaxValue, 0f, float.Epsilon, 1e30f], "test")));
            for (int length = 1; length <= 41; length += 4)
                for (int at = 0; at < length; at++)
                {
                    float[] values = Enumerable.Range(0, length).Select(i => i * 0.5f - 3f).ToArray();
                    values[at] = bad;
                    Assert.Throws<InvalidOperationException>(() => StateValueNet.RequireFinite(values, "test"));
                }
        }

        [Fact]
        public void FiniteValuesWhoseSumOverflowsPassTheFiniteCheck()
        {
            // The check sums the values first and looks at each one only if the sum isn't finite: finite values far up add
            // up to an infinity and pass, while a NaN or an infinity among them is still found, at every position
            foreach (int length in new[] { 2, 9, 41, 1000 })
            {
                float[] large = Enumerable.Range(0, length).Select(i => i % 3 == 2 ? 1f : float.MaxValue).ToArray();
                Assert.Null(Record.Exception(() => StateValueNet.RequireFinite(large, "test")));
                foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
                    for (int at = 0; at < length; at += length > 41 ? 37 : 1)
                    {
                        float[] values = (float[])large.Clone();
                        values[at] = bad;
                        Assert.Throws<InvalidOperationException>(() => StateValueNet.RequireFinite(values, "test"));
                    }
                Assert.Throws<InvalidOperationException>(() => StateValueNet.RequireFinite([.. large[..^1], float.NaN], "test"));
            }

            // An infinity of each sign, whose sum is a NaN
            Assert.Throws<InvalidOperationException>(() => StateValueNet.RequireFinite([1f, float.PositiveInfinity, 2f, float.NegativeInfinity, 3f], "test"));
        }

        [Theory]
        [InlineData("policy_tiny.onnx")]
        [InlineData("hybrid_tiny.onnx")]
        public void SearchesWithAPolicyHeadPutPriorsOnTheTreeAndPlayValidMoves(string model)
        {
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", model), provider: InferenceProvider.CPU);
            TestUtil.Seed(413);
            GameState state = TestUtil.NewGame();
            TestUtil.PlayUntil(state, TestUtil.IsFreeTurn);

            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: true);
            MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
            search.Run(tree, 0, 400);

            Assert.True(tree.UsesPolicy);
            Assert.True(tree.RootNode.HasPolicyPriors);
            Assert.Equal(1f, tree.RootNode.Children.Sum(child => child.Prior), 4);
            Assert.True(tree.RootNode.Children.Count(child => child.IsExpanded && child.HasPolicyPriors) > 0);
            Assert.True(tree.GetMostPromisingMove().IsValidFor(new GameState(state)));

            // Root noise changes the root's priors, which still sum to 1
            float[] clean = tree.RootNode.Children.Select(child => child.Prior).ToArray();
            search.RootNoiseWeight = 0.25;
            search.NoiseRandom = new Random(3);
            search.Run(tree, 0, 16);
            float[] noisy = tree.RootNode.Children.Select(child => child.Prior).ToArray();
            Assert.Equal(1f, noisy.Sum(), 4);
            Assert.NotEqual(clean, noisy);
        }

        [Fact]
        public void RootNoiseStaysOnANewTree()
        {
            // On a new tree the root is the first leaf of the first batch: its evaluation there must not replace the noised
            // priors with the clean ones (every game's first decision and every search on a fresh tree)
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            TestUtil.Seed(413);
            GameState state = TestUtil.NewGame();
            TestUtil.PlayUntil(state, TestUtil.IsFreeTurn);
            foreach (bool parallel in new[] { false, true })
            {
                var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: parallel)
                {
                    RootNoiseWeight = 0.25,
                    NoiseRandom = new Random(3)
                };
                MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
                search.Run(tree, 0, 400);

                float[] clean = search.LastRootPolicy!;
                float[] root = tree.RootNode.Children.Select(child => child.Prior).ToArray();
                Assert.Equal(clean.Length, root.Length);
                Assert.Equal(1f, root.Sum(), 4);
                // A quarter of each prior is the Dirichlet draw, which moves at least one of them clearly
                Assert.True(clean.Zip(root).Max(pair => Math.Abs(pair.First - pair.Second)) > 0.01, $"parallel {parallel}: the root holds the clean priors");
                Assert.All(clean.Zip(root), pair => Assert.True(pair.Second >= 0.75f * pair.First - 1e-5f));
            }
        }

        [Fact]
        public void APriorTemperatureSharpensOrFlattensThePriorsOfEveryNode()
        {
            // softmax(logits / T): at T 0.5 each prior goes with the square of its prior at T 1, at T 2 with the square root,
            // at the root and at the nodes below it
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            TestUtil.Seed(413);
            GameState state = TestUtil.NewGame();
            TestUtil.PlayUntil(state, TestUtil.IsFreeTurn);
            MCTSTree Search(double temperature)
            {
                var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { PriorTemperature = temperature };
                MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
                search.Run(tree, 0, 400);
                return tree;
            }
            static double[] Priors(MCTSNode node) => node.Children.Select(child => (double)child.Prior).ToArray();
            static double[] Powered(double[] priors, double power)
            {
                double[] powered = priors.Select(p => Math.Pow(p, power)).ToArray();
                return powered.Select(p => p / powered.Sum()).ToArray();
            }
            static void AssertClose(double[] expected, double[] actual)
            {
                Assert.Equal(expected.Length, actual.Length);
                for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i], 4);
            }

            MCTSTree plain = Search(1), sharp = Search(0.5), flat = Search(2);
            Assert.True(Priors(plain.RootNode).Distinct().Count() > 1);
            AssertClose(Powered(Priors(plain.RootNode), 2), Priors(sharp.RootNode));
            AssertClose(Powered(Priors(plain.RootNode), 0.5), Priors(flat.RootNode));

            // A node below the root with its own priors over several moves in both searches (walked in step, breadth first):
            // the same relation there
            var queue = new Queue<(MCTSNode Plain, MCTSNode Sharp)>(plain.RootNode.Children.Zip(sharp.RootNode.Children));
            (MCTSNode Plain, MCTSNode Sharp)? shared = null;
            while (shared == null && queue.Count > 0)
            {
                var (a, b) = queue.Dequeue();
                if (a.HasPolicyPriors && b.HasPolicyPriors && a.Children.Count > 1 && a.Children.Count == b.Children.Count) shared = (a, b);
                else foreach (var pair in a.Children.Zip(b.Children)) queue.Enqueue(pair);
            }
            Assert.NotNull(shared);
            AssertClose(Powered(Priors(shared.Value.Plain), 2), Priors(shared.Value.Sharp));

            var invalid = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false);
            Assert.Throws<ArgumentOutOfRangeException>(() => invalid.PriorTemperature = 0);
        }

        [Fact]
        public void DirichletSamplesSumToOneWithTheExpectedSpread()
        {
            Random random = new(9);
            double[] mean = new double[4];
            const int Samples = 4000;
            for (int s = 0; s < Samples; s++)
            {
                double[] sample = MCTSSearch.Dirichlet(0.3, 4, random);
                Assert.Equal(1.0, sample.Sum(), 9);
                for (int i = 0; i < 4; i++) mean[i] += sample[i] / Samples;
            }
            Assert.All(mean, m => Assert.InRange(m, 0.22, 0.28));
        }

        [Theory]
        [InlineData("policy_tiny.onnx")]
        [InlineData("hybrid_tiny.onnx")]
        public void TheBatchingEvaluatorHandsEachSearchItsQueries(string model)
        {
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", model), provider: InferenceProvider.CPU);
            using var evaluator = new BatchingEvaluator([net], 64);
            Assert.NotNull(evaluator.Policy);
            Assert.Equal(net.Policy!.QueryLength, evaluator.Policy!.QueryLength);

            TestUtil.Seed(414);
            var vectorizer = new StateVectorizer();
            GameState first = TestUtil.NewGame(), second = TestUtil.NewGame();
            TestUtil.PlayUntil(second, TestUtil.IsFreeTurn);
            LeafValues a = evaluator.EvaluateAsync(vectorizer.Vectorize(first), false, withPolicy: true).Result;
            LeafValues b = evaluator.EvaluateAsync(vectorizer.Vectorize(second), false, withPolicy: true).Result;
            Assert.Equal(net.Evaluate(vectorizer.Vectorize(first), false, true).PolicyQueries!, a.PolicyQueries!);
            Assert.Equal(net.Evaluate(vectorizer.Vectorize(second), false, true).PolicyQueries!, b.PolicyQueries!);
        }

        [Fact]
        public void NetsWhoseQueriesDifferInLengthDontShareAnEvaluator()
        {
            // Both have a policy head and placements, but the hybrid's rows are longer by its place table: a shared evaluator
            // would cut one net's rows by the other's length
            StateValueNet token = new(PolicyModelPath, provider: InferenceProvider.CPU), hybrid = new(HybridModelPath, provider: InferenceProvider.CPU);
            Assert.Equal(token.HasPlacements, hybrid.HasPlacements);
            Assert.Equal(token.InputDim, hybrid.InputDim);
            Assert.Throws<ArgumentException>(() => new BatchingEvaluator([token, hybrid], 64));
            Assert.Throws<ArgumentException>(() => new MCTSAgent(0, TestUtil.NewGame(), valueNet: token, evaluator: new DirectEvaluator(hybrid)));
        }

        /// <summary>
        /// Moves of player 2 with the column of their logit in the place table, worked out here on their own: per intersection
        /// type its 54 intersections, then per edge type its 72 edges, then per map tile the robber with no victim and with the
        /// next, second and third player after the mover
        /// </summary>
        private static List<(Action Move, int Column)> EveryPlaceMove()
        {
            const sbyte Mover = 2;
            var moves = new List<(Action, int)>();
            for (int i = 0; i < ActionEncoding.IntersectionCount; i++)
            {
                moves.Add((new SettlementAction(Mover, i), i));
                moves.Add((new CityAction(Mover, i), 54 + i));
                moves.Add((new FirstInitialSettlementAction(Mover, i), 108 + i));
                moves.Add((new SecondInitialSettlementAction(Mover, i), 162 + i));
            }
            for (int e = 0; e < ActionEncoding.EdgeCount; e++)
            {
                moves.Add((new RoadAction(Mover, e), 216 + e));
                moves.Add((new FirstInitialRoadAction(Mover, e), 288 + e));
                moves.Add((new SecondInitialRoadAction(Mover, e), 360 + e));
            }
            for (int tile = 0; tile < ActionEncoding.TileCount; tile++)
            {
                moves.Add((new RobberAction(Mover, tile, null), 432 + tile * 4));
                for (int after = 1; after < 4; after++)
                    moves.Add((new RobberAction(Mover, tile, (sbyte)((Mover + after) % 4)), 432 + tile * 4 + after));
            }
            moves.Add((new EndTurnAction(Mover), -1));
            moves.Add((new RollAction(Mover), -1));
            return moves;
        }

        [Fact]
        public void PlaceIndexFollowsTheLayoutOfThePlaceTable()
        {
            // The same columns as test_location_policy.py's PlaceTableTest
            Assert.Equal(628, ActionEncoding.PlaceCount);
            (Action Move, int Column)[] expected =
            [
                (new SettlementAction(0, 5), 5), (new CityAction(0, 7), 61), (new FirstInitialSettlementAction(0, 53), 161),
                (new SecondInitialSettlementAction(0, 0), 162), (new RoadAction(0, 0), 216), (new FirstInitialRoadAction(0, 71), 359),
                (new SecondInitialRoadAction(0, 30), 390), (new RobberAction(1, 24, 3), 530), (new RobberAction(0, 48, null), 624),
                (new EndTurnAction(0), -1),
            ];
            short[] tokens = new short[ActionEncoding.MaxTokens];
            float[] weights = new float[ActionEncoding.MaxTokens];
            foreach ((Action move, int column) in expected.Concat(EveryPlaceMove()))
            {
                ActionEncoding.Encode(move, tokens, weights);
                Assert.True(column == ActionEncoding.PlaceIndex(tokens), $"{move}: column {ActionEncoding.PlaceIndex(tokens)}, expected {column}");
            }
        }

        [Fact]
        public void ThePlaceTableAfterTheQueriesAddsToEachPlaceMovesLogit()
        {
            const int Dim = 8;
            var random = new Random(7);
            float[] queries = Enumerable.Range(0, ActionEncoding.MoveTypeCount * Dim).Select(_ => (float)random.NextDouble() - 0.5f).ToArray();
            float[] embeddings = Enumerable.Range(0, ActionEncoding.VocabularySize * Dim).Select(_ => (float)random.NextDouble() - 0.5f).ToArray();
            // Every column its own value
            float[] places = Enumerable.Range(0, ActionEncoding.PlaceCount).Select(i => 1 + i * 0.01f).ToArray();
            List<(Action Move, int Column)> moves = EveryPlaceMove();
            List<Action> actions = moves.Select(move => move.Move).ToList();

            float[] readout = new float[actions.Count], hybrid = new float[actions.Count];
            ActionEncoding.Logits(queries, embeddings, Dim, actions, readout);
            ActionEncoding.Logits([.. queries, .. places], embeddings, Dim, actions, hybrid);
            for (int m = 0; m < moves.Count; m++)
            {
                float expected = moves[m].Column >= 0 ? places[moves[m].Column] : 0;
                Assert.True(Math.Abs(hybrid[m] - readout[m] - expected) < 1e-4, $"{moves[m].Move}: {hybrid[m] - readout[m]}, expected {expected}");
            }
        }

        [Fact]
        public void QueriesOfAnotherLengthAreAnError()
        {
            // Neither the queries alone nor the queries and the whole place table: the net and the encoding don't fit
            const int Dim = 8;
            foreach (int extra in new[] { -1, 1, ActionEncoding.PlaceCount - 1, ActionEncoding.PlaceCount + 1 })
                Assert.Throws<ArgumentException>(() => ActionEncoding.Logits(new float[ActionEncoding.MoveTypeCount * Dim + extra],
                    new float[ActionEncoding.VocabularySize * Dim], Dim, [new EndTurnAction(0)], new float[1]));
        }

        [Fact]
        public void AHybridNetScoresItsMovesAsPyTorchDoes()
        {
            StateValueNet net = new(HybridModelPath, provider: InferenceProvider.CPU);
            Assert.Equal(ActionEncoding.PlaceCount, net.Policy!.Places);
            Assert.Equal(ActionEncoding.MoveTypeCount * 8 + ActionEncoding.PlaceCount, net.Policy.QueryLength);

            System.Text.Json.Nodes.JsonNode fixture = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(HybridFixturePath))!;
            sbyte mover = (sbyte)(int)fixture["acting"]!;
            float[] state = fixture["state"]!.AsArray().Select(value => (float)(double)value!).ToArray();
            float[] expected = fixture["logits"]!.AsArray().Select(value => (float)(double)value!).ToArray();
            List<Action> moves = fixture["moves"]!.AsArray().Select(move =>
            {
                string type = (string)move![0]!;
                int place = move[1] is { } p ? (int)p : 0;
                sbyte? victim = move[2] is { } v ? (sbyte)(int)v : null;
                return type switch
                {
                    "Settlement" => new SettlementAction(mover, place),
                    "City" => new CityAction(mover, place),
                    "FirstInitialSettlement" => new FirstInitialSettlementAction(mover, place),
                    "SecondInitialSettlement" => new SecondInitialSettlementAction(mover, place),
                    "Road" => new RoadAction(mover, place),
                    "FirstInitialRoad" => new FirstInitialRoadAction(mover, place),
                    "SecondInitialRoad" => new SecondInitialRoadAction(mover, place),
                    "Robber" => new RobberAction(mover, place, victim),
                    "EndTurn" => (Action)new EndTurnAction(mover),
                    _ => throw new InvalidDataException($"unknown move type {type}"),
                };
            }).ToList();
            Assert.Equal(expected.Length, moves.Count);

            LeafValues values = net.Evaluate(new DenseTensor<float>(state, [1, state.Length]), withPlacements: false, withPolicy: true);
            float[] logits = new float[moves.Count];
            ActionEncoding.Logits(values.PolicyQueries!.AsSpan(0, net.Policy.QueryLength), net.Policy.Embeddings, net.Policy.Dim, moves, logits);
            // The queries and the place table come as float16
            for (int m = 0; m < moves.Count; m++)
                Assert.True(Math.Abs(logits[m] - expected[m]) < 2e-2, $"{moves[m]}: {logits[m]}, PyTorch {expected[m]}");
        }
    }
}
