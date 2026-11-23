using Agents.Inference;
using Common;
using Common.Actions;
using Common.Serialization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Action = Common.Actions.Action;

namespace Agents.MCTS
{
    /// <summary>
    /// How the search picks the moves of the other players:
    /// Random samples them uniformly (the owner's moves by UCT on its own value);
    /// MaxN picks every player's moves by UCT on that player's own value, from the value net's estimates for all players;
    /// Paranoid has the others pick the moves that are worst for the owner.
    /// MaxN is the agent default: 8:4 against Random in a duel with the same net (0.25 s per decision), at the same search speed.
    /// </summary>
    public enum OpponentModel { Random, MaxN, Paranoid }

    /// <summary>
    /// The search tree of the open-hand MCTS: its nodes are positions, its edges the legal moves of GetValidActions.
    /// Trades between players are not part of the search tree (here or in ISMCTSTree): agents decide every answer, partner
    /// pick, counteroffer and offer before and outside the search, by the value net alone (TradeDecisions, TradeOffers). A
    /// tree refuses to start while an offer is open (RefuseOpenTrade), and offers and counteroffers are no legal moves, so no
    /// offer can open inside it either: the search looks ahead as if nobody traded with another player (trades with the
    /// bank and ports are ordinary moves of the tree).
    /// </summary>
    public class MCTSTree : ISearchTree
    {
        public GameState RootState;
        public MCTSNode RootNode;
        protected sbyte _ownerIdx;
        protected double _explorationParameter;
        // Tie breaks, the opponents' moves under the Random model and the outcomes of random moves (dice, steals, cards).
        // Random.Shared (thread-safe, unseeded) unless the tree was given a source of its own: then a seeded search repeats
        // exactly, but only one thread may select at a time (see the constructor)
        protected Random _random;

        /// <summary>
        /// The tree's random source (for tests)
        /// </summary>
        internal Random Random => _random;

        // Running value range of the tree, used to normalize Q values during selection (null disables normalization)
        public MinMaxStats? ValueBounds { get; private set; }

        // One value range per player for the opponent models that use every player's values (null without normalization)
        public MinMaxStats[]? PlayerBounds { get; private set; }

        public OpponentModel Model { get; }

        /// <summary>
        /// Whether the search provides policy priors (set by MCTSSearch from its value net): nodes expanded before their
        /// priors arrive get uniform ones until then, and the opponent models that use every player's values select by PUCT
        /// </summary>
        public bool UsesPolicy { get; set; }

        /// <summary>
        /// How much lower than its parent's mean (normalized) an unvisited child counts in PUCT (first play urgency)
        /// </summary>
        public double FirstPlayReduction { get; set; } = 0.1;

        /// <summary>
        /// A leaf the search reaches for the first time is evaluated itself, and expanded only when it is reached again (with
        /// the priors of its evaluation). Otherwise every leaf is expanded at once and one of its moves is evaluated instead,
        /// picked with uniform priors, so a move that wasn't the first one tried under its parent is valued by a random reply
        /// (the old search: about 90 Elo weaker at 5000 iterations, 35 at 0.1 s per decision).
        /// </summary>
        public bool EvaluateNewLeaves { get; set; } = true;

        /// <summary>
        /// A tree on the state for its owner. random is the tree's own random source, for a search that repeats exactly from
        /// a seed: it isn't locked, so only one thread may select at a time; without one the tree draws from the shared,
        /// thread-safe source.
        /// </summary>
        public MCTSTree(GameState rootState, sbyte ownerIdx, double explorationParameter, bool normalizeValues = true, OpponentModel model = OpponentModel.Random,
            Random? random = null)
        {
            // A source of its own only for a tree selected on one thread: System.Random isn't thread-safe, and under draws
            // from several threads its state can break so that it returns 0 from then on, which biases the search without
            // any error (MCTSAgent passes one only with selection on one thread)
            _random = random ?? Random.Shared;
            RefuseOpenTrade(rootState);
            RootState = rootState;
            RootNode = new MCTSNode((sbyte)rootState.Turn.PlayerIndex, null, null, false);
            _ownerIdx = ownerIdx;
            _explorationParameter = explorationParameter;
            Model = model;
            ValueBounds = normalizeValues ? new MinMaxStats() : null;
            PlayerBounds = normalizeValues && model != OpponentModel.Random ? NewPlayerBounds() : null;
        }

        private static MinMaxStats[] NewPlayerBounds()
        {
            return Enumerable.Range(0, MCTSNode.PlayerCount).Select(_ => new MinMaxStats()).ToArray();
        }

        /// <summary>
        /// Player the tree searches for (whose result is TotalScore)
        /// </summary>
        public sbyte OwnerIndex => _ownerIdx;

        #region ISearchTree
        GameState ISearchTree.RootState => RootState;

        bool ISearchTree.RootHasPolicyPriors => RootNode.HasPolicyPriors;

        bool ISearchTree.RootExpanded => RootNode.Children.Count > 0 || RootState.HasEnded;

        void ISearchTree.SetRootPriors(float[] priors) => ApplyPriors(RootNode, priors);

        SearchLeaf ISearchTree.SelectLeaf()
        {
            // Selection: a leaf down the tree by UCT or PUCT
            (MCTSNode leafNode, GameState stateAtLeaf) = SelectLeafNode();

            // Expansion: a leaf that isn't terminal gets its children, and selection goes one step further among them (with
            // EvaluateNewLeaves only a leaf that was visited before; a new one is evaluated itself)
            if (!leafNode.IsTerminal && (!EvaluateNewLeaves || leafNode.VisitCount > 0))
            {
                ExpandNode(leafNode, stateAtLeaf);
                (leafNode, stateAtLeaf) = SelectLeafNode(leafNode, stateAtLeaf, suppressStateCopy: true);
            }

            MarkPendingPath(leafNode);
            return new SearchLeaf(leafNode, stateAtLeaf);
        }

        // Priors waiting for the node's expansion count too: a new root holds its noised priors there, which its own
        // evaluation as the first leaf would otherwise replace with the clean ones
        bool ISearchTree.HasPolicyPriors(SearchLeaf leaf) => (MCTSNode)leaf.Node is var node && (node.HasPolicyPriors || node.PendingPriors != null);

        void ISearchTree.ApplyPriors(SearchLeaf leaf, float[] priors, List<Action> moves) => ApplyPriors((MCTSNode)leaf.Node, priors);

        void ISearchTree.Backpropagate(SearchLeaf leaf, ReadOnlySpan<double> utilities)
        {
            // The opponent models that use every player's values get all four utilities, Random only the owner's
            MCTSNode node = (MCTSNode)leaf.Node;
            if (Model == OpponentModel.Random) Backpropagate(node, utilities[_ownerIdx], pathAlreadyMarked: true);
            else Backpropagate(node, utilities, pathAlreadyMarked: true);
        }
        #endregion

