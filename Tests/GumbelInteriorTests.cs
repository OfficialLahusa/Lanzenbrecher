using Agents;
using Agents.Inference;
using Agents.MCTS;
using Arena;
using Common;
using SelfPlayCollector;

namespace Tests
{
    /// <summary>
    /// Gumbel MuZero's selection below the root (Danihelka et al., 2022, as mctx's gumbel_muzero_interior_action_selection
    /// with qtransform_completed_by_mix_value): the move with the highest π′(a) − N(a) / (1 + ΣN), π′ the softmax of log prior
    /// + (50 + most visits) * scale * completed Q rescaled to the moves' own band. The rule against an implementation of
    /// mctx's formula written out here, the tree's choices on hand-built nodes and after real searches with the tiny policy
    /// net, and the switches of the Arena, the self-play and the target check.
    /// </summary>
    public class GumbelInteriorTests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        /// <summary>
        /// mctx's interior choice written out from its source, independent of MCTSTree: _compute_mixed_value,
        /// _complete_qvalues, _rescale_qvalues, the visit scale, the softmax and _prepare_argmax_input. Returns the move and
        /// the gap between the best and the second best of the argmax input (to skip near ties).
        /// </summary>
        private static (int move, double gap) Reference(float[] priors, uint[] resolved, double[] values, uint[] visits, double nodeValue, double scale)
        {
            int n = priors.Length;
            // The mixed value: the node's value and the prior-weighted mean of the visited moves' values, by their visits
            double sumVisits = 0, sumProbs = 0, weightedQ = 0;
            uint maxVisit = 0;
            for (int i = 0; i < n; i++)
            {
                if (resolved[i] == 0) continue;
                sumVisits += resolved[i];
                sumProbs += priors[i];
                maxVisit = Math.Max(maxVisit, resolved[i]);
            }
            for (int i = 0; i < n; i++)
                if (resolved[i] > 0) weightedQ += priors[i] * values[i] / sumProbs;
            double mixed = sumVisits == 0 ? nodeValue : (nodeValue + sumVisits * weightedQ) / (sumVisits + 1);

            // Completed values, rescaled to their own min and max
            double[] completed = new double[n];
            for (int i = 0; i < n; i++) completed[i] = resolved[i] > 0 ? values[i] : mixed;
            double min = completed.Min(), max = completed.Max();
            double visitScale = 50 + maxVisit;
            double[] logits = new double[n];
            for (int i = 0; i < n; i++) logits[i] = Math.Log(priors[i]) + visitScale * scale * (completed[i] - min) / Math.Max(max - min, 1e-8);

            // Softmax, then the visits of the moves (in flight too) over one plus their sum
            double top = logits.Max(), sum = 0;
            double[] probs = new double[n];
            for (int i = 0; i < n; i++) sum += probs[i] = Math.Exp(logits[i] - top);
            double total = 0;
            foreach (uint v in visits) total += v;
            double[] input = new double[n];
            for (int i = 0; i < n; i++) input[i] = probs[i] / sum - visits[i] / (1 + total);

            int best = 0;
            for (int i = 1; i < n; i++)
                if (input[i] > input[best]) best = i;
            double second = double.NegativeInfinity;
            for (int i = 0; i < n; i++)
                if (i != best) second = Math.Max(second, input[i]);
            return (best, input[best] - second);
        }

        [Fact]
        public void TheChoiceFollowsHandComputedCases()
        {
            float[] priors = [0.2f, 0.5f, 0.3f];
            uint[] none = [0, 0, 0];
            double[] noValues = [double.NaN, double.NaN, double.NaN];
            // Nothing visited: every completed value is the node's, so π′ is the prior and the highest prior goes first
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice(priors, none, noValues, none, 0.4, 0.1));
            // A visit in flight counts in N though it has no result: 0.5 - 1 / 2 is below 0.3, so the third move goes next
            Assert.Equal(2, MCTSTree.GumbelInteriorChoice(priors, none, noValues, [0, 1, 0], 0.4, 0.1));

