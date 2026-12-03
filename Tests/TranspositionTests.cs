using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using static Tests.FreeTradeTests;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The count of positions that repeat within the turn being decided (TurnTranspositions)
    /// </summary>
    public class TranspositionTests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        /// <summary>
        /// The main phase after the roll, with a hand for exactly one road and one development card, and two roads the
        /// player on turn can build one after the other
        /// </summary>
        private static (GameState state, sbyte active, RoadAction first, RoadAction second) TwoRoads()
        {
            (GameState state, sbyte active) = MainPhase(freeTrade: false);
            state.Players[active].ResourceCards = Cards((ResourceCardType.Lumber, 2), (ResourceCardType.Brick, 2), (ResourceCardType.Wool, 1),
                (ResourceCardType.Grain, 1), (ResourceCardType.Ore, 1));
            List<RoadAction> roads = MCTSTree.GetValidActions(state).OfType<RoadAction>().ToList();
            foreach (RoadAction first in roads)
            {
                foreach (RoadAction second in roads.Where(road => road.EdgeIndex != first.EdgeIndex))
                {
                    GameState after = new GameState(state);
                    first.Clone().Apply(after);
                    if (MCTSTree.GetValidActions(after).OfType<RoadAction>().Any(road => road.EdgeIndex == second.EdgeIndex))
                        return (state, active, first, second);
                }
            }
            throw new InvalidOperationException("No two roads to build one after the other");
        }

        private static MCTSNode Child(MCTSNode parent, Action? move, int visits, bool group = false)
        {
            MCTSNode node = new(MCTSNode.UnknownPlayer, parent, move, isOutputRandomnessGroup: group);
            for (int i = 0; i < visits; i++) node.IncrementVisitCount();
            return node;
        }

        private static void Publish(MCTSNode node, sbyte decider, params MCTSNode[] children) =>
            node.PublishChildren(children, ownerDecides: true, decider);

        [Fact]
        public void TwoOrdersOfTheSameRoadsAreOnePositionAndLaterTurnsDoNotCount()
        {
            (GameState state, sbyte active, RoadAction first, RoadAction second) = TwoRoads();
            MCTSTree tree = new(new GameState(state), active, 1.414, model: OpponentModel.MaxN);
            for (int i = 0; i < 9; i++) tree.RootNode.IncrementVisitCount();

            MCTSNode a = Child(tree.RootNode, first, 3), b = Child(tree.RootNode, second, 2), end = Child(tree.RootNode, new EndTurnAction(active), 1);
            // A road never visited is no position of the search
            MCTSNode unvisited = Child(tree.RootNode, MCTSTree.GetValidActions(state).OfType<RoadAction>().First(road => road.EdgeIndex != first.EdgeIndex && road.EdgeIndex != second.EdgeIndex), 0);
            Publish(tree.RootNode, active, a, b, end, unvisited);
            MCTSNode ab = Child(a, second, 1), ba = Child(b, first, 1);
            Publish(a, active, ab);
            Publish(b, active, ba);
            // The next player's roll belongs to another turn
            Publish(end, Seat(active, 1), Child(end, new RollAction(Seat(active, 1)), 1, group: true));

            TurnTranspositions count = TurnTranspositions.Of(tree);

            Assert.Equal(1, count.Decisions);
            Assert.Equal(4, count.Positions);
            Assert.Equal(3, count.Distinct);
            Assert.Equal(7, count.Visits);
            // One of the two equal positions' single visits could have been shared
            Assert.Equal(1, count.SurplusVisits);
            Assert.Equal(1, count.DecisionsWithRepeats);
        }

        [Fact]
        public void OutcomesArePlayedFromTheirParentsPosition()
        {
            (GameState state, sbyte active, RoadAction road, _) = TwoRoads();
            MCTSTree tree = new(new GameState(state), active, 1.414, model: OpponentModel.MaxN);
            BuyDevelopmentCardAction buy = new(active);
            Action outcome = buy.GetOutcomeVariants(state, active)[0].Action;

            // Road, then a card; and a card, then the road
            MCTSNode roadFirst = Child(tree.RootNode, road, 2), buyFirst = Child(tree.RootNode, buy, 3, group: true);
            Publish(tree.RootNode, active, roadFirst, buyFirst);
            GameState afterRoad = new GameState(state);
            road.Clone().Apply(afterRoad);
            MCTSNode thenBuy = Child(roadFirst, buy, 1, group: true);
            Publish(roadFirst, active, thenBuy);
            MCTSNode cardAfterRoad = Child(thenBuy, buy.GetOutcomeVariants(afterRoad, active)[0].Action, 1);
            thenBuy.PublishChildren([cardAfterRoad], ownerDecides: false, MCTSNode.UnknownPlayer);
            MCTSNode card = Child(buyFirst, outcome, 3);
            buyFirst.PublishChildren([card], ownerDecides: false, MCTSNode.UnknownPlayer);
            MCTSNode thenRoad = Child(card, road, 1);
            Publish(card, active, thenRoad);

            Dictionary<MCTSNode, GameState> positions = TurnTranspositions.PositionsOf(tree).ToDictionary(p => p.node, p => p.state);

            // The groups are no positions of their own: the card is drawn from the position before the purchase
            Assert.Equal([roadFirst, cardAfterRoad, card, thenRoad], positions.Keys.OrderBy(node => node == roadFirst ? 0 : node == cardAfterRoad ? 1 : node == card ? 2 : 3));
            GameState drawn = new GameState(state);
            outcome.Clone().Apply(drawn);
            Assert.Equal(drawn, positions[card]);
            Assert.Equal(afterRoad, positions[roadFirst]);
            Assert.Equal(positions[cardAfterRoad], positions[thenRoad]);

            TurnTranspositions count = TurnTranspositions.Of(tree);
            Assert.Equal((4, 3, 7L, 1L), (count.Positions, count.Distinct, count.Visits, count.SurplusVisits));
        }

        [Fact]
        public void ASearchedTreeIsCountedAndCountsAddUp()
        {
            (GameState state, sbyte active) = MainPhase(seed: 5, freeTrade: false);
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            MCTSAgent agent = new MCTSAgent(active, state, valueNet: net, opponentModel: OpponentModel.MaxN, iterationLimit: 400, leavesPerBatch: 16);
            agent.Act(new GameState(state));

            TurnTranspositions count = agent.CountTurnTranspositions();
            Assert.Equal(1, count.Decisions);
            Assert.True(count.Positions > 0);
            Assert.InRange(count.Distinct, 1, count.Positions);
            Assert.InRange(count.SurplusVisits, 0, count.Visits);
            // Every counted position was visited, and no node of the turn more often than the root
            Assert.InRange(count.Visits, count.Positions, (long)count.Positions * agent.CurrentTree!.RootNode.VisitCount);

            TurnTranspositions twice = count + count;
            Assert.Equal((2, 2 * count.Positions, 2 * count.Distinct, 2 * count.Visits, 2 * count.SurplusVisits, 2 * count.DecisionsWithRepeats),
                (twice.Decisions, twice.Positions, twice.Distinct, twice.Visits, twice.SurplusVisits, twice.DecisionsWithRepeats));
            Assert.StartsWith("2 decisions", twice.ToString());
        }
    }
}