        public Action GetMostPromisingMove()
        {
            // Without moves (a search cancelled before the root was expanded) the first legal move
            if (RootNode.Children.Count == 0) return HandOut(GetValidActions(RootState)[0]);

            // After a search with the Gumbel root the best scored of its most visited moves (noise included if the settings say)
            MCTSNode[] children = RootNode.ChildArray;
            lock (_gumbelLock)
            {
                if (_gumbel != null && children.Length > 1)
                    return HandOut(children[GumbelRoot.Final(_gumbel.Selected, GumbelScores(children, _gumbel, _gumbelSettings!.FinalWithNoise))].LastAction!);
            }

            // With a final move scale the top of the improved policy, where the root has priors and every player's values
            if (FinalMoveScale > 0 && children.Length > 1 && RootNode.HasPriors && Model != OpponentModel.Random && RootNode.ResolvedVisitCount > 0
                && RootNode.DeciderIndex >= 0)
                return HandOut(children[ImprovedPolicyMove(children)].LastAction!);

            // Return the child with the highest visit count
            MCTSNode bestChild = RootNode.Children.OrderByDescending(c => c.VisitCount).First();
            return HandOut(bestChild.LastAction!);
        }

        /// <summary>
        /// Above 0, GetMostPromisingMove plays the top of the improved policy of Gumbel MuZero instead of the most visited
        /// move: the argmax of log prior + (50 + most visits) * this * completed Q, the decider's values normalized to the
        /// tree's range (see ImprovedPolicyChoice; the policy targets' gumbel_targets with c_scale this). 0, the default,
        /// plays the most visited move.
        /// </summary>
        /// <summary>
        /// Under PUCT, whether a move's mean takes its resolved visits only (see MCTSNode.GetPUCT): the leaves of a batch in
        /// flight then count in the exploration term only, not as results of 0, which the normalization to the tree's value
        /// range turns into a large penalty where the values sit in a narrow band. Off by default.
        /// </summary>
        public bool ResolvedMean { get; set; }

        public double FinalMoveScale
        {
            get => _finalMoveScale;
            set => _finalMoveScale = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The final move scale must not be negative.");
        }
        private double _finalMoveScale;

        /// <summary>
        /// The root child ImprovedPolicyChoice ranks first, from the root decider's values (MaxN and Paranoid record every
        /// player's; the agent's decisions are its own, so at the root the decider is the owner under either model). Visits
        /// count with their results only (all of them after a finished search), so no visited move lacks a value.
        /// </summary>
        private int ImprovedPolicyMove(MCTSNode[] children)
        {
            int decider = RootNode.DeciderIndex;
            MinMaxStats.Range? range = PlayerBounds?[decider].GetRange();
            double Value(MCTSNode node)
            {
                // Resolved visits only, like LegalMoveValues; NaN without a result
                uint resolved = node.ResolvedVisitCount;
                return resolved == 0 ? double.NaN : node.PlayerScore(decider) / resolved;
            }

            float[] priors = new float[children.Length];
            uint[] visits = new uint[children.Length];
            double[] values = new double[children.Length];
            for (int c = 0; c < children.Length; c++)
            {
                priors[c] = children[c].Prior;
                visits[c] = children[c].ResolvedVisitCount;
                values[c] = Value(children[c]);
            }
            return ImprovedPolicyChoice(priors, visits, values, Value(RootNode), FinalMoveScale, range);
        }

        /// <summary>
        /// The index of the move the improved policy of Gumbel MuZero (Danihelka et al., 2022) ranks first, the argmax of
        /// DatasetProcessing/policy_targets.py's gumbel_targets: log max(prior, 1e-30) + (visitOffset + most visits) * scale *
        /// completed Q. Completed Q is a visited move's value, and for an unvisited one v_mix = (root value + N * the
        /// prior-weighted mean of the visited values) / (1 + N), N the total visits; with a range each is then normalized to
        /// it and clipped to [0, 1]. A single visited move (the search's shortcut for a winning move) is chosen at once.
        /// values are per move, ignored for unvisited ones.
        /// </summary>
        public static int ImprovedPolicyChoice(ReadOnlySpan<float> priors, ReadOnlySpan<uint> visits, ReadOnlySpan<double> values, double rootValue,
            double scale, MinMaxStats.Range? range = null, double visitOffset = 50)
        {
            double[] logits = ImprovedPolicyLogits(priors, visits, values, rootValue, scale, range, visitOffset);

            // A single visited move is chosen at once, where the prior alone would teach nothing
            int visited = 0, single = -1;
            for (int i = 0; i < priors.Length; i++)
            {
                if (visits[i] == 0 || double.IsNaN(values[i])) continue;
                visited++;
                single = i;
            }
            if (visited == 0) throw new ArgumentException("The improved policy needs a visited move.", nameof(visits));
            if (visited == 1) return single;

            int best = 0;
            for (int i = 1; i < logits.Length; i++)
                if (logits[i] > logits[best]) best = i;
            return best;
        }

        /// <summary>
        /// Per move the logit of the improved policy of Gumbel MuZero: log max(prior, 1e-30) + (visitOffset + most visits) *
        /// scale * completed Q, the moves' values normalized to the range if one is given (clipped to [0, 1]). A move counts
        /// as visited with visits and a value (one whose visits are all in flight has NaN); completed Q is a visited move's
        /// value and for the others v_mix = (root value + N * the prior-weighted mean of the visited values) / (1 + N), N the
        /// visited moves' visits (the root value alone without any). With rescaleToMoves the completed values are instead
        /// mapped to their own min and max over the moves (mctx's rescale_values: the best 1, the worst 0, all 0 where they
        /// are equal), and the range is not used. Shared by the final move by the improved policy (ImprovedPolicyChoice) and
        /// the Gumbel root's scores (GumbelRoot.Scores).
        /// </summary>
        public static double[] ImprovedPolicyLogits(ReadOnlySpan<float> priors, ReadOnlySpan<uint> visits, ReadOnlySpan<double> values, double rootValue,
            double scale, MinMaxStats.Range? range = null, double visitOffset = 50, bool rescaleToMoves = false)
        {
            double[] logits = new double[priors.Length];
            ImprovedPolicyLogits(priors, visits, values, rootValue, scale, range, visitOffset, logits, rescaleToMoves);
            return logits;
        }

