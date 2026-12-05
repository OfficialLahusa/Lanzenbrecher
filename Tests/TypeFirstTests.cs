using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using static Tests.FreeTradeTests;
using Action = Common.Actions.Action;
using MoveType = Agents.Inference.ActionEncoding.MoveType;

namespace Tests
{
    /// <summary>
    /// Selection by move type first (MCTSTree.TypeFirst): PUCT over the move types with their summed priors and the
    /// visit-weighted means of their moves, then PUCT among the moves of the chosen type
    /// </summary>
    public class TypeFirstTests
    {
        private const double C = 1.414, Reduction = 0.1;

        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        [Fact]
        public void TheTypeOfAMoveIsTheFirstTokenOfItsEncoding()
        {
            Span<short> tokens = stackalloc short[ActionEncoding.MaxTokens];
            Span<float> weights = stackalloc float[ActionEncoding.MaxTokens];
            HashSet<MoveType> seen = [];
            for (int seed = 1; seed <= 20; seed++)
            {
                TestUtil.Seed(seed);
                GameState state = TestUtil.NewGame();
                for (int step = 0; step < 400 && !state.HasEnded; step++)
                {
                    foreach (Action move in MCTSTree.GetValidActions(state))
                    {
                        ActionEncoding.Encode(move, tokens, weights);
                        Assert.Equal((MoveType)tokens[0], ActionEncoding.TypeOf(move));
                        seen.Add(ActionEncoding.TypeOf(move));
                    }
                    TestUtil.PlayRandomGame(state, maxActions: 1);
                }
            }
            // Random games reach most types (bank trades at 2:1 and Road Building cards are rare)
            Assert.True(seen.Count >= 15, $"only {seen.Count} types seen");
        }

        /// <summary>
        /// A node below the root of a fresh tree, decided by seat 0 (MaxN): it was evaluated once with the result 0.5, then
        /// each move got its visits, all with the same result for seat 0 (0.25 for the others)
        /// </summary>
        private static (MCTSTree tree, MCTSNode node, MCTSNode[] children) Node(bool typeFirst, int seed, bool normalize,
            params (Action move, float prior, int visits, double mean)[] moves) => Node(OpponentModel.MaxN, 0, typeFirst, seed, normalize, moves);

        /// <summary>
        /// The same node under an opponent model, decided by a given seat (the tree is seat 0's: under Paranoid another seat
        /// picks the move worst for seat 0)
        /// </summary>
        private static (MCTSTree tree, MCTSNode node, MCTSNode[] children) Node(OpponentModel model, sbyte decider, bool typeFirst, int seed, bool normalize,
            params (Action move, float prior, int visits, double mean)[] moves)
        {
            TestUtil.Seed(seed);
            MCTSTree tree = new(TestUtil.NewGame(), 0, C, normalizeValues: normalize, model: model, random: new Random(seed))
            {
                TypeFirst = typeFirst,
                FirstPlayReduction = Reduction,
            };
            MCTSNode node = new(decider, tree.RootNode);
            MCTSNode[] children = moves.Select(m => new MCTSNode(MCTSNode.UnknownPlayer, node, m.move) { Prior = m.prior }).ToArray();
            node.PublishChildren(children, ownerDecides: decider == 0, decider);
            node.HasPriors = true;
            node.IncrementVisitCount();
            node.AddResults([0.5, 0.25, 0.25, 0.25]);
            for (int i = 0; i < moves.Length; i++)
            {
                for (int visit = 0; visit < moves[i].visits; visit++)
                {
                    double[] results = [moves[i].mean, 0.25, 0.25, 0.25];
                    children[i].IncrementVisitCount();
                    children[i].AddResults(results);
                    node.IncrementVisitCount();
                    node.AddResults(results);
                }
            }
            return (tree, node, children);
        }

        private static (Action move, float prior, int visits, double mean) Move(Action move, float prior, int visits = 0, double mean = 0) => (move, prior, visits, mean);

        private static Action Road(int edge) => new RoadAction(0, edge);

        [Fact]
        public void TheTypeWithTheLargerSummedPriorGoesFirst()
        {
            // Seven roads with 0.1 each against the end of the turn with 0.3, nothing visited yet
            var moves = new[] { Move(new EndTurnAction(0), 0.3f) }.Concat(Enumerable.Range(0, 7).Select(edge => Move(Road(edge), 0.1f))).ToArray();

            (MCTSTree flat, MCTSNode flatNode, MCTSNode[] flatChildren) = Node(false, 1, false, moves);
            Assert.Same(flatChildren[0], flat.SelectChild(flatNode));

            (MCTSTree typed, MCTSNode typedNode, MCTSNode[] typedChildren) = Node(true, 1, false, moves);
            Assert.IsType<RoadAction>(typed.SelectChild(typedNode).LastAction);
        }