            // Equal priors, one visit each, values 0.3 and 0.7: rescaled 0 and 1, weighed (50 + 1) * 0.1, so π′ is 0.006 and
            // 0.994 and the better move goes next; with the values swapped the other
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice([0.5f, 0.5f], [1, 1], [0.3, 0.7], [1, 1], 0.5, 0.1));
            Assert.Equal(0, MCTSTree.GumbelInteriorChoice([0.5f, 0.5f], [1, 1], [0.7, 0.3], [1, 1], 0.5, 0.1));
            // The scale weighs the values against the prior: at 0.001 the prior of 0.6 wins (π′ 0.59 against 0.41), at 0.1 the value
            Assert.Equal(0, MCTSTree.GumbelInteriorChoice([0.6f, 0.4f], [1, 1], [0.3, 0.7], [1, 1], 0.5, 0.001));
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice([0.6f, 0.4f], [1, 1], [0.3, 0.7], [1, 1], 0.5, 0.1));

            // An unvisited move's completed value is the mixed value (0.45 + 3 * 0.475) / 4 = 0.46875 (the visited moves' mean
            // weighted by prior 0.475), so it sits at 0.34 of the band from 0.4 to 0.6: π′ of the three is 0.009, 0.970 and
            // 0.021, N / (1 + ΣN) 0.4, 0.4 and 0 with a visit in flight on the second. The second still leads (0.570 against
            // 0.021); with 10 more in flight on it (0.970 - 12 / 15 = 0.17) too, with 40 (0.970 - 42 / 45 = 0.036) too, and
            // with 60 the third goes next (0.970 - 62 / 65 = 0.016 against 0.021)
            float[] three = [0.5f, 0.3f, 0.2f];
            uint[] resolved = [2, 1, 0];
            double[] values = [0.4, 0.6, double.NaN];
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice(three, resolved, values, [2, 2, 0], 0.45, 0.1));
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice(three, resolved, values, [2, 12, 0], 0.45, 0.1));
            Assert.Equal(1, MCTSTree.GumbelInteriorChoice(three, resolved, values, [2, 42, 0], 0.45, 0.1));
            Assert.Equal(2, MCTSTree.GumbelInteriorChoice(three, resolved, values, [2, 62, 0], 0.45, 0.1));

            // A single move is the only choice
            Assert.Equal(0, MCTSTree.GumbelInteriorChoice([1f], [0], [double.NaN], [5], 0.3, 0.1));
        }

        [Fact]
        public void TheChoiceMatchesMctxsFormulaOnRandomNodes()
        {
            // Random nodes: up to 40 moves, some unvisited, some visits in flight, values and node values anywhere in [0, 1]
            Random random = new(17);
            int compared = 0;
            for (int t = 0; t < 4000; t++)
            {
                int n = random.Next(1, 41);
                float[] priors = new float[n];
                uint[] resolved = new uint[n], visits = new uint[n];
                double[] values = new double[n];
                float total = 0;
                for (int i = 0; i < n; i++) total += priors[i] = (float)(-Math.Log(1 - random.NextDouble()) + 1e-3);
                for (int i = 0; i < n; i++)
                {
                    priors[i] /= total;
                    resolved[i] = random.NextDouble() < 0.4 ? 0u : (uint)random.Next(1, 60);
                    values[i] = resolved[i] == 0 ? double.NaN : random.NextDouble();
                    visits[i] = resolved[i] + (uint)(random.NextDouble() < 0.3 ? random.Next(1, 4) : 0);
                }
                double nodeValue = random.NextDouble(), scale = new[] { 0.02, 0.1, 0.5 }[random.Next(3)];

                (int move, double gap) = Reference(priors, resolved, values, visits, nodeValue, scale);
                if (gap < 1e-9) continue;
                Assert.Equal(move, MCTSTree.GumbelInteriorChoice(priors, resolved, values, visits, nodeValue, scale));
                compared++;
            }
            // Near ties are rare
            Assert.True(compared > 3800, $"{compared} compared");
        }

        [Fact]
        public void TheVisitsFollowThePriorWhereTheValuesWeighNothing()
        {
            // A node whose moves' values are fixed, searched one visit at a time: with a scale near 0, π′ is the prior, and
            // the rule hands out the visits in its proportions (within a visit or two of prior * visits at every step)
            float[] priors = [0.45f, 0.25f, 0.15f, 0.1f, 0.05f];
            double[] fixedValues = [0.2, 0.9, 0.5, 0.4, 0.8];
            uint[] visits = new uint[priors.Length];
            double[] values = new double[priors.Length];
            for (int step = 1; step <= 1000; step++)
            {
                for (int i = 0; i < priors.Length; i++) values[i] = visits[i] == 0 ? double.NaN : fixedValues[i];
                visits[MCTSTree.GumbelInteriorChoice(priors, visits, values, visits, 0.5, 1e-9)]++;
                for (int i = 0; i < priors.Length; i++) Assert.InRange(visits[i], priors[i] * step - 2, priors[i] * step + 2);
            }

            // At mctx's scale the values count: the best move (0.9) takes most of the visits, the worst (0.2) loses its lead
            Array.Clear(visits);
            for (int step = 1; step <= 1000; step++)
            {
                for (int i = 0; i < priors.Length; i++) values[i] = visits[i] == 0 ? double.NaN : fixedValues[i];
                visits[MCTSTree.GumbelInteriorChoice(priors, visits, values, visits, 0.5, 0.1)]++;
            }
            Assert.Equal(1, Array.IndexOf(visits, visits.Max()));
            Assert.True(visits[1] > 600, $"the best move got {visits[1]} visits");
            Assert.True(visits[0] < 200, $"the worst move got {visits[0]} visits");
        }

        /// <summary>
        /// A node below the root of a fresh tree on a new game, decided by the given player, with two moves of equal prior
        /// and one result each: the decider's value is 0.7 for the first and 0.3 for the second, the owner's (seat 0) the
        /// other way round
        /// </summary>
        private static (MCTSTree tree, MCTSNode node, MCTSNode first, MCTSNode second) HandBuiltNode(int seed, sbyte decider)
        {
            TestUtil.Seed(seed);
            MCTSTree tree = new(TestUtil.NewGame(), 0, 1.414, model: OpponentModel.MaxN, random: new Random(seed));
            MCTSNode node = new(decider, tree.RootNode);
            MCTSNode first = new(MCTSNode.UnknownPlayer, node) { Prior = 0.5f };
            MCTSNode second = new(MCTSNode.UnknownPlayer, node) { Prior = 0.5f };
            node.PublishChildren([first, second], ownerDecides: false, decider);
            node.HasPriors = true;
            double[] Results(double deciders, double owners)
            {
                double[] results = [0.25, 0.25, 0.25, 0.25];
                results[decider] = deciders;
                results[0] = owners;
                return results;
            }
            foreach ((MCTSNode child, double[] results) in new[] { (first, Results(0.7, 0.2)), (second, Results(0.3, 0.8)) })
            {
                child.IncrementVisitCount();
                child.AddResults(results);
                node.IncrementVisitCount();
                node.AddResults(results);
            }
            return (tree, node, first, second);
        }

        [Fact]
        public void TheTreeChoosesBelowTheRootByTheDecidersOwnValues()
        {
            (MCTSTree tree, MCTSNode node, MCTSNode first, MCTSNode second) = HandBuiltNode(4141, decider: 2);
            tree.GumbelInteriorScale = 0.1;
            // Player 2's values make the first move the better one (the owner's the second)
            Assert.Same(first, tree.SelectChild(node));

            // Visits in flight count in N: π′ is 0.99394 and 0.00606, so the first leads while 0.98788 is above k / (3 + k)
            // for k visits in flight on it, up to 244, and the second goes next from 245
            for (int k = 0; k < 244; k++) first.MarkPendingVisit();
            Assert.Same(first, tree.SelectChild(node));
            first.MarkPendingVisit();
            Assert.Same(second, tree.SelectChild(node));
        }

        [Fact]
        public void TheScaleOfTheTreeWeighsTheValues()
        {
            // Priors 0.6 and 0.4 against the decider's values 0.3 and 0.7: the scale decides as in the hand-computed cases
            (MCTSTree tree, MCTSNode node, MCTSNode first, MCTSNode second) = HandBuiltNode(4142, decider: 1);
            first.Prior = 0.4f;
            second.Prior = 0.6f;
            tree.GumbelInteriorScale = 0.1;
            Assert.Same(first, tree.SelectChild(node));
            tree.GumbelInteriorScale = 0.001;
            Assert.Same(second, tree.SelectChild(node));
        }

        [Fact]
        public void TheRootKeepsPUCTUnlessTheGumbelRootSearchesIt()
        {
            // The root of a new game's first placement, expanded by hand: one move with almost all the prior and three visits
            // in flight on it, the others unvisited. PUCT goes to an unvisited move (first play value 0.4 against 0.34 for the
            // move in flight), the interior rule would stay on the top move (0.97 - 3 / 4 = 0.22 against 0.0006)
            TestUtil.Seed(4143);
            GameState state = TestUtil.NewGame();
            MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(1));
            tree.ExpandNode(tree.RootNode, new GameState(state));
            MCTSNode[] children = [.. tree.RootNode.Children];
            Assert.True(children.Length > 20);
            float[] priors = new float[children.Length];
            Array.Fill(priors, 0.03f / (children.Length - 1));
            priors[0] = 0.97f;
            tree.ApplyPriors(tree.RootNode, priors);
            for (int k = 0; k < 3; k++) children[0].MarkPendingVisit();

            uint[] resolved = new uint[children.Length], visits = children.Select(child => child.VisitCount).ToArray();
            double[] values = Enumerable.Repeat(double.NaN, children.Length).ToArray();
            Assert.Equal(0, MCTSTree.GumbelInteriorChoice(priors, resolved, values, visits, 0.25, 0.1));

            tree.GumbelInteriorScale = 0.1;
            Assert.NotSame(children[0], tree.SelectChild(tree.RootNode));
            tree.GumbelInteriorScale = 0;
            Assert.NotSame(children[0], tree.SelectChild(tree.RootNode));
        }

        /// <summary>
        /// Every expanded node below the root with two moves or more that a player decides: its children's priors, resolved
        /// visits, the decider's values, all visits and the node's own value, as SelectChild would read them
        /// </summary>
        private static IEnumerable<(MCTSNode node, float[] priors, uint[] resolved, double[] values, uint[] visits, double nodeValue)> InteriorNodes(MCTSTree tree)
        {
            Stack<MCTSNode> open = new(tree.RootNode.Children);
            while (open.Count > 0)
            {
                MCTSNode node = open.Pop();
                foreach (MCTSNode child in node.Children) open.Push(child);
                if (node.IsOutputRandomnessGroup || node.Children.Count < 2 || node.DeciderIndex < 0) continue;
                MCTSNode[] children = [.. node.Children];
                int decider = node.DeciderIndex;
                uint[] resolved = children.Select(child => child.ResolvedVisitCount).ToArray();
                double[] values = children.Select(child => child.ResolvedVisitCount == 0 ? double.NaN : child.PlayerScore(decider) / child.ResolvedVisitCount).ToArray();
                double nodeValue = node.ResolvedVisitCount == 0 ? 0.25 : node.PlayerScore(decider) / node.ResolvedVisitCount;
                yield return (node, children.Select(child => child.Prior).ToArray(), resolved, values, children.Select(child => child.VisitCount).ToArray(), nodeValue);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ASearchChoosesBelowTheRootByTheRule(bool gumbelRoot)
        {
            // A search of the first placement with the tiny policy net, the Gumbel root on or off: afterwards every interior
            // node's next choice is the rule's on its children's numbers, the decider's own values, also where another
            // player than the owner decides (the second placement onwards)
            TestUtil.Seed(4144);
            GameState state = TestUtil.NewGame();
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false)
            {
                GumbelInterior = true, GumbelConsidered = gumbelRoot ? 16 : 0
            };
            MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(2));
            search.Run(tree, 0, 1500);
            Assert.Equal(0.1, tree.GumbelInteriorScale);

            int checkedNodes = 0, others = 0;
            foreach ((MCTSNode node, float[] priors, uint[] resolved, double[] values, uint[] visits, double nodeValue) in InteriorNodes(tree))
            {
                if (resolved.All(v => v == 0)) continue;
                (int move, double gap) = Reference(priors, resolved, values, visits, nodeValue, 0.1);
                if (gap < 1e-9) continue;
                Assert.Same(node.Children[move], tree.SelectChild(node));
                checkedNodes++;
                if (node.DeciderIndex != state.Turn.PlayerIndex) others++;
            }
            Assert.True(checkedNodes > 20, $"{checkedNodes} nodes checked");
            Assert.True(others > 5, $"{others} nodes of other deciders checked");
        }

        [Fact]
        public void TheSwitchChangesTheSearchAndASeededSearchRepeats()
        {
            // The same seeded search twice is the same; the interior rule grows another tree than PUCT below the root
            TestUtil.Seed(4145);
            GameState state = TestUtil.NewGame();
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            uint[] RootVisits(bool interior)
            {
                var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { GumbelInterior = interior };
                MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(5));
                search.Run(tree, 0, 800);
                Assert.Equal(interior ? 0.1 : 0, tree.GumbelInteriorScale);
                return tree.RootNode.Children.Select(child => child.VisitCount).ToArray();
            }
            Assert.Equal(RootVisits(true), RootVisits(true));
            Assert.NotEqual(RootVisits(false), RootVisits(true));

            // The search hands its value scale to the tree, and turned off again PUCT is back
            var toggled = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { GumbelInterior = true, GumbelValueScale = 0.05 };
            MCTSTree reused = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN);
            toggled.Run(reused, 0, 64);
            Assert.Equal(0.05, reused.GumbelInteriorScale);
            toggled.GumbelInterior = false;
            toggled.Run(reused, 0, 64);
            Assert.Equal(0, reused.GumbelInteriorScale);
        }

        [Fact]
        public void TheInteriorRuleRefusesWhatItCannotDo()
        {
            TestUtil.Seed(4146);
            GameState state = TestUtil.NewGame();
            sbyte owner = (sbyte)state.Turn.PlayerIndex;
            // It ranks by the decider's own values, which only MaxN records for every player
            Assert.Throws<InvalidOperationException>(() => new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Random).GumbelInteriorScale = 0.1);
            Assert.Throws<InvalidOperationException>(() => new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Paranoid).GumbelInteriorScale = 0.1);
            Assert.Throws<ArgumentOutOfRangeException>(() => new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.MaxN).GumbelInteriorScale = -0.1);
            // Off is fine under any model
            new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Paranoid).GumbelInteriorScale = 0;

            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false) { GumbelInterior = true };
            Assert.Throws<InvalidOperationException>(() => search.Run(new MCTSTree(new GameState(state), owner, 1.414, model: OpponentModel.Paranoid), 0, 64));
            // Not in the information set tree yet
            Assert.Throws<NotSupportedException>(() => search.Run(new ISMCTSTree(state, new BeliefTracker(owner, state)), 0, 64));
            // Without it the information set tree searches as before
            search.GumbelInterior = false;
            search.Run(new ISMCTSTree(state, new BeliefTracker(owner, state)), 0, 64);
        }

        [Fact]
        public void AnAgentSpecReadsTheInteriorRule()
        {
            // gi is read before the one-letter g (the reuse decay); off is the default and not shown
            AgentSpec spec = AgentSpec.Parse("T=a.onnx=gi=g0.5");
            Assert.True(spec.GumbelInterior);
            Assert.Equal(0.5, spec.ReuseDecay);
            Assert.Equal("T a.onnx MaxN gi g0.5", spec.ToString());
            Assert.Equal("T a.onnx MaxN gr16 gi", AgentSpec.Parse("T=a.onnx=gr16=gi").ToString());
            Assert.False(AgentSpec.Parse("T=a.onnx").GumbelInterior);

            // The agent it creates passes it to its tree at the next decision
            TestUtil.Seed(4147);
            GameState state = TestUtil.NewGame();
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            var agent = (MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}=gi").Create((sbyte)state.Turn.PlayerIndex, state, net, 200, 0);
            Assert.True(agent.GumbelInterior);
            agent.Act(state);
            Assert.Equal(0.1, agent.CurrentTree!.GumbelInteriorScale);
            var plain = (MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}").Create((sbyte)state.Turn.PlayerIndex, state, net, 200, 0);
            plain.Act(state);
            Assert.Equal(0, plain.CurrentTree!.GumbelInteriorScale);

            // Open-hand MCTS with MaxN only; unlike the Gumbel root it needs no iteration budget
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gi=d4").Create(0, state, net, 64, 0));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gi=is").Create(0, state, net, 64, 0));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=gi=Paranoid").Create(0, state, net, 64, 0));
            Assert.True(((MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}=gi").Create(0, state, net, 0, 0.05)).GumbelInterior);
        }

        [Fact]
        public void SelfPlayAndTheTargetCheckReadTheInteriorRule()
        {
            SelfPlaySettings settings = SelfPlayCollector.CommandLine.Parse(["--gumbel-interior"]).Settings;
            Assert.True(settings.GumbelInterior);
            Assert.False(SelfPlayCollector.CommandLine.Parse([]).Settings.GumbelInterior);
            Assert.Contains("--gumbel-interior", SelfPlayCollector.CommandLine.Usage);

            // Every self-play search gets it, full or not, with the Gumbel root or PUCT at the root
            var search = new MCTSSearch(new DirectEvaluator(new StateValueNet(PolicyModelPath, provider: InferenceProvider.CPU)), new StateVectorizer(), 16, parallelSelection: false);
            Random random = new(1);
            foreach (SelfPlaySettings each in new[] { settings, settings with { GumbelConsidered = 16 } })
                foreach ((bool full, bool sampled) in new[] { (true, false), (false, true), (false, false) })
                {
                    SelfPlayGame.ConfigureSearch(search, each, full, sampled, random);
                    Assert.True(search.GumbelInterior);
                }
            SelfPlayGame.ConfigureSearch(search, new SelfPlaySettings(), full: true, sampled: false, random);
            Assert.False(search.GumbelInterior);

            // The target check: the shallow searches (noisy and clean) with it, the deep one PUCT throughout, the reference
            TargetCheckSettings check = TargetCheckSettings.Parse(["run", "out.jsonl", "--gumbel-interior", "--gumbel-root", "16"]);
            Assert.True(check.GumbelInterior);
            TargetCheck.ConfigureSearch(search, check, "shallow", 0.25);
            Assert.True(search.GumbelInterior);
            TargetCheck.ConfigureSearch(search, check, "clean", 0.0);
            Assert.True(search.GumbelInterior);
            TargetCheck.ConfigureSearch(search, check, "deep", 0.0);
            Assert.False(search.GumbelInterior);
            Assert.Equal(0, search.GumbelConsidered);
            TargetCheck.ConfigureSearch(search, TargetCheckSettings.Parse(["run", "out.jsonl"]), "shallow", 0.25);
            Assert.False(search.GumbelInterior);
            Assert.Contains("--gumbel-interior", TargetCheckSettings.Usage);
        }
    }
}