        /// <summary>
        /// ImprovedPolicyLogits into a buffer of the moves' length, for the Gumbel root's every choice
        /// </summary>
        public static void ImprovedPolicyLogits(ReadOnlySpan<float> priors, ReadOnlySpan<uint> visits, ReadOnlySpan<double> values, double rootValue,
            double scale, MinMaxStats.Range? range, double visitOffset, Span<double> logits, bool rescaleToMoves = false)
        {
            if (scale < 0) throw new ArgumentOutOfRangeException(nameof(scale), "The scale must not be negative.");
            if (visits.Length != priors.Length || values.Length != priors.Length || logits.Length != priors.Length)
                throw new ArgumentException($"{priors.Length} priors, {visits.Length} visit counts, {values.Length} values and {logits.Length} logits.", nameof(values));

            // The visited moves: how many, the most and total visits, and their prior-weighted and plain mean value
            int visited = 0;
            uint most = 0;
            double total = 0, weight = 0, weighted = 0, plain = 0;
            for (int i = 0; i < priors.Length; i++)
            {
                if (visits[i] == 0 || double.IsNaN(values[i])) continue;
                visited++;
                most = Math.Max(most, visits[i]);
                total += visits[i];
                weight += priors[i];
                weighted += priors[i] * values[i];
                plain += values[i];
            }

            // Priors of the visited moves can all be 0 (moves the net rules out, searched anyway): then weigh them equally
            double mean = weight > 0 ? weighted / weight : visited > 0 ? plain / visited : rootValue;
            double mixed = (rootValue + total * mean) / (1 + total);
            double factor = (visitOffset + most) * scale;
            // The completed values first, in the buffer, so they can be rescaled to their own band
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            for (int i = 0; i < priors.Length; i++)
            {
                double q = visits[i] > 0 && !double.IsNaN(values[i]) ? values[i] : mixed;
                logits[i] = q;
                low = Math.Min(low, q);
                high = Math.Max(high, q);
            }
            for (int i = 0; i < priors.Length; i++)
            {
                double q = logits[i];
                // mctx's _rescale_qvalues: (q - min) / max(max - min, 1e-8)
                if (rescaleToMoves) q = (q - low) / Math.Max(high - low, 1e-8);
                else if (range is MinMaxStats.Range bounds) q = Math.Clamp(bounds.Normalize(q), 0, 1);
                logits[i] = Math.Log(Math.Max(priors[i], 1e-30)) + factor * q;
            }
        }

        // The Gumbel root of the current search (see GumbelRoot, MCTSSearch.GumbelConsidered), null for PUCT at the root;
        // its state is made when the root first chooses a move (once it has its children): the priors, the noise per child,
        // the table and the search's own selections per child. Root choices take the lock one at a time, so the selections
        // stay exact with selection on all cores.
        private GumbelRootSettings? _gumbelSettings;
        private GumbelState? _gumbel;
        private readonly object _gumbelLock = new();

        // Values and Scores are buffers each choice fills anew (under the lock), Zeros the noise of a final move without it
        private sealed record GumbelState(float[] Priors, double[] Noise, int[] Table, uint[] Selected, double[] Values, double[] Scores, double[] Zeros);

        /// <summary>
        /// The Gumbel root's settings of the current search, null for PUCT at the root
        /// </summary>
        public GumbelRootSettings? GumbelSettings
        {
            get { lock (_gumbelLock) return _gumbelSettings; }
        }

        /// <summary>
        /// The root moves' visits of this search with the Gumbel root, per child: the root's own choices, without the visits a
        /// reused subtree brought (the table and the scale count these, and so do the policy targets). Null for PUCT at the
        /// root, or before the root chose a move.
        /// </summary>
        public uint[]? GumbelVisits
        {
            get { lock (_gumbelLock) return _gumbel == null ? null : (uint[])_gumbel.Selected.Clone(); }
        }

        /// <summary>
        /// Starts a search with the Gumbel root (settings) or with PUCT at the root (null), dropping the last search's state.
        /// The Gumbel root ranks the moves by the root decider's own values, which only MaxN keeps for every player.
        /// </summary>
        public void BeginGumbelRoot(GumbelRootSettings? settings)
        {
            if (settings != null && Model != OpponentModel.MaxN)
                throw new InvalidOperationException($"The Gumbel root ranks the moves by the decider's own values, which needs the MaxN opponent model, not {Model}.");
            lock (_gumbelLock)
            {
                _gumbelSettings = settings;
                _gumbel = null;
            }
        }

        /// <summary>
        /// The root move of the next iteration under the Gumbel root: the best scored among the moves at the table's visit count
        /// for this iteration (the sum of the search's selections so far)
        /// </summary>
        private MCTSNode SelectGumbelRootChild(MCTSNode[] children)
        {
            lock (_gumbelLock)
            {
                GumbelRootSettings settings = _gumbelSettings!;
                GumbelState state = _gumbel ??= NewGumbelState(settings, children);
                if (children.Length == 1)
                {
                    state.Selected[0]++;
                    return children[0];
                }

                long index = 0;
                foreach (uint selected in state.Selected) index += selected;
                ReadOnlySpan<double> scores = GumbelScores(children, state, withNoise: true);
                int chosen = index < state.Table.Length ? GumbelRoot.Choose(state.Selected, (uint)state.Table[index], scores) : -1;
                // Past the table (a search beyond its length), or no move at the count (the table rules that out): the best
                // scored of the most visited goes on
                if (chosen < 0) chosen = GumbelRoot.Final(state.Selected, scores);
                state.Selected[chosen]++;
                return children[chosen];
            }
        }

        /// <summary>
        /// The Gumbel root's current scores per root child, with or without its noise, as its next choice would rank them
        /// (for tests); null for PUCT at the root, or before the root chose a move
        /// </summary>
        internal double[]? CurrentGumbelScores(bool withNoise)
        {
            lock (_gumbelLock)
                return _gumbel == null ? null : GumbelScores(RootNode.ChildArray, _gumbel, withNoise).ToArray();
        }

        private static GumbelState NewGumbelState(GumbelRootSettings settings, MCTSNode[] children)
        {
            // The noise is per legal move: the children are those in order, but for a winning move alone, which needs none
            double[] noise = settings.Noise.Length == children.Length ? (double[])settings.Noise.Clone() : new double[children.Length];
            int[] table = GumbelRoot.ConsideredVisits(Math.Min(settings.Considered, children.Length), settings.Budget, settings.Length);
            int n = children.Length;
            return new GumbelState(children.Select(child => child.Prior).ToArray(), noise, table, new uint[n], new double[n], new double[n], new double[n]);
        }

