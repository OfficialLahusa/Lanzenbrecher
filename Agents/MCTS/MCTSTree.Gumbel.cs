namespace Agents.MCTS
{
    // The parts of the open-hand tree from Gumbel MuZero (Danihelka et al. 2022): the final move by the improved policy
    // (FinalMoveScale), the Gumbel root's state and choices at the root (see GumbelRoot, MCTSSearch.GumbelConsidered) and
    // the selection below the root (MCTSSearch.GumbelInterior)
    public partial class MCTSTree
    {
        /// <summary>
        /// Above 0, GetMostPromisingMove plays the top of the improved policy of Gumbel MuZero instead of the most visited
        /// move: the argmax of log prior + (50 + most visits) * this * completed Q, the decider's values normalized to the
        /// tree's range (see ImprovedPolicyChoice; the policy targets' gumbel_targets with c_scale this). 0, the default,
        /// plays the most visited move.
        /// </summary>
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
