using Agents;
using Agents.MCTS;
using Common;
using Common.Actions;
using System.Diagnostics;
using Action = Common.Actions.Action;

namespace SelfPlayCollector
{
    /// <summary>
    /// A position recorded after a full search: the state vector, the player deciding there, the search's mean result of
    /// every player at the root, and the visits of the root moves by their index in MCTSTree.GetValidActions (the order of
    /// the root's children), only those with visits; Moves are all legal moves in that order (MCTSTree.LegalMoveVisits).
    /// Per legal move in the same order, the inputs of Gumbel targets: RawVisits (without target pruning), Values (the
    /// decider's mean result, NaN without visits) and Priors (the root's priors before the noise, null if the search had
    /// none); Range is the decider's value range in the tree (null before two distinct values).
    /// </summary>
    internal sealed record RecordedPosition(int ActionIndex, int Round, int Actor, Half[] Features, double[] RootValues, uint RootVisits,
        long Iterations, (int move, uint visits)[] Visits, Action[] Moves, uint[] RawVisits, double[] Values, float[]? Priors,
        (double Min, double Max)? Range);

    /// <summary>
    /// A played game: its ID and seed, the final state with all actions (a save file replays them from the seed's initial
    /// state), the recorded positions, and whether it ended (games stopped at the action limit have no winner)
    /// </summary>
    internal sealed record GameRecord(long Game, ulong Seed, GameState FinalState, List<Action> Actions, List<RecordedPosition> Positions,
        int SearchedMoves, double Seconds)
    {
        public bool Finished => FinalState.HasEnded;

        // Players can only win on their own turn, so the turn player of an ended game is the winner
        public int Winner => Finished ? FinalState.Turn.PlayerIndex : -1;
    }

    /// <summary>
    /// One self-play game: every decision with more than one option is searched with MCTS (max^n) on one tree for all
    /// seats, re-rooted after every action. With FullSearchProbability a decision gets a full search and its position is
    /// recorded, otherwise a fast one (playout cap randomization, Wu 2019). The first TemperatureMoves searched decisions
    /// sample their move from the visits.
    /// </summary>
    internal static class SelfPlayGame
    {
        public const int PlayerCount = 4;

        /// <summary>
        /// The game's initial state: map and development card deck come from the seed, as in DatasetCollector.PlayMatch
        /// </summary>
        public static GameState InitialState(ulong seed, bool centerDesert)
        {
            Utils.Random.SeedCurrentThread(Seeds.ToInt32(seed));
            return new GameState(MapGenerator.GenerateRandomClassic(centerDesert), PlayerCount);
        }

        /// <summary>
        /// Plays the game, or returns null if it was cancelled
        /// </summary>
        public static async Task<GameRecord?> PlayAsync(long game, ulong seed, SelfPlaySettings settings, MCTSSearch search, IStateVectorizer vectorizer,
            System.Action<long> countIterations, CancellationToken cancellation)
        {
            var stopwatch = Stopwatch.StartNew();
            GameState state = InitialState(seed, settings.CenterDesert);
            Random random = new(Seeds.ToInt32(Seeds.Derive(seed, 1)));
            List<Action> actions = [];
            List<RecordedPosition> positions = [];
            MCTSTree? tree = null;
            int searchedMoves = 0;
            BeliefTracker[]? trackers = settings.HiddenInformation
                ? Enumerable.Range(0, state.Players.Length).Select(seat => new BeliefTracker(seat, state)).ToArray() : null;
            float[] features = new float[trackers != null ? ViewVectorizer.FeatureDim : vectorizer.FeatureDim];

            while (!state.HasEnded && actions.Count < settings.MaxActions)
            {
                if (cancellation.IsCancellationRequested) return null;

                List<Action> valid = MCTSTree.GetValidActions(state);
                Action action;
                if (valid.Count == 1)
                {
                    action = valid[0];
                }
                else
                {
                    // Under hidden information the seat to act searches a world drawn from its view, new for every decision
                    int actor = Enumerable.Range(0, state.Players.Length).First(state.CanPlayerAct);
                    if (trackers != null)
                    {
                        GameState world = trackers[actor].Determinize(trackers[actor].View(state), random);
                        tree = new MCTSTree(world, (sbyte)state.Turn.PlayerIndex, settings.Exploration, model: OpponentModel.MaxN);
                        if (vectorizer is ViewVectorizer view) view.Observer = actor;
                    }
                    else if (tree == null || !tree.RootState.Equals(state))
                        tree = new MCTSTree(new GameState(state), (sbyte)state.Turn.PlayerIndex, settings.Exploration, model: OpponentModel.MaxN);

                    bool full = random.NextDouble() < settings.FullSearchProbability;
                    int iterations = full ? settings.FullIterations : settings.FastIterations;
                    bool gumbel = settings.GumbelConsidered > 0;
                    bool sampled = searchedMoves < settings.TemperatureMoves && settings.Temperature > 0;
                    ConfigureSearch(search, settings, full, sampled, random);
                    await search.RunAsync(tree, double.PositiveInfinity, iterations).ConfigureAwait(false);
                    countIterations(search.LastSearch!.Iterations);

                    // The Gumbel root's own visits (no pruning: it has no Dirichlet noise to undo), else the tree's
                    if (full)
                        positions.Add(Record(state, actions.Count, tree, search.LastSearch.Iterations, vectorizer, features,
                            settings.PruneTargets && !gumbel ? search.LastRootPolicy : null, trackers?[actor], search.LastRootPolicy,
                            gumbel ? tree.GumbelVisits : null));

                    // The Gumbel root plays its own final move, with the noise where the move is sampled
                    action = gumbel || !sampled ? tree.GetMostPromisingMove() : tree.SampleMove(settings.Temperature, random);
                    searchedMoves++;

                    // A move of a drawn world: its outcome (a stolen or drawn card) is the real game's to decide
                    if (trackers != null && action is IReplayAction)
                    {
                        action = action.Clone();
                        ((IReplayAction)action).ClearHistory();
                    }
                }

                GameState? before = trackers != null ? new GameState(state) : null;
                action.Apply(state);
                actions.Add(action);
                if (trackers != null)
                {
                    foreach (BeliefTracker tracker in trackers) tracker.Observe(before!, action, state);
                    tree = null;
                }
                else tree = Advance(tree, action);
            }

            return new GameRecord(game, seed, state, actions, positions, searchedMoves, stopwatch.Elapsed.TotalSeconds);
        }