        /// <summary>
        /// The root moves' scores (GumbelRoot.Scores) on the root decider's values over all their resolved visits and the
        /// search's own visits, rescaled to the moves' own band or normalized to the decider's range in the tree (as the
        /// settings say), in the state's buffer; called under the lock
        /// </summary>
        private ReadOnlySpan<double> GumbelScores(MCTSNode[] children, GumbelState state, bool withNoise)
        {
            int decider = RootNode.DeciderIndex;
            double[] values = state.Values;
            for (int c = 0; c < children.Length; c++)
            {
                uint resolved = children[c].ResolvedVisitCount;
                values[c] = resolved == 0 ? double.NaN : children[c].PlayerScore(decider) / resolved;
            }
            // Before the root's own first result is in, an even share of the win
            uint rootResolved = RootNode.ResolvedVisitCount;
            double rootValue = rootResolved == 0 ? 1.0 / MCTSNode.PlayerCount : RootNode.PlayerScore(decider) / rootResolved;
            // mctx's scaling (the root moves' own band) or the decider's range in the tree, as the settings say
            GumbelRootSettings settings = _gumbelSettings!;
            GumbelRoot.Scores(state.Priors, state.Selected, values, rootValue, settings.ValueScale, settings.Rescale ? null : PlayerBounds?[decider].GetRange(),
                withNoise ? state.Noise : state.Zeros, state.Scores, settings.Rescale);
            return state.Scores;
        }

        /// <summary>
        /// Samples a root move with probability proportional to visits^(1/temperature); temperature 0 is the most visited move
        /// </summary>
        public Action SampleMove(double temperature, Random random)
        {
            if (temperature <= 0) return GetMostPromisingMove();

            MCTSNode[] children = RootNode.ChildArray;
            uint maxVisits = children.Max(child => child.VisitCount);
            if (maxVisits == 0) return GetMostPromisingMove();

            // Relative to the most visited move, so the powers stay in range for low temperatures
            double[] weights = children.Select(child => Math.Pow((double)child.VisitCount / maxVisits, 1 / temperature)).ToArray();
            double remaining = random.NextDouble() * weights.Sum();
            for (int i = 0; i < children.Length; i++)
            {
                remaining -= weights[i];
                if (remaining < 0) return HandOut(children[i].LastAction!);
            }
            return HandOut(children.Where(child => child.VisitCount > 0).Last().LastAction!);
        }

        /// <summary>
        /// The root moves with their visit counts (copies without history, like GetMostPromisingMove)
        /// </summary>
        public IReadOnlyList<(Action move, uint visits)> RootVisits()
        {
            return RootNode.ChildArray.Select(child => (HandOut(child.LastAction!), child.VisitCount)).ToArray();
        }

        /// <summary>
        /// The root's visits over all legal moves of the root state (in GetValidActions order), for policy targets: the
        /// root's children are those moves in that order, except where a move wins at once, which ExpandNode keeps as the
        /// only child; its visits then go to that move and the other legal moves get 0, so the target still teaches picking
        /// it among them. childVisits are per child (e.g. PrunedRootVisits), null takes the children's visit counts.
        /// </summary>
        public (Action[] moves, uint[] visits) LegalMoveVisits(uint[]? childVisits = null)
        {
            MCTSNode[] children = RootNode.ChildArray;
            childVisits ??= children.Select(child => child.VisitCount).ToArray();
            if (childVisits.Length != children.Length)
                throw new ArgumentException($"{childVisits.Length} visit counts for {children.Length} children.", nameof(childVisits));

            (Action[] legal, int[] slots) = LegalMoveSlots(children);
            uint[] visits = new uint[legal.Length];
            for (int c = 0; c < children.Length; c++)
                visits[slots[c]] = childVisits[c];
            return (legal, visits);
        }

        /// <summary>
        /// A player's mean result over each root move's resolved visits, over all legal moves of the root state (in
        /// GetValidActions order, like LegalMoveVisits): the search's value of every move, for policy targets from values
        /// (completed Q). NaN for a move without results, unvisited or not searched at all beside a winning move.
        /// </summary>
        public (Action[] moves, double[] values) LegalMoveValues(int player)
        {
            MCTSNode[] children = RootNode.ChildArray;
            (Action[] legal, int[] slots) = LegalMoveSlots(children);
            double[] values = new double[legal.Length];
            Array.Fill(values, double.NaN);
            for (int c = 0; c < children.Length; c++)
            {
                // Resolved visits only, like RootValues: a pending visit has no result in the score yet
                uint resolved = children[c].ResolvedVisitCount;
                if (resolved > 0) values[slots[c]] = children[c].PlayerScore(player) / resolved;
            }
            return (legal, values);
        }

        /// <summary>
        /// The root state's legal moves and the index among them of every root child
        /// </summary>
        private (Action[] legal, int[] slots) LegalMoveSlots(MCTSNode[] children)
        {
            Action[] legal = [.. GetValidActions(RootState)];
            int[] slots = new int[children.Length];
            // Checked rather than assumed: children in another order would give every target to the wrong move
            if (children.Length == legal.Length && children.Select((child, c) => child.LastAction!.IsSameDecision(legal[c])).All(same => same))
            {
                for (int c = 0; c < slots.Length; c++) slots[c] = c;
                return (legal, slots);
            }
            bool[] matched = new bool[legal.Length];
            for (int c = 0; c < children.Length; c++)
            {
                int m = Array.FindIndex(legal, move => move.IsSameDecision(children[c].LastAction!));
                if (m < 0) throw new InvalidOperationException($"The root move {children[c].LastAction} is not among the root state's legal moves.");
                if (matched[m]) throw new InvalidOperationException($"Two root moves are the legal move {legal[m]}.");
                matched[m] = true;
                slots[c] = m;
            }
            return (legal, slots);
        }

        /// <summary>
        /// The root's visits without those that only exploration under noise gave a move (policy target pruning as in
        /// KataGo): every move but the most visited keeps the visits PUCT with the clean priors (in the order of the root's
        /// children) would have given it before its value fell below the most visited move's PUCT; moves left with at most
        /// one visit are dropped. Only for PUCT searches with every player's values (MaxN, Paranoid); otherwise the visits as
        /// they are.
        /// </summary>
        public uint[] PrunedRootVisits(ReadOnlySpan<float> cleanPriors)
        {
            MCTSNode[] children = RootNode.ChildArray;
            uint[] visits = children.Select(child => child.VisitCount).ToArray();
            if (!RootNode.HasPriors || PlayerBounds == null || cleanPriors.Length != children.Length || children.Length < 2)
                return visits;

            int decider = RootNode.DeciderIndex;
            bool invert = Model == OpponentModel.Paranoid && decider != _ownerIdx;
            int valuePlayer = Model == OpponentModel.MaxN ? decider : _ownerIdx;
            MinMaxStats.Range? range = PlayerBounds[valuePlayer].GetRange();
            double Mean(MCTSNode child)
            {
                double mean = child.PlayerScore(valuePlayer) / child.VisitCount;
                if (range != null) mean = range.Value.Normalize(mean);
                return invert ? 1 - mean : mean;
            }

            int best = Array.IndexOf(visits, visits.Max());
            double sqrtVisits = Math.Sqrt(Math.Max(RootNode.VisitCount, 1));
            double bestPUCT = Mean(children[best]) + _explorationParameter * cleanPriors[best] * sqrtVisits / (1 + visits[best]);
            for (int i = 0; i < children.Length; i++)
            {
                if (i == best || visits[i] == 0) continue;
                double gap = bestPUCT - Mean(children[i]);
                if (gap <= 0) continue;
                // PUCT keeps choosing the move while c * P * sqrt(N) / (1 + n) >= gap, i.e. for n up to this bound
                double bound = _explorationParameter * cleanPriors[i] * sqrtVisits / gap - 1;
                uint allowed = bound < 0 ? 0 : (uint)Math.Min(visits[i], Math.Floor(bound) + 1);
                visits[i] = allowed <= 1 ? 0 : allowed;
            }
            return visits;
        }