        [Fact]
        public void BankTradesAreOneType()
        {
            // 4:1, 3:1 and 2:1 with 0.2 each, together above the end of the turn with 0.4
            var moves = new[]
            {
                Move(new EndTurnAction(0), 0.4f),
                Move(new FourToOneTradeAction(0, ResourceCardType.Lumber, ResourceCardType.Ore), 0.2f),
                Move(new ThreeToOneTradeAction(0, ResourceCardType.Brick, ResourceCardType.Ore), 0.2f),
                Move(new TwoToOneTradeAction(0, ResourceCardType.Wool, ResourceCardType.Ore), 0.2f),
            };
            (MCTSTree tree, MCTSNode node, MCTSNode[] children) = Node(true, 2, false, moves);
            Assert.NotSame(children[0], tree.SelectChild(node));
        }

        [Fact]
        public void ATypeIsRatedByTheVisitWeightedMeanOfItsMoves()
        {
            // The roads' mean over their visits is 0.27 (9 at 0.2, 1 at 0.9), below the end of the turn's 0.4 at the same
            // prior share and visits; the mean of the two roads' means would be 0.55
            var moves = new[]
            {
                Move(new EndTurnAction(0), 0.5f, 10, 0.4),
                Move(Road(1), 0.25f, 9, 0.2),
                Move(Road(2), 0.25f, 1, 0.9),
            };
            (MCTSTree tree, MCTSNode node, MCTSNode[] children) = Node(true, 3, false, moves);
            Assert.Same(children[0], tree.SelectChild(node));

            // Without the type level the single road at 0.9 goes next
            (MCTSTree flat, MCTSNode flatNode, MCTSNode[] flatChildren) = Node(false, 3, false, moves);
            Assert.Same(flatChildren[2], flat.SelectChild(flatNode));
        }

        [Fact]
        public void InsideATypeTheMovesShareItsPriorItsVisitsAndItsMean()
        {
            // The end of the turn holds most of the prior but loses at the type level: the roads go next in each case
            // Priors renormalized to the type (0.5 each): road 1 (one visit at 0.3) before road 2 (three at 0.6); with the raw
            // priors of 0.05 road 2 would go
            (MCTSTree tree, MCTSNode node, MCTSNode[] children) = Node(true, 4, false,
                Move(new EndTurnAction(0), 0.9f, 95, 0.1), Move(Road(1), 0.05f, 1, 0.3), Move(Road(2), 0.05f, 3, 0.6));
            Assert.Same(children[1], tree.SelectChild(node));

            // The type's 4 visits under the square root: road 2 at 0.7 goes; with the node's 100 visits road 1 would
            (tree, node, children) = Node(true, 5, false,
                Move(new EndTurnAction(0), 0.9f, 95, 0.1), Move(Road(1), 0.05f, 1, 0.3), Move(Road(2), 0.05f, 3, 0.7));
            Assert.Same(children[2], tree.SelectChild(node));

            // An unvisited road counts with the roads' mean (0.7) minus the reduction, and goes before the two visited ones;
            // from the node's mean (0.29) it would not
            (tree, node, children) = Node(true, 6, false,
                Move(new EndTurnAction(0), 0.9f, 15, 0.05), Move(Road(1), 0.04f, 4, 0.9), Move(Road(2), 0.04f, 4, 0.5), Move(Road(3), 0.02f));
            Assert.Same(children[3], tree.SelectChild(node));
        }

        [Fact]
        public void ANodeWithMovesOfOneTypeSelectsAsWithoutTheTypeLevel()
        {
            Random random = new Random(7);
            for (int round = 0; round < 200; round++)
            {
                int count = random.Next(2, 10);
                float[] priors = Enumerable.Range(0, count).Select(_ => (float)random.NextDouble()).ToArray();
                var moves = Enumerable.Range(0, count).Select(i => Move(Road(i), priors[i] / priors.Sum(), random.Next(3) == 0 ? 0 : random.Next(1, 8), random.NextDouble())).ToArray();
                bool normalize = round % 2 == 0;
                (MCTSTree typed, MCTSNode typedNode, MCTSNode[] typedChildren) = Node(true, 100 + round, normalize, moves);
                (MCTSTree flat, MCTSNode flatNode, MCTSNode[] flatChildren) = Node(false, 100 + round, normalize, moves);
                // The same tree source, so the tie-break jitter is the same too
                for (int pick = 0; pick < 3; pick++)
                    Assert.Equal(Array.IndexOf(flatChildren, flat.SelectChild(flatNode)), Array.IndexOf(typedChildren, typed.SelectChild(typedNode)));
            }
        }

