namespace Agents.MCTS
{
    // The Gumbel settings of the search: the Gumbel root at the root (see GumbelRoot) and Gumbel MuZero's selection below it
    public sealed partial class MCTSSearch
    {
        /// <summary>
        /// Above 0, the root spreads its budget by the Gumbel root of Gumbel MuZero over at most this many candidates
        /// (GumbelRoot; mctx's default is 16) instead of PUCT, PUCT below it as before. Needs an iteration budget (the table
        /// of Sequential Halving is sized for it), the MaxN opponent model and no Dirichlet noise; the root's priors are
        /// evaluated anew every search, so LastRootPolicy always holds them. 0, the default, is PUCT at the root.
        /// </summary>
        public int GumbelConsidered
        {
            get => _gumbelConsidered;
            set => _gumbelConsidered = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The Gumbel root's candidates must not be negative.");
        }
        private int _gumbelConsidered;

        /// <summary>
        /// Scale of the Gumbel noise on the root's scores (1 is a standard Gumbel, the candidates then a draw without
        /// replacement by the prior; 0, the default, takes the top priors)
        /// </summary>
        public double GumbelNoiseScale
        {
            get => _gumbelNoiseScale;
            set => _gumbelNoiseScale = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The Gumbel noise scale must not be negative.");
        }
        private double _gumbelNoiseScale;

        /// <summary>
        /// Whether the move played after a Gumbel root search takes the noise too (a sampled move, as in Gumbel MuZero's
        /// self-play), or only the scores (the best the search found; the default)
        /// </summary>
        public bool GumbelFinalNoise { get; set; }

        /// <summary>
        /// Whether decisions below the root take Gumbel MuZero's interior selection instead of PUCT (mctx's
        /// gumbel_muzero_interior_action_selection, see MCTSTree.GumbelInteriorScale), with the values at GumbelValueScale;
        /// the root keeps its own rule (PUCT, or the Gumbel root with GumbelConsidered). Needs the MaxN opponent model and the
        /// open-hand tree; nodes without priors (a value net without a policy head, unless UniformPriors) keep UCT. Off by
        /// default.
        /// </summary>
        public bool GumbelInterior { get; set; }

        /// <summary>
        /// Scale of the values in the Gumbel root's scores and in the interior selection (mctx's value_scale, 0.1 by default
        /// as there)
        /// </summary>
        public double GumbelValueScale
        {
            get => _gumbelValueScale;
            set => _gumbelValueScale = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The Gumbel value scale must be above 0.");
        }
        private double _gumbelValueScale = 0.1;

        /// <summary>
        /// Whether the Gumbel root's scores rescale the root moves' completed values to their own min and max, as mctx does
        /// (the default: the best move 1, the worst 0), or normalize them to the decider's range in the tree, where the root's
        /// moves span only about a fifth of it (median 17% at 800 iterations): with the scale 0.05 of the first version the
        /// values weighed about ten times less than in mctx
        /// </summary>
        public bool GumbelRescaleValues { get; set; } = true;

        /// <summary>
        /// Checks a search's Gumbel settings and tells the tree which rule decides below the root, at the start of every search
        /// </summary>
        private void BeginGumbel(ISearchTree tree, long iterationLimit)
        {
            bool gumbel = GumbelConsidered > 0;
            if (gumbel && iterationLimit <= 0)
                throw new InvalidOperationException("The Gumbel root needs an iteration budget: its table of Sequential Halving is sized for it.");
            if (gumbel && RootNoiseWeight > 0)
                throw new InvalidOperationException("The Gumbel root takes its noise from GumbelNoiseScale, not from the Dirichlet root noise.");
            // Below the root PUCT or Gumbel's rule, told to the tree every search (it may be reused from one without it)
            tree.SetGumbelInterior(GumbelInterior ? GumbelValueScale : 0);
        }

        /// <summary>
        /// The Gumbel root's settings for this search, once the root's priors are in (its noise is drawn here, after them);
        /// null for PUCT at the root or a finished game
        /// </summary>
        private GumbelRootSettings? GumbelRootSettingsFor(ISearchTree tree, long iterationLimit)
        {
            if (GumbelConsidered <= 0 || tree.RootState.HasEnded) return null;
            // The table runs past the budget by what whole batches and the root's expansion may add
            return new GumbelRootSettings(GumbelConsidered, iterationLimit, checked((int)(iterationLimit + (MaxBatchesForRoot + 2L) * LeavesPerBatch)),
                GumbelRoot.Noise(MCTSTree.GetValidActions(tree.RootState).Count, GumbelNoiseScale, NoiseRandom), GumbelValueScale, GumbelFinalNoise,
                GumbelRescaleValues);
        }
    }
}