        /// <summary>
        /// Every player's mean result over the root's visits whose results are in, the search's value of the root state.
        /// Only the opponent models that use every player's values (MaxN, Paranoid) record them; 0 for an unvisited root.
        /// </summary>
        public double[] RootValues()
        {
            uint visits = RootNode.ResolvedVisitCount;
            return Enumerable.Range(0, MCTSNode.PlayerCount).Select(player => visits == 0 ? 0 : RootNode.PlayerScore(player) / visits).ToArray();
        }

        /// <summary>
        /// A copy of a tree action without history: the caller applies it to the real game (resolving output randomness anew),
        /// while the tree's own instance stays untouched
        /// </summary>
        private static Action HandOut(Action action)
        {
            Action move = action.Clone();
            if (move is IReplayAction replayMove)
                replayMove.ClearHistory();

            return move;
        }

        /// <summary>
        /// Finds the node the tree arrives at when the given, already applied action is played at the root:
        /// the matching decision child, or for output randomness actions the outcome child with an equivalent outcome.
        /// Returns null if the root was never expanded or no child matches.
        /// </summary>
        public MCTSNode? FindChildForAction(Action action)
        {
            foreach (MCTSNode child in RootNode.Children)
            {
                if (child.LastAction == null || !child.LastAction.IsSameDecision(action)) continue;

                if (!child.IsOutputRandomnessGroup) return child;

                // Outcomes are matched by equivalence, e.g. a roll of (6, 1) arrives at the outcome represented by (1, 6)
                return child.Children.FirstOrDefault(outcome => outcome.LastAction is IOutputRandomnessAction randomOutcome && randomOutcome.HasSameOutcome(action));
            }

            return null;
        }

        /// <summary>
        /// Makes a node below the root the new root, keeping the statistics of its subtree and discarding everything else.
        /// The new root state is the real game state after the move. It may differ from the state the subtree was explored
        /// with in details that do not affect the game (e.g. the dice pair behind a roll total).
        /// </summary>
        public void ReRoot(MCTSNode newRoot, GameState newRootState)
        {
            newRoot.DetachFromParent();
            RootNode = newRoot;
            RootState = newRootState;
            // The Gumbel root's state belongs to the old root's search
            BeginGumbelRoot(null);

            // Rebuild the value ranges from the kept subtree, so values of discarded branches no longer stretch them
            if (ValueBounds != null)
            {
                ValueBounds = new MinMaxStats();
                PlayerBounds = PlayerBounds != null ? NewPlayerBounds() : null;

                Stack<MCTSNode> pending = new([newRoot]);
                while (pending.TryPop(out MCTSNode? node))
                {
                    uint visits = node.VisitCount;
                    if (visits > 0)
                    {
                        ValueBounds.Update(node.TotalScore / visits);
                        for (int player = 0; PlayerBounds != null && player < MCTSNode.PlayerCount; player++)
                            PlayerBounds[player].Update(node.PlayerScore(player) / visits);
                    }

                    foreach (MCTSNode child in node.Children)
                        pending.Push(child);
                }
            }
        }

        public int GetTreeSize()
        {
            return GetTreeSizeRec(RootNode);
        }

        protected int GetTreeSizeRec(MCTSNode currentSubtreeRoot)
        {
            if (currentSubtreeRoot.IsTerminal || !currentSubtreeRoot.IsExpanded)
            {
                return 1;
            }

            int sum = 0;
            foreach (MCTSNode child in currentSubtreeRoot.Children)
            {
                sum += GetTreeSizeRec(child);
            }
            return sum;
        }

        public (MCTSNode leafNode, GameState stateAtNode) SelectLeafNode(MCTSNode? subtreeRoot = null, GameState? subtreeRootState = null, bool suppressStateCopy = false)
        {
            // If no subtree was specified, start from root of entire tree
            MCTSNode node = subtreeRoot ?? RootNode;
            // (Optimization) Suppress GameState deep copy if flag was set. This directly mutates the given subtree root state
            GameState state = suppressStateCopy
                ? subtreeRootState ?? new GameState(RootState)
                : new GameState(subtreeRootState ?? RootState);

            while (node.IsExpanded)
            {
                node = SelectChild(node);

                // Don't execute empty actions and actions leading into a randomness group (since their direct children are variations of that same action)
                // Apply a copy: Apply rewrites the action's history, and the tree's instance is shared by all threads and iterations
                if (node.LastAction != null && !node.IsOutputRandomnessGroup)
                {
                    node.LastAction!.Clone().Apply(state);

                    // Whether a child ends the game is only known once its action was applied
                    if (state.HasEnded) node.MarkTerminal();
                }
            }

            return (node, state);
        }

        public void ExpandNode(MCTSNode node, GameState state)
        {
            // Guard against double expansion
            // If this node was already concurrently expanded by another thread, return early
            lock(node.ChildLock)
            {
                if(node.IsExpanded)
                {
                    return;
                }

                // Ended games have no actions
                if (state.HasEnded)
                {
                    node.MarkTerminal();
                    return;
                }

                // Children are created without applying their actions: whether they end the game and who acts next is
                // recorded when selection first applies them (see SelectLeafNode) and when they are expanded themselves
                node.ActivePlayerIndex = (sbyte)state.Turn.PlayerIndex;

                // A move that wins at once is the only one worth searching
                List<Action> actions = GetValidActions(state);
                if (WinningMove(state, actions) is Action winning)
                    actions = [winning];
                List<MCTSNode> children = new(actions.Count);
                foreach (var action in actions)
                {
                    // If action has output randomness, get all possible outcomes and group them into a subtree
                    if (action is IOutputRandomnessAction randomAction)
                    {
                        MCTSNode groupNode = new MCTSNode((sbyte)state.Turn.PlayerIndex, node, action, false, true);
                        children.Add(groupNode);

                        List<OutcomeVariant> variants = randomAction.GetOutcomeVariants(state, (sbyte)state.Turn.PlayerIndex);
                        MCTSNode[] outcomes = new MCTSNode[variants.Count];

                        for (int i = 0; i < variants.Count; i++)
                        {
                            (Action variant, double probability) = variants[i];

                            MCTSNode childNode = new MCTSNode(MCTSNode.UnknownPlayer, groupNode, variant)
                            {
                                OutcomeProbability = probability
                            };
                            outcomes[i] = childNode;
                        }

                        // Outcomes are sampled, never chosen
                        groupNode.PublishChildren(outcomes, ownerDecides: false, MCTSNode.UnknownPlayer);
                    }
                    // Otherwise just add the node directly as a child
                    else
                    {
                        MCTSNode childNode = new MCTSNode(MCTSNode.UnknownPlayer, node, action);
                        children.Add(childNode);
                    }
                }

                // Priors from the policy head if the node was evaluated already, uniform until they arrive otherwise
                if (node.PendingPriors is float[] priors && priors.Length == children.Count)
                {
                    for (int i = 0; i < children.Count; i++) children[i].Prior = priors[i];
                    node.HasPriors = node.HasPolicyPriors = true;
                }
                else if (UsesPolicy && children.Count > 0)
                {
                    foreach (MCTSNode child in children) child.Prior = 1f / children.Count;
                    node.HasPriors = true;
                }
                node.PendingPriors = null;

                node.PublishChildren([.. children], HasDecidingPower(node.ActivePlayerIndex, children),
                    actions.Count > 0 ? actions[0].PlayerIndex : MCTSNode.UnknownPlayer);
            }
        }

