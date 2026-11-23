namespace Agents.MCTS
{
    /// <summary>
    /// What a search with the Gumbel root needs (see MCTSSearch.GumbelConsidered): the most candidates, the budget its
    /// table is sized for, the table's length (the budget plus what a batched search may run past it), the noise per legal
    /// move of the root state (zeros without noise), the scale of the values in the scores, whether the final move takes
    /// the noise too (a sampled move) or only the scores (the best move the search found), and whether the root moves'
    /// values are rescaled to their own band (mctx) or normalized to the decider's range in the tree
    /// </summary>
    public sealed record GumbelRootSettings(int Considered, long Budget, int Length, double[] Noise, double ValueScale, bool FinalWithNoise, bool Rescale = true);

    /// <summary>
    /// The Gumbel root of Gumbel MuZero (Danihelka et al., 2022, "Policy improvement by planning with Gumbel"), as mctx's
    /// gumbel_muzero_root_action_selection: the root's moves are scored by Gumbel noise + log prior + (50 + most visits) *
    /// scale * completed Q (the logits of the improved policy, see MCTSTree.ImprovedPolicyLogits), and each iteration goes to
    /// the best scored move among those at the visit count the Sequential Halving table gives for it. So the first round
    /// visits the top k by noise + log prior (k moves drawn without replacement by the prior), and every later round halves
    /// the candidates, keeping the best by score. The move played is the best scored of the most visited.
    /// </summary>
    public static class GumbelRoot
    {
        /// <summary>
        /// The visits added to the most visited move's in the scale of the values (mctx's maxvisit_init)
        /// </summary>
        public const double VisitOffset = 50;

        /// <summary>
        /// The visit count each iteration's move must have, mctx's get_sequence_of_considered_visits: rounds of the
        /// considered moves, each round giving each of them budget / (ceil(log2 maxConsidered) * considered) visits (at least
        /// one), then halving them (to no fewer than two). Past the budget (a batched search runs whole batches) the last two
        /// go on the same way, so the first `budget` entries are mctx's. One move takes every visit.
        /// </summary>
        public static int[] ConsideredVisits(int maxConsidered, long budget, int length)
        {
            if (maxConsidered < 1) throw new ArgumentOutOfRangeException(nameof(maxConsidered), "At least one move must be considered.");
            if (budget < 1) throw new ArgumentOutOfRangeException(nameof(budget), "The budget must be at least one iteration.");
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length), "The length must not be negative.");

            int[] sequence = new int[length];
            if (maxConsidered == 1)
            {
                for (int i = 0; i < length; i++) sequence[i] = i;
                return sequence;
            }

            int log2Max = (int)Math.Ceiling(Math.Log2(maxConsidered));
            int[] visits = new int[maxConsidered];
            int considered = maxConsidered, n = 0;
            while (n < length)
            {
                // budget / (log2Max * considered) as mctx's int(), at least one round
                long extra = Math.Max(1, budget / ((long)log2Max * considered));
                for (long round = 0; round < extra && n < length; round++)
                {
                    for (int i = 0; i < considered && n < length; i++) sequence[n++] = visits[i];
                    for (int i = 0; i < considered; i++) visits[i]++;
                }
                considered = Math.Max(2, considered / 2);
            }
            return sequence;
        }

        /// <summary>
        /// Every move's score: its noise plus the improved policy's logit (MCTSTree.ImprovedPolicyLogits: log prior +
        /// (VisitOffset + most visits) * scale * completed Q). A move counts as visited with visits and a value; one whose
        /// visits are all still in flight (NaN) counts as unvisited. With rescale the completed values are mapped to their
        /// own min and max over the moves, as mctx does in the search (the range then unused); otherwise to the range.
        /// </summary>
        public static double[] Scores(ReadOnlySpan<float> priors, ReadOnlySpan<uint> visits, ReadOnlySpan<double> values, double rootValue, double scale,
            MinMaxStats.Range? range, ReadOnlySpan<double> noise, bool rescale = false)
        {
            double[] scores = new double[priors.Length];
            Scores(priors, visits, values, rootValue, scale, range, noise, scores, rescale);
            return scores;
        }

        /// <summary>
        /// Scores into a buffer of the moves' length, for the tree's every root choice
        /// </summary>
        public static void Scores(ReadOnlySpan<float> priors, ReadOnlySpan<uint> visits, ReadOnlySpan<double> values, double rootValue, double scale,
            MinMaxStats.Range? range, ReadOnlySpan<double> noise, Span<double> scores, bool rescale = false)
        {
            if (noise.Length != priors.Length) throw new ArgumentException($"{noise.Length} noise values for {priors.Length} moves.", nameof(noise));
            MCTSTree.ImprovedPolicyLogits(priors, visits, values, rootValue, scale, range, VisitOffset, scores, rescale);
            for (int i = 0; i < scores.Length; i++) scores[i] += noise[i];
        }

        /// <summary>
        /// The best scored move among those with exactly `considered` visits (mctx's score_considered), -1 if there is none
        /// </summary>
        public static int Choose(ReadOnlySpan<uint> visits, uint considered, ReadOnlySpan<double> scores)
        {
            int best = -1;
            for (int i = 0; i < visits.Length; i++)
                if (visits[i] == considered && (best < 0 || scores[i] > scores[best])) best = i;
            return best;
        }

        /// <summary>
        /// The move played after the search: the best scored of the most visited (mctx's gumbel_muzero_policy)
        /// </summary>
        public static int Final(ReadOnlySpan<uint> visits, ReadOnlySpan<double> scores)
        {
            uint most = 0;
            foreach (uint v in visits) most = Math.Max(most, v);
            return Choose(visits, most, scores);
        }

        /// <summary>
        /// Standard Gumbel noise times the scale, -log(-log U) per move; all zeros without drawing anything at scale 0
        /// </summary>
        public static double[] Noise(int count, double scale, Random random)
        {
            if (scale < 0) throw new ArgumentOutOfRangeException(nameof(scale), "The noise scale must not be negative.");
            double[] noise = new double[count];
            if (scale == 0) return noise;
            for (int i = 0; i < count; i++)
            {
                // U in (0, 1): 0 would give an infinity
                double u;
                do u = random.NextDouble(); while (u <= 0);
                noise[i] = -Math.Log(-Math.Log(u)) * scale;
            }
            return noise;
        }
    }
}
