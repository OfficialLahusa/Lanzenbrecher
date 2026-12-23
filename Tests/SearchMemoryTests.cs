using System.Diagnostics;
using System.Runtime.CompilerServices;
using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Simulation;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The memory of the bots' searches: a fair agent's tree goes once a move is played or the agent starts over, so a bot
    /// that waits for its next turn holds none, and in a room it goes with the search's turn at the gate. The trees are
    /// watched through weak references, so anything that still holds one shows, not only the agent's own field
    /// </summary>
    public class SearchMemoryTests
    {
        private static readonly SessionInfo Admin = new("admin", "Admin", Role.Admin, null);

        private static InformationSetMCTSAgent NewAgent(GameState state, bool reuse)
        {
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", "view_tiny.onnx"), provider: InferenceProvider.CPU);
            MCTSAgent search = new((sbyte)state.Turn.PlayerIndex, state, valueNet: net, iterationLimit: 256, leavesPerBatch: 16) { ReuseTree = reuse };
            return new InformationSetMCTSAgent(search, state, seed: 2);
        }

        // Searches a decision and gives the move with weak references to the tree and its root (in a method of its own, so no
        // local of the test keeps them alive)
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (Action move, WeakReference tree, WeakReference root) Search(InformationSetMCTSAgent agent, GameState state)
        {
            Action move = agent.Act(new GameState(state));
            ISMCTSTree tree = agent.LastTree!;
            Assert.True(tree.RootNode.Children.Count > 1);
            return (move, new WeakReference(tree), new WeakReference(tree.RootNode));
        }

        private static void Collect()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheTreeOfADecisionGoesOnceAMoveIsPlayed(bool reuse)
        {
            TestUtil.Seed(36);
            GameState state = TestUtil.NewGame();
            InformationSetMCTSAgent agent = NewAgent(state, reuse);
            (Action move, WeakReference tree, WeakReference root) = Search(agent, state);
            // The finished search stays to be shown until the move is played
            Collect();
            Assert.True(tree.IsAlive);
            Assert.True(agent.GetRootMoves().moves.Count > 1);

            move.Apply(state);
            agent.HandleAction(move);
            Collect();
            Assert.False(tree.IsAlive, "the tree is still held");
            Assert.False(root.IsAlive, "the root is still held");
            Assert.Null(agent.LastTree);
            Assert.Null(agent.GetRootMoves().state);
            // Only the subtree of the move goes on, where trees are reused
            Assert.Equal(reuse, agent.ReusableRoot != null);
        }

        [Theory]
        [InlineData("reset", false)]
        [InlineData("reset", true)]
        [InlineData("reset with beliefs", false)]
        [InlineData("reset with beliefs", true)]
        [InlineData("forget", false)]
        [InlineData("forget", true)]
        public void AnAgentThatStartsOverOrForgetsItsSearchHoldsNoTree(string how, bool reuse)
        {
            TestUtil.Seed(36);
            GameState state = TestUtil.NewGame();
            InformationSetMCTSAgent agent = NewAgent(state, reuse);
            (_, WeakReference tree, WeakReference root) = Search(agent, state);
            if (how == "reset") agent.ResetToState(state);
            else if (how == "reset with beliefs") agent.ResetTo(state, new BeliefTracker(agent.PlayerIndex, state));
            else agent.ForgetSearch();
            Collect();
            Assert.False(tree.IsAlive, "the tree is still held");
            Assert.False(root.IsAlive, "the root is still held");
            Assert.Null(agent.LastTree);
            Assert.Null(agent.ReusableRoot);
            Assert.Null(agent.GetRootMoves().state);
        }

        [Fact]
        public void TheOpenHandAgentForgetsItsSearchToo()
        {
            TestUtil.Seed(36);
            GameState state = TestUtil.NewGame();
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", "plain_tiny.onnx"), provider: InferenceProvider.CPU);
            MCTSAgent agent = new((sbyte)state.Turn.PlayerIndex, state, valueNet: net, iterationLimit: 256, leavesPerBatch: 16);
            agent.Act(new GameState(state));
            Assert.NotNull(agent.Tree);
            agent.ForgetSearch();
            Assert.Null(agent.Tree);
            // And searches on from there
            Assert.True(agent.Act(new GameState(state)).IsValidFor(state));
        }

        [SkippableTheory]
        // A room: the tree goes with the search's turn at the gate, though the move waits for the pause between moves
        [InlineData(false, false, false)]
        // Somebody watches the search, or the next one goes on with it: it stays until the move is played
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        public void InARoomAFinishedSearchLeavesNoTreeWhileItsMoveWaits(bool analysis, bool reuseTrees, bool keeps)
        {
            TestUtil.SkipWithoutModel();
            TestUtil.Seed(51);
            using Match match = new(TestUtil.NewGame(), [SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy], valueNetAvailable: true);
            // A pause long enough that the first move is never played during the test
            match.Handle(Admin, new SetPlayback(new PlaybackState(false, false, 600)));
            SearchGate gate = new(1, 1);
            // The gate is taken until the match has its settings, so the first search finds them
            IDisposable taken = gate.Enter(SeatKind.PIMCEasy, CancellationToken.None)!;
            match.Start(analysis: analysis, gate: gate, reuseTrees: reuseTrees);
            InformationSetMCTSAgent fair = Assert.IsType<InformationSetMCTSAgent>(match.AgentOf(match.Record.State.Turn.PlayerIndex));
            taken.Dispose();
            Stopwatch clock = Stopwatch.StartNew();
            while ((fair.Search.LastSearch == null || gate.Running != (0, 0)) && clock.ElapsedMilliseconds < 20000) Thread.Sleep(5);
            Assert.NotNull(fair.Search.LastSearch);
            Assert.Equal((0, 0), gate.Running);
            Assert.Empty(match.Record.History);
            Assert.Equal(keeps, fair.LastTree != null);
        }

        [Fact]
        public void TheBotOfAPlayerOutOfTimeLeavesNoTreeInARoomEither()
        {
            TestUtil.Seed(36);
            GameState state = TestUtil.NewGame();
            using Match match = new(new GameState(state), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human], valueNetAvailable: false);
            match.Start(analysis: false, gate: new SearchGate(1, 1), reuseTrees: false);
            InformationSetMCTSAgent fair = NewAgent(state, reuse: false);
            Search(fair, state);
            Assert.NotNull(fair.LastTree);
            match.SearchEnded(new Match.TurnFinisher(fair));
            Assert.Null(fair.LastTree);
        }
    }
}