        /// <summary>
        /// Sets the policy priors of a node's moves (in the order of GetValidActions): on its children if it is expanded
        /// already, otherwise for its expansion
        /// </summary>
        public void ApplyPriors(MCTSNode node, float[] priors)
        {
            lock (node.ChildLock)
            {
                if (!node.IsExpanded)
                {
                    node.PendingPriors = priors;
                    return;
                }
                MCTSNode[] children = node.ChildArray;
                if (children.Length != priors.Length) return;
                for (int i = 0; i < children.Length; i++) children[i].Prior = priors[i];
                node.HasPriors = node.HasPolicyPriors = true;
            }
        }

        public void Backpropagate(MCTSNode node, double result, bool pathAlreadyMarked = false)
        {
            MCTSNode? currentNode = node;

            // Go up in tree until root is reached and add new result to each passed node
            while (currentNode != null)
            {
                // Increment visit count, unless it was already increased by MarkPendingPath before
                if (!pathAlreadyMarked)
                    currentNode.IncrementVisitCount();

                currentNode.AddResult(result);
                if (pathAlreadyMarked)
                    currentNode.ResolvePendingVisit();

                // Keep the tree-wide value range up to date with the node's new mean value
                UpdateBounds(currentNode);

                currentNode = currentNode.Parent;
            }
        }

        /// <summary>
        /// Backpropagation of a result per player (the opponent models that use every player's values); the owner's result
        /// also goes into TotalScore
        /// </summary>
        public void Backpropagate(MCTSNode node, ReadOnlySpan<double> results, bool pathAlreadyMarked = false)
        {
            MCTSNode? currentNode = node;
            double ownerResult = results[_ownerIdx];

            while (currentNode != null)
            {
                if (!pathAlreadyMarked)
                    currentNode.IncrementVisitCount();

                currentNode.AddResults(results);
                currentNode.AddResult(ownerResult);
                if (pathAlreadyMarked)
                    currentNode.ResolvePendingVisit();

                UpdateBounds(currentNode);

                currentNode = currentNode.Parent;
            }
        }

        /// <summary>
        /// Widens the value ranges with the node's mean values. The means count only visits whose results are in: pending visits
        /// of other leaves in flight have no result yet and would pull the means (and so the minimums, which never recover)
        /// towards 0.
        /// </summary>
        private void UpdateBounds(MCTSNode node)
        {
            if (ValueBounds == null) return;

            uint visits = node.ResolvedVisitCount;
            if (visits == 0) return;

            ValueBounds.Update(node.TotalScore / visits);
            for (int player = 0; PlayerBounds != null && player < MCTSNode.PlayerCount; player++)
                PlayerBounds[player].Update(node.PlayerScore(player) / visits);
        }

        public void MarkPendingPath(MCTSNode node)
        {
            MCTSNode? currentNode = node;

            // Go up in tree until root is reached and count a visit at each passed node, whose result Backpropagate adds later
            while (currentNode != null)
            {
                currentNode.MarkPendingVisit();
                currentNode = currentNode.Parent;
            }
        }

        public MCTSNode SelectChild(MCTSNode node)
        {
            // Children are published once, complete, so no lock is needed to read them
            MCTSNode[] children = node.ChildArray;

            // If the node is a grouped output randomness action, sample an outcome according to its probability
            if (node.IsOutputRandomnessGroup)
            {
                return SampleOutcome(children);
            }

            // The Gumbel root: Sequential Halving over its candidates instead of PUCT (below the root PUCT as before)
            if (node == RootNode && Volatile.Read(ref _gumbelSettings) != null)
                return SelectGumbelRootChild(children);

            if (Model == OpponentModel.Random)
            {
                // Select a random move if the player this agent is representing has no deciding power over the next action
                // This is to avoid the AI from making intentional bad moves on other players' turns
                if (!node.OwnerDecides)
                {
                    // From the tree's source, so a seeded search picks the same opponent moves
                    return children[_random.Next(children.Length)];
                }

                // Only select best move if the player has deciding power, in one pass with values shared by all children
                double logParentVisits = Math.Log(node.VisitCount);
                MinMaxStats.Range? valueRange = ValueBounds?.GetRange();

                MCTSNode best = children[0];
                double bestValue = double.NegativeInfinity;
                foreach (MCTSNode child in children)
                {
                    // Slight random jitter to break ties (especially important for unexplored nodes, which share one value). It
                    // decides only between children within 1e-5 of each other, but over a whole search that is enough for two
                    // unseeded runs to grow different trees
                    double value = child.GetUCT(_explorationParameter, logParentVisits, valueRange) + _random.NextDouble() * 1e-5;
                    if (value > bestValue)
                    {
                        best = child;
                        bestValue = value;
                    }
                }

                return best;
            }

            // Every decision by UCT: on the deciding player's own value (MaxN), or for the others on the owner's value
            // turned around (Paranoid)
            int decider = node.DeciderIndex;
            int valuePlayer = Model == OpponentModel.MaxN ? decider : _ownerIdx;
            bool invert = Model == OpponentModel.Paranoid && decider != _ownerIdx;
            MinMaxStats.Range? range = PlayerBounds?[valuePlayer].GetRange();
            if (node.HasPriors)
            {
                // Below the root Gumbel MuZero's rule if it is on (it implies MaxN, so the value player is the decider)
                if (_gumbelInteriorScale > 0 && node != RootNode)
                    return SelectByGumbelInterior(node, children, decider);
                return SelectByPUCT(node, children, valuePlayer, invert, range);
            }

            double logVisits = Math.Log(node.VisitCount);
            MCTSNode chosen = children[0];
            double chosenValue = double.NegativeInfinity;
            foreach (MCTSNode child in children)
            {
                // The same tie-break jitter, from the tree's source
                double value = child.GetUCT(_explorationParameter, logVisits, range, valuePlayer, invert) + _random.NextDouble() * 1e-5;
                if (value > chosenValue)
                {
                    chosen = child;
                    chosenValue = value;
                }
            }

            return chosen;
        }