        /// <summary>
        /// The rule written out on the node's statistics, independently of the tree's code: types by the moves' classes
        /// (bank trades together), all visits resolved. Also returns how far the chosen type and move lead the next best. With
        /// invert the decider wants seat 0's value low (Paranoid): every mean of seat 0 counts turned around, 1 - mean
        /// </summary>
        private static (MCTSNode move, double typeLead, double moveLead) Reference(MCTSTree tree, MCTSNode node, bool invert = false)
        {
            MinMaxStats.Range? range = tree.PlayerBounds?[0].GetRange();
            double Normalize(double value)
            {
                double normalized = range is MinMaxStats.Range r && r.Max > r.Min ? (value - r.Min) / (r.Max - r.Min) : value;
                return invert ? 1 - normalized : normalized;
            }
            string TypeOf(MCTSNode child) => child.LastAction is FourToOneTradeAction or ThreeToOneTradeAction or TwoToOneTradeAction ? "bank" : child.LastAction!.GetType().Name;

            double parentMean = Normalize(node.PlayerScore(0) / node.VisitCount);
            double sqrtNode = Math.Sqrt(node.VisitCount);
            var types = node.Children.GroupBy(TypeOf).Select(group =>
            {
                double prior = group.Sum(child => (double)child.Prior);
                long visits = group.Sum(child => (long)child.VisitCount);
                double score = group.Sum(child => child.PlayerScore(0));
                double mean = visits == 0 ? parentMean : Normalize(score / visits);
                double rating = (visits == 0 ? parentMean - Reduction : mean) + C * prior * sqrtNode / (1 + visits);
                return (moves: group.ToArray(), prior, visits, mean, rating);
            }).OrderByDescending(type => type.rating).ToArray();

            var chosen = types[0];
            double sqrtType = Math.Sqrt(Math.Max(chosen.visits, 1));
            var ratings = chosen.moves.Select(child => (child, rating: (child.VisitCount == 0 ? chosen.mean - Reduction : Normalize(child.PlayerScore(0) / child.VisitCount))
                + C * (child.Prior / chosen.prior) * sqrtType / (1 + child.VisitCount))).OrderByDescending(m => m.rating).ToArray();
            return (ratings[0].child, types.Length > 1 ? types[0].rating - types[1].rating : double.PositiveInfinity,
                ratings.Length > 1 ? ratings[0].rating - ratings[1].rating : double.PositiveInfinity);
        }

        [Fact]
        public void SelectionFollowsTheRuleOnRandomNodes() => SelectionFollowsTheRule(OpponentModel.MaxN, 0, invert: false);

        [Fact]
        public void UnderParanoidAnotherSeatSelectsByTheRuleOnSeat0sValueTurnedAround() =>
            SelectionFollowsTheRule(OpponentModel.Paranoid, 1, invert: true);

        // Under Paranoid a node decided by seat 0 selects as under MaxN
        [Fact]
        public void UnderParanoidSeat0SelectsByTheRuleOnItsOwnValue() => SelectionFollowsTheRule(OpponentModel.Paranoid, 0, invert: false);

        private static void SelectionFollowsTheRule(OpponentModel model, sbyte decider, bool invert)
        {
            Random random = new Random(11);
            Action[] pool =
            [
                new EndTurnAction(0), new BuyDevelopmentCardAction(0), new KnightAction(0),
                .. Enumerable.Range(0, 8).Select(Road), .. Enumerable.Range(0, 3).Select(i => new SettlementAction(0, i)),
                .. Enumerable.Range(10, 3).Select(i => new CityAction(0, i)),
                new FourToOneTradeAction(0, ResourceCardType.Lumber, ResourceCardType.Ore), new FourToOneTradeAction(0, ResourceCardType.Brick, ResourceCardType.Ore),
                new ThreeToOneTradeAction(0, ResourceCardType.Wool, ResourceCardType.Grain), new TwoToOneTradeAction(0, ResourceCardType.Grain, ResourceCardType.Ore),
                new YearOfPlentyAction(0, ResourceCardType.Ore, ResourceCardType.Ore), new YearOfPlentyAction(0, ResourceCardType.Grain, ResourceCardType.Ore),
            ];
            int checkedCases = 0, multiType = 0;
            for (int round = 0; round < 1000; round++)
            {
                Action[] picked = pool.OrderBy(_ => random.Next()).Take(random.Next(2, 14)).ToArray();
                float[] priors = picked.Select(_ => (float)Math.Pow(random.NextDouble(), 2)).ToArray();
                float total = priors.Sum();
                var moves = picked.Select((move, i) => Move(move, priors[i] / total, random.Next(3) == 0 ? 0 : random.Next(1, 12), random.NextDouble())).ToArray();
                bool normalize = round % 2 == 1;
                (MCTSTree tree, MCTSNode node, MCTSNode[] children) = Node(model, decider, true, 2000 + round, normalize, moves);
                // A range narrower than the results, as a tree would have seen while they came in
                if (normalize)
                {
                    tree.PlayerBounds![0].Update(0.1 + 0.2 * random.NextDouble());
                    tree.PlayerBounds![0].Update(0.7 + 0.2 * random.NextDouble());
                }

                (MCTSNode expected, double typeLead, double moveLead) = Reference(tree, node, invert);
                // Near ties are the tie-break jitter's to decide
                if (typeLead < 1e-4 || moveLead < 1e-4) continue;
                checkedCases++;
                if (node.Children.Select(child => child.LastAction!.GetType()).Distinct().Count() > 1) multiType++;
                Assert.Same(expected, tree.SelectChild(node));
            }
            Assert.True(checkedCases > 900, $"only {checkedCases} cases without a near tie");
            Assert.True(multiType > 800, $"only {multiType} cases with several types");
        }

