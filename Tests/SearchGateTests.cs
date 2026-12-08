using Common;
using Simulation;

namespace Tests
{
    /// <summary>
    /// The gate the rooms' bots search through: so many searches at once, of the Hard ones fewer, a search waits for its turn,
    /// and a match lets an agent search only with a turn
    /// </summary>
    public class SearchGateTests
    {
        private static readonly SessionInfo Admin = new("admin", "Admin", Role.Admin, null);

        [Fact]
        public void SoManySearchesRunAtOnceAndFewerHardOnes()
        {
            SearchGate gate = new(2, 1);
            using CancellationTokenSource soon = new(TimeSpan.FromMilliseconds(200));
            IDisposable? hard = gate.Enter(SeatKind.PIMCHard, CancellationToken.None);
            Assert.NotNull(hard);
            Assert.Equal((1, 1), gate.Running);
            // A second Hard one waits (and gives up when cancelled, holding nothing), a Medium one runs beside the first
            Assert.Null(gate.Enter(SeatKind.MCTSHard, soon.Token));
            Assert.Equal((1, 1), gate.Running);
            IDisposable? medium = gate.Enter(SeatKind.PIMCMedium, CancellationToken.None);
            Assert.NotNull(medium);
            Assert.Equal((2, 1), gate.Running);
            // The gate is full: another waits until one ends
            Task<IDisposable?> waiting = Task.Run(() => gate.Enter(SeatKind.PIMCEasy, CancellationToken.None));
            Assert.False(waiting.Wait(200));
            medium!.Dispose();
            Assert.True(waiting.Wait(5000));
            Assert.NotNull(waiting.Result);
            // A turn given back twice counts once
            medium.Dispose();
            Assert.Equal((2, 1), gate.Running);
            hard!.Dispose();
            waiting.Result!.Dispose();
            Assert.Equal((0, 0), gate.Running);
            // A Hard search waiting for the others' turns gives its own back when cancelled
            IDisposable? a = gate.Enter(SeatKind.PIMCEasy, CancellationToken.None), b = gate.Enter(SeatKind.PIMCEasy, CancellationToken.None);
            using CancellationTokenSource later = new(TimeSpan.FromMilliseconds(200));
            Assert.Null(gate.Enter(SeatKind.PIMCHard, later.Token));
            Assert.Equal((2, 0), gate.Running);
            a!.Dispose();
            b!.Dispose();
            Assert.Throws<ArgumentOutOfRangeException>(() => new SearchGate(0, 1));
        }

        [SkippableFact]
        public void AMatchsBotsSearchOnlyWithATurnAndKeepNoTreeWithoutReuse()
        {
            TestUtil.SkipWithoutModel();
            TestUtil.Seed(51);
            using Match match = new(TestUtil.NewGame(), [SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.Builder, SeatKind.PIMCEasy], valueNetAvailable: true);
            match.Handle(Admin, new SetPlayback(new PlaybackState(false, false, 0)));
            SearchGate gate = new(1, 1);
            // The only turn is taken: the bots wait for it, nothing moves
            IDisposable taken = gate.Enter(SeatKind.PIMCEasy, CancellationToken.None)!;
            match.Start(analysis: false, gate: gate, reuseTrees: false);
            Thread.Sleep(600);
            Assert.Empty(match.Record.History);
            for (int seat = 0; seat < 4; seat++)
                if (match.AgentOf(seat) is Agents.MCTS.InformationSetMCTSAgent fair) Assert.False(fair.ReuseTree);
            taken.Dispose();
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (match.Record.History.Count < 8 && clock.ElapsedMilliseconds < 20000) Thread.Sleep(20);
            Assert.True(match.Record.History.Count >= 8);
            Assert.Contains(match.Record.History, e => e.Action?.PlayerIndex == 2);
            // A seat's new agent keeps to it too
            match.Handle(Admin, new SetSeat(2, SeatKind.PIMCMedium));
            Assert.False(Assert.IsType<Agents.MCTS.InformationSetMCTSAgent>(match.AgentOf(2)).ReuseTree);
        }
    }
}
