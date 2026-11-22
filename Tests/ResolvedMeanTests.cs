using Agents;
using Agents.Inference;
using Agents.MCTS;
using Arena;
using Common;

namespace Tests
{
    /// <summary>
    /// The open-hand tree's mean of a move under PUCT: by default its pending visits (leaves of a batch still in flight)
    /// count as results of 0 before the normalization to the tree's value range, where values that sit in a narrow band
    /// turn them into a large penalty. With MCTSTree.ResolvedMean (Arena option rm) the mean takes the resolved visits only,
    /// as ISMCTSTree's does, and the pending ones count in the exploration term only.
    /// </summary>
    public class ResolvedMeanTests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        private static MinMaxStats.Range Range(double low, double high)
        {
            MinMaxStats stats = new();
            stats.Update(low);
            stats.Update(high);
            return stats.GetRange();
        }

        [Fact]
        public void TheResolvedMeanLeavesThePendingVisitsOutOfTheMean()
        {
            // Four results (0.27 for player 0, 0.25 for player 1) and four visits still in flight, in a range from 0.2 to 0.3
            MCTSNode root = new(0);
            MCTSNode child = new(0, root) { Prior = 0.4f };
            for (int i = 0; i < 4; i++)
            {
                child.IncrementVisitCount();
                child.AddResults([0.27, 0.25, 0.24, 0.24]);
            }
            for (int i = 0; i < 4; i++) child.MarkPendingVisit();
            MinMaxStats.Range range = Range(0.2, 0.3);
            double exploration = 1.4 * 0.4 * 3.0 / (1 + 8);

            // Pending visits as results of 0: 0.27 * 4 / 8 = 0.135, normalized (0.135 - 0.2) / 0.1 = -0.65
            Assert.Equal(-0.65 + exploration, child.GetPUCT(1.4, 3.0, range, 0, false, 0.1), 6);
            // Resolved only: 0.27, normalized 0.7, the exploration term still with all eight visits
            Assert.Equal(0.7 + exploration, child.GetPUCT(1.4, 3.0, range, 0, false, 0.1, resolvedMean: true), 6);
            // Another player's value from the same visits, and turned around for the opponents of the paranoid model
            Assert.Equal(0.5 + exploration, child.GetPUCT(1.4, 3.0, range, 1, false, 0.1, resolvedMean: true), 6);
            Assert.Equal(0.3 + exploration, child.GetPUCT(1.4, 3.0, range, 0, true, 0.1, resolvedMean: true), 6);
        }

        [Fact]
        public void AMoveWithOnlyPendingVisitsGetsTheFirstPlayValue()
        {
            MCTSNode root = new(0);
            MCTSNode child = new(0, root) { Prior = 0.4f };
            child.MarkPendingVisit();
            child.MarkPendingVisit();
            double exploration = 1.4 * 0.4 * 3.0 / (1 + 2);
            Assert.Equal(0.35 + exploration, child.GetPUCT(1.4, 3.0, Range(0.2, 0.3), 0, false, 0.35, resolvedMean: true), 6);
            Assert.Equal(0.35 + exploration, child.GetPUCT(1.4, 3.0, Range(0.2, 0.3), 0, true, 0.35, resolvedMean: true), 6);
        }

        [Fact]
        public void TheTreeSearchesWithTheResolvedMean()
        {
            // The same seeded search twice is the same, with the resolved mean it differs: in batches of 16 the pending visits
            // shape where the batch goes (the first initial placement, with a move for every free intersection)
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            TestUtil.Seed(4131);
            GameState state = TestUtil.NewGame();
            uint[] RootVisits(bool resolvedMean)
            {
                var search = new MCTSSearch(new DirectEvaluator(net), new StateVectorizer(), 16, parallelSelection: false);
                MCTSTree tree = new(new GameState(state), (sbyte)state.Turn.PlayerIndex, 1.414, model: OpponentModel.MaxN, random: new Random(5))
                {
                    ResolvedMean = resolvedMean
                };
                search.Run(tree, 0, 800);
                return tree.RootNode.Children.Select(child => child.VisitCount).ToArray();
            }
            Assert.Equal(RootVisits(false), RootVisits(false));
            Assert.Equal(RootVisits(true), RootVisits(true));
            Assert.NotEqual(RootVisits(false), RootVisits(true));
        }

        [Fact]
        public void AnAgentSpecReadsTheResolvedMeanAndItsAgentUsesIt()
        {
            AgentSpec spec = AgentSpec.Parse("T=a.onnx=rm=f0.3");
            Assert.True(spec.ResolvedMean);
            Assert.Equal("T a.onnx MaxN f0.3 rm", spec.ToString());
            Assert.False(AgentSpec.Parse("T=a.onnx").ResolvedMean);

            // The agent it creates passes it to its tree at the next decision
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            TestUtil.Seed(4132);
            GameState state = TestUtil.NewGame();
            var agent = (MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}=rm").Create((sbyte)state.Turn.PlayerIndex, state, net, 64, 0);
            Assert.True(agent.ResolvedMean);
            agent.Act(state);
            Assert.True(agent.CurrentTree!.ResolvedMean);
            var plain = (MCTSAgent)AgentSpec.Parse($"T={PolicyModelPath}").Create((sbyte)state.Turn.PlayerIndex, state, net, 64, 0);
            plain.Act(state);
            Assert.False(plain.CurrentTree!.ResolvedMean);

            // Open-hand MCTS only: the information set search takes its mean from resolved visits anyway
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=rm=d4").Create(0, state, net, 64, 0));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={PolicyModelPath}=rm=is").Create(0, state, net, 64, 0));
        }
    }
}
