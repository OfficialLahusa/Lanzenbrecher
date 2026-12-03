using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using static Common.ResourceCardType;
using static Tests.FreeTradeTests;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// How far short of the win a player has to be before agents stop helping them in trades (the leader distance)
    /// </summary>
    public class LeaderDistanceTests
    {
        private static string PlainModelPath => TestUtil.FixturePath("ValueNet", "plain_tiny.onnx");

        /// <summary>
        /// A good offer for the responder (two ore and a grain for a lumber) from an offerer with the given points
        /// </summary>
        private static (GameState state, sbyte responder) GoodOfferFrom(byte points)
        {
            (GameState state, sbyte active) = MainPhase();
            sbyte responder = Seat(active, 1);
            state.Players[active].VictoryPoints.SettlementPoints = points;
            Play(state, new OfferTradeAction(active, Cards((Ore, 2), (Grain, 1)), Cards((Lumber, 1)), To(responder)));
            return (state, responder);
        }

        [Fact]
        public void AnswersTurnDownAPlayerWithinTheDistance()
        {
            // 10 points win: with the default of 2 an offerer at 7 still gets the trade, with 3 not; one at 6 gets it with 3
            (GameState seven, sbyte responder) = GoodOfferFrom(7);
            Assert.True(TradeDecisions.Decide(seven, responder) is RespondToTradeAction { Accept: true });
            Assert.True(TradeDecisions.Decide(seven, responder, leaderDistance: 3) is RespondToTradeAction { Accept: false });
            (GameState six, _) = GoodOfferFrom(6);
            Assert.True(TradeDecisions.Decide(six, responder, leaderDistance: 3) is RespondToTradeAction { Accept: true });
            (GameState eight, _) = GoodOfferFrom(8);
            Assert.True(TradeDecisions.Decide(eight, responder) is RespondToTradeAction { Accept: false });
        }

        [Fact]
        public void OffersLeaveOutPlayersWithinTheDistanceByTheirPublicPoints()
        {
            (GameState state, sbyte active) = MainPhase();
            state.Players[active].ResourceCards = Cards((Lumber, 1), (Brick, 1), (Wool, 1), (Ore, 2));
            sbyte leader = Seat(active, 1), hiding = Seat(active, 2), other = Seat(active, 3);
            state.Players[leader].VictoryPoints.SettlementPoints = 7;
            // A hidden victory point card doesn't count: 6 public points stay outside a distance of 3
            state.Players[hiding].VictoryPoints.SettlementPoints = 6;
            state.Players[hiding].VictoryPoints.DevelopmentCardPoints = 1;

            Assert.Equal(To(leader, hiding, other), TradeOffers.OfferCandidates(state, active).recipients);
            Assert.Equal(To(hiding, other), TradeOffers.OfferCandidates(state, active, leaderDistance: 3).recipients);

            // An agent's offers follow its own distance
            BuilderAgent strict = new BuilderAgent(active);
            strict.Offers.LeaderDistance = 3;
            Assert.Equal(To(hiding, other), ((OfferTradeAction)strict.Act(new GameState(state))).Recipients);
            Assert.Equal(To(leader, hiding, other), ((OfferTradeAction)new BuilderAgent(active).Act(new GameState(state))).Recipients);
        }

        [Fact]
        public void AnAgentWithinTheDistanceItselfStillOffers()
        {
            // Whether others would take its offers is their rule, the default, not its own
            (GameState state, sbyte active) = MainPhase();
            state.Players[active].ResourceCards = Cards((Lumber, 1), (Brick, 1), (Wool, 1), (Ore, 2));
            state.Players[active].VictoryPoints.SettlementPoints = 7;
            BuilderAgent strict = new BuilderAgent(active);
            strict.Offers.LeaderDistance = 3;
            Assert.IsType<OfferTradeAction>(strict.Act(new GameState(state)));
        }

        // The responder wants lumber and a little every card, the offerer ore (as in TradeOfferTests)
        private static Func<IReadOnlyList<GameState>, double[]> CounterValues(int offerer, int responder) => states => states.SelectMany(state =>
        {
            uint Of(int seat, ResourceCardType type) => state.Players[seat].ResourceCards.Get(type);
            return Enumerable.Range(0, 4).Select(player =>
                player == offerer ? 0.05 * Of(offerer, Ore) - 0.03 * Of(responder, Lumber)
                : player == responder ? 0.05 * Of(responder, Lumber) + 0.002 * Of(responder, Brick) + 0.001 * state.Players[responder].ResourceCards.Count()
                : 0);
        }).ToArray();

        [Fact]
        public void CounteroffersGoToNoPlayerWithinTheDistance()
        {
            (GameState state, sbyte active) = MainPhase();
            sbyte responder = Seat(active, 1);
            state.Players[active].VictoryPoints.SettlementPoints = 7;
            Play(state, new OfferTradeAction(active, Cards((Wool, 1)), Cards((Grain, 1)), To(responder, Seat(active, 2))));
            var values = CounterValues(active, responder);

            Assert.NotNull(new TradeOffers { Counters = true, MaxCards = 2, Prune = 0 }.DecideCounter(state, responder, _ => [state], values));
            Assert.Null(new TradeOffers { Counters = true, MaxCards = 2, Prune = 0, LeaderDistance = 3 }.DecideCounter(state, responder, _ => [state], values));
        }

        [Fact]
        public void AnMCTSAgentAnswersAndOffersWithItsDistance()
        {
            StateValueNet net = new(PlainModelPath, provider: InferenceProvider.CPU);
            (GameState state, sbyte active) = MainPhase();
            sbyte responder = Seat(active, 1);
            state.Players[active].VictoryPoints.SettlementPoints = 7;
            Play(state, new OfferTradeAction(active, Cards((Ore, 2), (Grain, 1)), Cards((Lumber, 1)), To(responder)));

            // An agent that takes any trade (no margin, no fairness), unless the offerer is within its distance; then it
            // turns the offer down without a counteroffer either
            MCTSAgent agent = new MCTSAgent(responder, state, valueNet: net, iterationLimit: 16, leavesPerBatch: 8) { AnswerMargin = -1, AnswerFairness = 0 };
            Assert.Equal(TradeDecisions.DefaultLeaderDistance, agent.LeaderDistance);
            Assert.True(agent.Act(new GameState(state)) is RespondToTradeAction { Accept: true });

            agent.LeaderDistance = 3;
            Assert.Equal(3, agent.Offers.LeaderDistance);
            Assert.True(agent.Act(new GameState(state)) is RespondToTradeAction { Accept: false });
        }

        [Fact]
        public void TheDistanceIsNotNegative()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new TradeOffers { LeaderDistance = -1 });
        }
    }
}
