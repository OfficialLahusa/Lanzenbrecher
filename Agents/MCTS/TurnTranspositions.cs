using Common;
using System.Globalization;

namespace Agents.MCTS
{
    /// <summary>
    /// How often positions repeat within the turn being decided in an open-hand tree: the visited nodes below the root whose
    /// position still has the root's player on turn in the root's round, grouped by equal positions (GameState.Equals, which
    /// leaves out the history), e.g. two roads built in either order. Measures what sharing statistics between transpositions
    /// (Dobre 2019) could save before building it. Positions counts those nodes, Distinct the different positions among
    /// them, Visits their visits, SurplusVisits the visits outside the most visited node of each position (what sharing would
    /// have pooled), DecisionsWithRepeats the decisions with at least one repeated position. Counts of several decisions add up.
    /// </summary>
    public readonly record struct TurnTranspositions(int Decisions, int Positions, int Distinct, long Visits, long SurplusVisits, int DecisionsWithRepeats)
    {
        public static TurnTranspositions operator +(TurnTranspositions a, TurnTranspositions b) => new(a.Decisions + b.Decisions, a.Positions + b.Positions,
            a.Distinct + b.Distinct, a.Visits + b.Visits, a.SurplusVisits + b.SurplusVisits, a.DecisionsWithRepeats + b.DecisionsWithRepeats);

        /// <summary>
        /// The count of one tree, as one decision
        /// </summary>
        public static TurnTranspositions Of(MCTSTree tree)
        {
            // Per position: its nodes, their visits and the visits of the most visited one
            Dictionary<GameState, (int nodes, long visits, uint most)> positions = [];
            foreach ((MCTSNode node, GameState state) in PositionsOf(tree))
            {
                uint visits = node.VisitCount;
                (int nodes, long total, uint most) = positions.GetValueOrDefault(state);
                positions[state] = (nodes + 1, total + visits, Math.Max(most, visits));
            }
            int counted = positions.Values.Sum(p => p.nodes);
            return new TurnTranspositions(1, counted, positions.Count, positions.Values.Sum(p => p.visits), positions.Values.Sum(p => p.visits - p.most),
                counted > positions.Count ? 1 : 0);
        }

        /// <summary>
        /// The visited nodes of the root's turn below the root, each with its position: played from the root's position along
        /// the moves of the path; a group of random outcomes is no position of its own, its outcomes are played from its
        /// parent's position (as selection does)
        /// </summary>
        internal static List<(MCTSNode node, GameState state)> PositionsOf(MCTSTree tree)
        {
            GameState root = tree.RootState;
            int player = root.Turn.PlayerIndex;
            int round = root.Turn.RoundCounter;
            List<(MCTSNode node, GameState state)> found = [];
            Stack<(MCTSNode node, GameState state)> open = new();
            open.Push((tree.RootNode, root));
            while (open.TryPop(out var current))
            {
                foreach (MCTSNode child in current.node.Children)
                {
                    if (child.VisitCount == 0) continue;
                    if (child.IsOutputRandomnessGroup)
                    {
                        open.Push((child, current.state));
                        continue;
                    }
                    // A copy of the move: applying rewrites its history, and the tree's instance is shared
                    GameState next = new GameState(current.state);
                    child.LastAction!.Clone().Apply(next);
                    if (next.HasEnded || next.Turn.PlayerIndex != player || next.Turn.RoundCounter != round) continue;
                    found.Add((child, next));
                    open.Push((child, next));
                }
            }
            return found;
        }

        /// <summary>
        /// The counts with their shares: per decision, of the positions and of their visits
        /// </summary>
        public override string ToString()
        {
            static string Share(double part, double whole) => whole > 0 ? string.Create(CultureInfo.InvariantCulture, $"{100 * part / whole:F1} %") : "n/a";
            return string.Create(CultureInfo.InvariantCulture, $"{Decisions} decisions, {Positions} positions of the turn ")
                + string.Create(CultureInfo.InvariantCulture, $"({(Decisions > 0 ? Positions / (double)Decisions : 0):F1} per decision), ")
                + $"{Positions - Distinct} repeat another ({Share(Positions - Distinct, Positions)}), surplus visits {Share(SurplusVisits, Visits)} of {Visits}, "
                + $"decisions with a repeat {Share(DecisionsWithRepeats, Decisions)}";
        }
    }
}
