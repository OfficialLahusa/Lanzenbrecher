using Agents;
using Agents.MCTS;
using Common;
using Common.Actions;
using Simulation;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The gate the rooms' bots search through: so many searches at once, of the Hard ones fewer, a search waits for its turn,
    /// and a match lets an agent search only with a turn, while a move with nothing to judge needs none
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

        // A position on turn whose player has nothing but the roll to play
        private static GameState BeforeARoll(int seed)
        {
            TestUtil.Seed(seed);
            GameState position = TestUtil.NewGame();
            Assert.True(TestUtil.PlayUntil(position, s => s.Turn.TypeOfRound == TurnState.RoundType.Normal && s.Turn.MustRoll && MCTSTree.GetValidActions(s).Count == 1));
            return position;
        }

        [SkippableTheory]
        [InlineData(61)]
        [InlineData(62)]
        [InlineData(63)]
        public void AMoveWithNothingToJudgeIsPlayedWithoutATurnAndNothingElseIs(int seed)
        {
            TestUtil.SkipWithoutModel();
            GameState position = BeforeARoll(seed);
            position.Settings.FreeTrade = true;
            using Match match = new(new GameState(position), [SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.PIMCEasy], valueNetAvailable: true);
            match.Handle(Admin, new SetPlayback(new PlaybackState(false, false, 0)));
            SearchGate gate = new(1, 1);
            // Another room searches all the while
            using IDisposable taken = gate.Enter(SeatKind.PIMCEasy, CancellationToken.None)!;
            match.Start(analysis: false, gate: gate, reuseTrees: false);
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (match.Record.History.Count == 0 && clock.ElapsedMilliseconds < 10000) Thread.Sleep(10);
            Thread.Sleep(600);
            // The roll came at once, and after it whatever left nothing to judge
            Action[] played = [.. match.Record.History.Select(e => e.Action!)];
            Assert.NotEmpty(played);
            Assert.IsType<RollAction>(played[0]);
            foreach (Action action in played)
            {
                Assert.Single(MCTSTree.GetValidActions(position));
                Assert.Equal(0, TradeOffers.OfferCandidates(position, action.PlayerIndex).recipients);
                action.Clone().Apply(position);
            }
            // The game waits for a turn to search at a decision with something to judge
            Assert.True(MCTSTree.GetValidActions(position).Count > 1 || TradeOffers.OfferCandidates(position, (sbyte)position.Turn.PlayerIndex).recipients > 0);
            Assert.Equal((1, 0), gate.Running);
        }

        [Fact]
        public void NothingIsToJudgeOnlyWithASingleMoveAndNoOfferToMakeOrAnswer()
        {
            TestUtil.Seed(5);
            GameState roll = TestUtil.EmptyNormalTurn(0, mustRoll: true), end = TestUtil.EmptyNormalTurn(0);
            roll.Settings.FreeTrade = end.Settings.FreeTrade = true;
            Assert.True(Match.NothingToJudge(roll, 0));
            Assert.True(Match.NothingToJudge(end, 0));
            // Before the roll nobody offers anything, whatever they hold
            TestUtil.GiveCards(roll, 0, ResourceCardType.Wool, 1);
            Assert.True(Match.NothingToJudge(roll, 0));

            // The end of the turn is still the only move with a card in hand, but the card can be offered, and the bot judges
            // the offers with the net first
            GameState card = new(end);
            card.Settings.FreeTrade = true;
            TestUtil.GiveCards(card, 0, ResourceCardType.Wool, 1);
            Assert.Single(MCTSTree.GetValidActions(card));
            Assert.False(Match.NothingToJudge(card, 0));
            // The cards of the seat on turn count, whichever it is
            GameState second = TestUtil.EmptyNormalTurn(1);
            second.Settings.FreeTrade = true;
            Assert.True(Match.NothingToJudge(second, 1));
            TestUtil.GiveCards(second, 1, ResourceCardType.Wool, 1);
            Assert.False(Match.NothingToJudge(second, 1));
            // Without trades between players it can't
            GameState off = new(card);
            off.Settings.FreeTrade = false;
            Assert.True(Match.NothingToJudge(off, 0));
            // A choice of two: a development card or the end of the turn
            TestUtil.GiveCards(off, 0, ResourceCardType.Ore, 1);
            TestUtil.GiveCards(off, 0, ResourceCardType.Grain, 1);
            Assert.Equal(2, MCTSTree.GetValidActions(off).Count);
            Assert.False(Match.NothingToJudge(off, 0));

            // The answer to an offer is the net's to judge
            GameState offered = new(card);
            new OfferTradeAction(0, FreeTradeTests.Cards((ResourceCardType.Wool, 1)), FreeTradeTests.Cards((ResourceCardType.Ore, 1)), 0b0010).Apply(offered);
            Assert.NotNull(offered.Turn.PendingTrade);
            Assert.False(Match.NothingToJudge(offered, 1));
        }
    }
}
