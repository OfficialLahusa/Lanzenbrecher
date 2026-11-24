namespace Agents.MCTS
{
    // The Gumbel parts of the open-hand tree: the Gumbel root's state and choices at the root (see GumbelRoot,
    // MCTSSearch.GumbelConsidered) and Gumbel MuZero's selection below it (MCTSSearch.GumbelInterior)
    public partial class MCTSTree
    {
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
    }
}