        /// <summary>
        /// The child with the highest PUCT for the deciding player; unvisited children count as the node's own mean minus
        /// FirstPlayReduction
        /// </summary>
        private MCTSNode SelectByPUCT(MCTSNode node, MCTSNode[] children, int valuePlayer, bool invert, MinMaxStats.Range? range)
        {
            uint resolved = node.ResolvedVisitCount;
            double parentMean = resolved == 0 ? 0.5 : node.PlayerScore(valuePlayer) / resolved;
            if (range != null) parentMean = range.Value.Normalize(parentMean);
            if (invert) parentMean = 1 - parentMean;
            double firstPlayValue = parentMean - FirstPlayReduction;
            double sqrtVisits = Math.Sqrt(Math.Max(node.VisitCount, 1));

            MCTSNode chosen = children[0];
            double chosenValue = double.NegativeInfinity;
            foreach (MCTSNode child in children)
            {
                // Tie-break jitter as above: unvisited children share firstPlayValue, so it decides which of them goes first
                double value = child.GetPUCT(_explorationParameter, sqrtVisits, range, valuePlayer, invert, firstPlayValue, ResolvedMean) + _random.NextDouble() * 1e-5;
                if (value > chosenValue)
                {
                    chosen = child;
                    chosenValue = value;
                }
            }
            return chosen;
        }

        /// <summary>
        /// Above 0, a decision below the root takes Gumbel MuZero's interior selection instead of PUCT (mctx's
        /// gumbel_muzero_interior_action_selection, see GumbelInteriorChoice) on the decider's own values, with this the scale
        /// of the values (mctx's value_scale, 0.1). The root keeps its own rule, PUCT or the Gumbel root. Set by MCTSSearch at
        /// the start of every search (MCTSSearch.GumbelInterior); needs the MaxN opponent model, the only one that records
        /// every player's values. 0, the default, is PUCT below the root.
        /// </summary>
        public double GumbelInteriorScale
        {
            get => _gumbelInteriorScale;
            set
            {
                if (!(value >= 0)) throw new ArgumentOutOfRangeException(nameof(value), "The scale of Gumbel's selection below the root must not be negative.");
                if (value > 0 && Model != OpponentModel.MaxN)
                    throw new InvalidOperationException($"Gumbel's selection below the root ranks the moves by the decider's own values, which needs the MaxN opponent model, not {Model}.");
                _gumbelInteriorScale = value;
            }
        }
        private double _gumbelInteriorScale;

        public void SetGumbelInterior(double valueScale) => GumbelInteriorScale = valueScale;

        // The interior rule's buffers, one set per selecting thread (grown to the most moves seen), so no choice allocates
        [ThreadStatic] private static InteriorBuffers? t_interiorBuffers;

        private sealed class InteriorBuffers
        {
            public float[] Priors = [];
            public uint[] Resolved = [], Visits = [];
            public double[] Values = [], Logits = [];

            public void Ensure(int moves)
            {
                if (Priors.Length >= moves) return;
                int size = Math.Max(moves, 2 * Priors.Length);
                Priors = new float[size];
                Resolved = new uint[size];
                Visits = new uint[size];
                Values = new double[size];
                Logits = new double[size];
            }
        }

        /// <summary>
        /// The child Gumbel MuZero's interior rule picks (GumbelInteriorChoice) from the children's priors, their visits with
        /// results and the decider's mean values over those, all their visits (in flight too, so a batch spreads) and the
        /// node's own mean value (a fair share before its first result is in). As at the Gumbel root, the node's value is its
        /// running mean, not the net's raw value mctx mixes in.
        /// </summary>
        private MCTSNode SelectByGumbelInterior(MCTSNode node, MCTSNode[] children, int decider)
        {
            int n = children.Length;
            if (n == 1) return children[0];
            InteriorBuffers buffers = t_interiorBuffers ??= new();
            buffers.Ensure(n);
            Span<float> priors = buffers.Priors.AsSpan(0, n);
            Span<uint> resolved = buffers.Resolved.AsSpan(0, n), visits = buffers.Visits.AsSpan(0, n);
            Span<double> values = buffers.Values.AsSpan(0, n);
            for (int c = 0; c < n; c++)
            {
                MCTSNode child = children[c];
                priors[c] = child.Prior;
                // All visits first, so the resolved ones read after them never exceed them
                visits[c] = child.VisitCount;
                resolved[c] = Math.Min(child.ResolvedVisitCount, visits[c]);
                values[c] = resolved[c] == 0 ? double.NaN : child.PlayerScore(decider) / resolved[c];
            }
            uint nodeResolved = node.ResolvedVisitCount;
            double nodeValue = nodeResolved == 0 ? 1.0 / MCTSNode.PlayerCount : node.PlayerScore(decider) / nodeResolved;
            return children[GumbelInteriorChoice(priors, resolved, values, visits, nodeValue, _gumbelInteriorScale, buffers.Logits.AsSpan(0, n))];
        }

        /// <summary>
        /// Gumbel MuZero's choice below the root (mctx's gumbel_muzero_interior_action_selection with
        /// qtransform_completed_by_mix_value): the move with the highest π′(a) − N(a) / (1 + ΣN). π′ is the softmax of the
        /// improved policy's logits (ImprovedPolicyLogits: log prior + (50 + most visits) * scale * completed Q, the completed
        /// values rescaled to their own band as mctx does), on the visits with results (resolvedVisits) and their mean values
        /// (values, NaN without a result), the node's value mixed in for unvisited moves. N counts all visits, those in flight
        /// too. Deterministic: of equal moves the first.
        /// </summary>
        public static int GumbelInteriorChoice(ReadOnlySpan<float> priors, ReadOnlySpan<uint> resolvedVisits, ReadOnlySpan<double> values, ReadOnlySpan<uint> visits,
            double nodeValue, double scale)
        {
            return GumbelInteriorChoice(priors, resolvedVisits, values, visits, nodeValue, scale, new double[priors.Length]);
        }