        [Fact]
        public void VisitsInFlightLowerATypesMeanAsTheyLowerAMoves()
        {
            // Without results yet, a visit in flight counts as a result of 0 in the type's mean (virtual loss) as for a single
            // move: roads at 0.6 over 4 visits fall to 0.4 with 2 more in flight, below the end of the turn at 0.5
            (MCTSTree tree, MCTSNode node, MCTSNode[] children) = Node(true, 8, false,
                Move(new EndTurnAction(0), 0.5f, 6, 0.5), Move(Road(1), 0.25f, 2, 0.6), Move(Road(2), 0.25f, 2, 0.6));
            Assert.IsType<RoadAction>(tree.SelectChild(node).LastAction);
            children[1].MarkPendingVisit();
            children[2].MarkPendingVisit();
            Assert.Same(children[0], tree.SelectChild(node));
        }

        [Fact]
        public void TheMovePlayedIsTheMostVisitedOfTheMostVisitedType()
        {
            // The roads hold 12 visits between them, the end of the turn 8: the most visited road (5) is played, not the end
            // of the turn, the most visited single move; without the type level the end of the turn
            var moves = new[]
            {
                Move(new EndTurnAction(0), 0.4f, 8, 0.5), Move(Road(1), 0.2f, 4, 0.5), Move(Road(2), 0.2f, 5, 0.5), Move(Road(3), 0.2f, 3, 0.5),
                Move(new BuyDevelopmentCardAction(0), 0.0f, 0, 0),
            };
            // The moves below the root of a tree, with priors
            TestUtil.Seed(9);
            MCTSTree rooted = new(TestUtil.NewGame(), 0, C, normalizeValues: false, model: OpponentModel.MaxN) { TypeFirst = true };
            MCTSNode[] rootChildren = moves.Select((m, i) => new MCTSNode(MCTSNode.UnknownPlayer, rooted.RootNode, m.move) { Prior = m.prior }).ToArray();
            for (int i = 0; i < moves.Length; i++)
                for (int visit = 0; visit < moves[i].visits; visit++) rootChildren[i].IncrementVisitCount();
            rooted.RootNode.PublishChildren(rootChildren, ownerDecides: true, 0);
            rooted.RootNode.HasPriors = true;
            Assert.Equal(new RoadAction(0, 2).ToString(), rooted.GetMostPromisingMove().ToString());
            rooted.TypeFirst = false;
            Assert.IsType<EndTurnAction>(rooted.GetMostPromisingMove());
        }

        [Fact]
        public void ASearchWithTypeFirstPlaysALegalMoveAfterItsBudget()
        {
            // Without free trade, so the agent searches instead of offering
            (GameState state, sbyte active) = MainPhase(seed: 3, freeTrade: false);
            StateValueNet net = new(PolicyModelPath, provider: InferenceProvider.CPU);
            MCTSAgent agent = new MCTSAgent(active, state, valueNet: net, opponentModel: OpponentModel.MaxN, iterationLimit: 300, leavesPerBatch: 16)
            {
                TypeFirst = true,
            };
            Action move = agent.Act(new GameState(state));
            Assert.True(move.IsValidFor(state), $"{move} is not legal");
            Assert.True(agent.CurrentTree!.RootNode.VisitCount >= 300);
            Assert.True(agent.CurrentTree.TypeFirst);
        }
    }
}