        /// <summary>
        /// A decision's search settings: Dirichlet root noise on the full searches only, whose visits become policy targets
        /// (as in KataGo); with the Gumbel root its noise instead, on the full searches (to explore for the targets) and on
        /// the sampled decisions at the start of a game (where the noisy best move replaces the temperature), the final move
        /// noisy only where it is sampled
        /// </summary>
        internal static void ConfigureSearch(MCTSSearch search, SelfPlaySettings settings, bool full, bool sampled, Random random)
        {
            bool gumbel = settings.GumbelConsidered > 0;
            search.RootNoiseWeight = full && !gumbel ? settings.RootNoise : 0;
            search.RootNoiseConcentration = settings.RootNoiseConcentration;
            search.GumbelConsidered = settings.GumbelConsidered;
            search.GumbelValueScale = settings.GumbelValueScale;
            search.GumbelRescaleValues = !settings.GumbelTreeRange;
            search.GumbelInterior = settings.GumbelInterior;
            search.GumbelNoiseScale = gumbel && (full || sampled) ? 1 : 0;
            search.GumbelFinalNoise = gumbel && sampled;
            search.NoiseRandom = random;
        }

        /// <param name="cleanPriors">The root's priors before the root noise, to record the visits without those the noise
        /// caused (MCTSTree.PrunedRootVisits); null records the visits as they are</param>
        /// <param name="tracker">Under hidden information the actor's tracker: the position is recorded as its view</param>
        /// <param name="rootPolicy">The root's priors before the noise over the legal moves (MCTSSearch.LastRootPolicy), recorded
        /// for Gumbel targets; null, or of another length, records none</param>
        /// <param name="ownVisits">A Gumbel root search's own visits per root child (MCTSTree.GumbelVisits): recorded as both the
        /// visits and the raw visits, without those a reused subtree brought; null takes the tree's</param>
        internal static RecordedPosition Record(GameState state, int actionIndex, MCTSTree tree, long iterations, IStateVectorizer vectorizer, float[] features,
            float[]? cleanPriors, BeliefTracker? tracker = null, float[]? rootPolicy = null, uint[]? ownVisits = null)
        {
            if (tracker != null) ViewVectorizer.VectorizeView(state, tracker, features);
            else vectorizer.VectorizeInto(state, features);
            Half[] row = new Half[features.Length];
            for (int i = 0; i < features.Length; i++)
                row[i] = (Half)features[i];

            // All legal moves, also where the tree searched only a winning move (it gets the visits, the others 0)
            (Action[] moves, uint[] counts) = tree.LegalMoveVisits(ownVisits ?? (cleanPriors != null ? tree.PrunedRootVisits(cleanPriors) : null));
            var visits = new List<(int, uint)>();
            for (int i = 0; i < moves.Length; i++)
                if (counts[i] > 0) visits.Add((i, counts[i]));

            // The inputs of Gumbel targets over the same legal moves: raw visits, the decider's values, the priors, its value range
            int decider = tree.RootNode.DeciderIndex;
            uint[] raw = tree.LegalMoveVisits(ownVisits).visits;
            double[] values = tree.LegalMoveValues(decider).values;
            float[]? priors = rootPolicy != null && rootPolicy.Length == moves.Length ? (float[])rootPolicy.Clone() : null;
            MinMaxStats.Range? bounds = tree.PlayerBounds?[decider].GetRange();
            (double, double)? range = bounds is MinMaxStats.Range seen && seen.Max > seen.Min ? (seen.Min, seen.Max) : null;

            return new RecordedPosition(actionIndex, state.Turn.RoundCounter, decider, row, tree.RootValues(), tree.RootNode.VisitCount,
                iterations, visits.ToArray(), moves, raw, values, priors, range);
        }

        /// <summary>
        /// The tree after the action was applied to the game, as MCTSAgent.HandleAction keeps it; null to start over
        /// </summary>
        private static MCTSTree? Advance(MCTSTree? tree, Action action)
        {
            if (tree == null) return null;

            MCTSNode? nextRoot = tree.FindChildForAction(action);
            GameState nextState = new(tree.RootState);
            Action replay = action.Clone();
            if (nextRoot == null || !replay.IsValidFor(nextState)) return null;

            // The real action keeps the outcome that happened (e.g. the dice pair behind a roll total)
            replay.Apply(nextState);
            tree.ReRoot(nextRoot, nextState);
            return tree;
        }
    }
}