        /// <summary>
        /// GumbelInteriorChoice with a buffer of the moves' length for the logits, for the tree's every choice
        /// </summary>
        public static int GumbelInteriorChoice(ReadOnlySpan<float> priors, ReadOnlySpan<uint> resolvedVisits, ReadOnlySpan<double> values, ReadOnlySpan<uint> visits,
            double nodeValue, double scale, Span<double> buffer)
        {
            int n = priors.Length;
            if (visits.Length != n || buffer.Length != n)
                throw new ArgumentException($"{n} priors, {visits.Length} visit counts and a buffer of {buffer.Length}.", nameof(visits));
            if (n == 1) return 0;

            // The improved policy's logits, then their softmax in place (shifted by the largest, so nothing overflows)
            ImprovedPolicyLogits(priors, resolvedVisits, values, nodeValue, scale, null, GumbelRoot.VisitOffset, buffer, rescaleToMoves: true);
            double top = double.NegativeInfinity;
            foreach (double logit in buffer) top = Math.Max(top, logit);
            double sum = 0;
            for (int i = 0; i < n; i++) sum += buffer[i] = Math.Exp(buffer[i] - top);

            // π′ minus each move's share of one more than all visits
            double total = 0;
            foreach (uint v in visits) total += v;
            int best = 0;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                double score = buffer[i] / sum - visits[i] / (1 + total);
                if (score > bestScore)
                {
                    best = i;
                    bestScore = score;
                }
            }
            return best;
        }

        private MCTSNode SampleOutcome(MCTSNode[] outcomes)
        {
            double total = 0;
            foreach (MCTSNode outcome in outcomes)
                total += outcome.OutcomeProbability;
            // An outcome by its probability, from the tree's source, so a seeded search draws the same dice, steals and cards
            double remaining = _random.NextDouble() * total;

            foreach (MCTSNode outcome in outcomes)
            {
                remaining -= outcome.OutcomeProbability;
                if (remaining < 0) return outcome;
            }

            // Floating point leftovers
            return outcomes[^1];
        }

        private bool HasDecidingPower(sbyte activePlayerIdx, List<MCTSNode> children)
        {
            // A player has deciding power if one of the following is true:
            // - It's the player's turn and nobody has to discard
            // - The player has to discard and nobody with a lower playerIndex has to discard
            bool isOwnersTurn = activePlayerIdx == _ownerIdx;
            bool discardRequired = children.Any(x => x.LastAction != null && x.LastAction is DiscardAction);
            bool ownerHasToDiscard = children.Any(x => x.LastAction != null && x.LastAction is DiscardAction discardAction && discardAction.PlayerIndex == _ownerIdx);
            bool previousHasToDiscard = children.Any(x => x.LastAction != null && x.LastAction is DiscardAction discardAction && discardAction.PlayerIndex < _ownerIdx);

            bool hasDecidingPower = isOwnersTurn && !discardRequired || ownerHasToDiscard && !previousHasToDiscard;
            return hasDecidingPower;
        }

        /// <summary>
        /// A move that ends the game with a win for the player making it, or null. Only moves without a random outcome are
        /// tried, and only by a player at most 2 victory points short of winning (no single move gains more).
        /// </summary>
        public static Action? WinningMove(GameState state, IReadOnlyList<Action> actions)
        {
            if (actions.Count < 2) return null;
            sbyte mover = actions[0].PlayerIndex;
            if (state.Players[mover].VictoryPoints.Total < state.Settings.VictoryPoints - 2) return null;

            foreach (Action action in actions)
            {
                if (action is IOutputRandomnessAction || action.PlayerIndex != mover) continue;
                GameState after = new(state);
                action.Clone().Apply(after);
                if (after.HasEnded && after.Turn.PlayerIndex == mover) return action;
            }
            return null;
        }

        /// <summary>
        /// Throws if a search would start while a trade between players is open: those are decided outside every search tree
        /// (see MCTSTree), so the agent answers or picks before it searches
        /// </summary>
        public static void RefuseOpenTrade(GameState root)
        {
            if (root.Turn.PendingTrade != null)
                throw new ArgumentException("Trades between players are not part of the search tree: agents decide them outside the search "
                    + "(TradeDecisions, TradeOffers), so a search can't start while an offer is open.", nameof(root));
        }

        /// <summary>
        /// The legal moves of the player to act, the edges of the search trees. Offers and counteroffers between players are
        /// never among them (they can be any combination of cards; agents make them outside the search, see TradeOffers), so
        /// no trade between players ever opens inside a tree.
        /// </summary>
        public static List<Action> GetValidActions(GameState state)
        {
            sbyte activePlayerIdx = (sbyte)state.Turn.PlayerIndex;

            // An open trade between players (only with free trade): the answers or partner picks of the player to act, for
            // whoever asks for the legal moves outside a search. No tree reaches this: a tree refuses to start at an open offer
            // and offers are never listed, so agents decide these in TradeDecisions instead
            if (state.Turn.PendingTrade is TradeOffer offer)
                return LegalActionProvider.GetActionsForState(state, offer.NextResponder ?? offer.Offerer);

            // One list for every move type, each adding its moves in this order (the order of a node's children, their priors
            // and the policy targets)
            List<Action> actions = [];

            FirstInitialSettlementAction.AddActionsForState(state, activePlayerIdx, actions);
            if (actions.Count > 0)
                return actions;

            SecondInitialSettlementAction.AddActionsForState(state, activePlayerIdx, actions);
            if (actions.Count > 0)
                return actions;

            // Discards are assumed to be in player index order, since the outcome is order-invariant
            // Therefore only the discards of the next player in order are shown
            for (int playerToDiscardIdx = 0; playerToDiscardIdx < state.Players.Length; playerToDiscardIdx++)
            {
                if (DiscardAction.IsTurnValid(state.Turn, playerToDiscardIdx))
                {
                    DiscardAction.AddActionsForState(state, (sbyte)playerToDiscardIdx, actions);

                    if (actions.Count > 0)
                        return actions;
                }
            }

            EndTurnAction.AddActionsForState(state, activePlayerIdx, actions);

            RollAction.AddActionsForState(state, activePlayerIdx, actions);
            RobberAction.AddActionsForState(state, activePlayerIdx, actions);

            FirstInitialRoadAction.AddActionsForState(state, activePlayerIdx, actions);
            SecondInitialRoadAction.AddActionsForState(state, activePlayerIdx, actions);

            RoadAction.AddActionsForState(state, activePlayerIdx, actions);
            SettlementAction.AddActionsForState(state, activePlayerIdx, actions);
            CityAction.AddActionsForState(state, activePlayerIdx, actions);
            BuyDevelopmentCardAction.AddActionsForState(state, activePlayerIdx, actions);

            KnightAction.AddActionsForState(state, activePlayerIdx, actions);
            MonopolyAction.AddActionsForState(state, activePlayerIdx, actions);
            RoadBuildingAction.AddActionsForState(state, activePlayerIdx, actions);
            YearOfPlentyAction.AddActionsForState(state, activePlayerIdx, actions);

            FourToOneTradeAction.AddActionsForState(state, activePlayerIdx, actions);
            ThreeToOneTradeAction.AddActionsForState(state, activePlayerIdx, actions);
            TwoToOneTradeAction.AddActionsForState(state, activePlayerIdx, actions);

            return actions;
        }
    }
}
