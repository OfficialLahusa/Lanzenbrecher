using Agents.Inference;
using System.Globalization;

namespace Arena
{
    public class Program
    {
        public static int Main(string[] args)
        {
            CommandLine commandLine;
            try
            {
                commandLine = CommandLine.Parse(args);
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
            {
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine();
                Console.Error.WriteLine(CommandLine.Usage);
                return 1;
            }

            if (commandLine.Settings == null && commandLine.Tuning == null)
            {
                Console.WriteLine(CommandLine.Usage);
                return 0;
            }

            // Ctrl+C stops the duel soon and prints the result so far
            using CancellationTokenSource cancellation = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };

            // A tuning ends with the tuned options, and measured nothing if not one pair finished
            if (commandLine.Tuning != null)
            {
                SPSA spsa = new SPSATuning(commandLine.Tuning, Console.Out).Run(cancellation.Token);
                if (spsa.Updates == 0) Console.Error.WriteLine("Not one pair of games finished: nothing was tuned.");
                return spsa.Updates == 0 ? 2 : 0;
            }

            int verdict, counted;
            if (commandLine.Table)
            {
                GroupStatistics groups = new TableDuel(commandLine.Settings!, Console.Out).Run(cancellation.Token);
                (verdict, counted) = (groups.Verdict, groups.Groups);
            }
            else
            {
                PairStatistics pairs = new MirrorDuel(commandLine.Settings!, Console.Out).Run(cancellation.Token);
                (verdict, counted) = (pairs.Verdict, pairs.Pairs);
            }
            if (counted == 0) Console.Error.WriteLine("Not one pair or group of games counted: nothing was measured.");
            return ExitCode(verdict, counted);
        }

        /// <summary>
        /// 10 if H1 is accepted, 11 if H0 is accepted, 0 if the test stayed open, 2 if not one pair (table: group) of games
        /// counted, so the duel measured nothing (every game failed, or none was played)
        /// </summary>
        internal static int ExitCode(int verdict, int counted) => counted == 0 ? 2 : verdict switch { 1 => 10, -1 => 11, _ => 0 };
    }

    /// <summary>
    /// What the command line asks for: a duel's settings or a tuning's, neither for the help
    /// </summary>
    internal sealed record CommandLine(DuelSettings? Settings, bool Table = false, SPSASettings? Tuning = null)
    {
        public const string Usage = """
            Usage: Arena mirror --challenger AGENT --baseline AGENT [options]
                   Arena table --challenger AGENT --baseline AGENT [options]
                   Arena spsa --agent AGENT --tune OPTION=LOW..HIGH[:log] [--tune ...] [options]

            mirror: duel of two MCTS agents with two seats each: every map is played twice with the sides swapped. Stops when
            the SPRT on the map pairs decides, after --max-games or after --max-minutes. Exit code 10 if H1 is accepted (the
            challenger is stronger by about ELO1), 11 if H0 is accepted, 0 if the test is still open, 2 if not one pair of games
            counted (every game failed, or none was played).

            table: the challenger against three copies of the baseline with trades between players, every map four times with
            the challenger in each seat once; the SPRT tests its win rate 25% + ELO0 against 25% + ELO1 percentage points
            (default 0 3), on the share of each map's four games it won. Same stops and exit codes.

            spsa: tunes options of an agent's search by SPSA in mirror games against itself: each pair of games plays the
            options shifted along a random direction against them shifted the other way, on positions from 0 to 1 over each
            option's range, and moves them toward the side that scored. Its values of the tuned options are the start. Stops
            after --max-pairs or --max-minutes. The last line gives the mean of the second half of the updates as options
            (tuned options: ...). Exit code 0, or 2 if not one pair finished.
              --agent AGENT          The agent tuned
              --tune OPTION=LOW..HIGH[:log]  An option tuned (c, pt, f, su or p) in its range, scaled logarithmically with
                                     :log, once per option
              --shift C              SPSA's shift of the two sides on the positions (above 0, below 0.5; default 0.1)
              --step A               SPSA's step per pair, moving the positions by A / C times the pair's result from -1
                                     to 1 (default 0.0006)
              --max-pairs N          Most pairs (default 100000)
              --iterations (default 800), --parallel, --max-minutes, --name, --seed-base and --provider as in a duel (the
              maps and the directions come from the seed)

            An AGENT is NAME=command:COMMAND LINE (an Open Seat Agent process per game and seat, see Bridges/PROTOCOL.md)
            or NAME=MODEL.onnx=search:SETTINGS[=OPTION...]. SETTINGS names the search settings, required: default
            (exploration 1.414, prior temperature 1, first play reduction 0.1) or a settings file tuned for the net, which
            names the net's SHA-256 and is refused for another (e.g. search:aru1cjq2.search.json, found next to the Arena like
            a net; see TunedSearch); cX, ptX and fX below change them. The options: MaxN, Paranoid or Random (opponent model, default MaxN),
            cX (exploration constant, default 1.414), bN (leaves per batch; default with --iterations the largest power of
            two that leaves 100 tree updates per decision, 16 to 256, e.g. 16 at 800 and 32 at 5000; 256 with --seconds), fX (first play reduction, default 0.1), pX (placement weight, default 0), u (uniform priors instead of the policy head's), ptX (the priors at temperature X, softmax of the logits / X, default 1), itX (X times the
            duel's iterations or seconds per decision, default 1), fqX (plays the top of the improved policy at scale X instead
            of the most visited move), rm (a move's mean under PUCT from its resolved visits only; fqX and rm open-hand only),
            dN (hidden information:
            only its seat's view, searched as N determinizations), is (hidden information searched as one tree over the seat's
            information sets) and isfull (that search on the true position, an ablation); without dN or is the agent sees
            every hand. Ablations of the search: norm/nonorm (values scaled to the range seen in the tree or not; MCTS
            scales, ISMCTS not), ob (ISMCTS branches on outcomes its seat can't see), noreuse (MCTS and ISMCTS start on
            a new tree every decision), noleaf (MCTS evaluates one of a new leaf's moves instead of the leaf itself, the old
            search), searchforced (MCTS and PIMC search a decision with a single legal move instead of playing it at once,
            the old search) and gX (ISMCTS scales the statistics of the subtree it goes on with by X, above 0 and at most 1;
            default 1). Budget: suX (the initial placements search X times the budget of the other decisions, default 1).
            Trade offers, with free trade: nooffers (neither offers nor counteroffers), omX (mean gain needed,
            default 0.005), onN (at most N per turn, default 3), owN (judged over N worlds, default 8), oc2 (one or two cards a
            side instead of any trade up to three for three), o22 and o31 (with oc2: two for two, three for one and one for
            three too), opN (all judged in one world, the N best there in all; default 16, op0 all in all), nolearn (ISMCTS
            ignores the cards offers and answers show), pfX (partners expected to need X times its gain, default 0); answers:
            afX (accept only a gain of at least X times the offerer's, default 1, af0 any gain),
            amX (accept from a gain above X, default 0.002), noco (no counteroffers to offers turned down; co, the default);
            ldN (no answers, offers or counteroffers that trade with a player N victory points short of the win or closer,
            default 2). Search: tf (MCTS picks the move type first, then the move: PUCT over the types with their summed
            priors and visit-weighted means, then within the type; open-hand MaxN or Paranoid, not with gr or gi),
            grK (Gumbel root: at most K candidate moves at the root instead of PUCT there; open-hand MaxN with an iteration
            budget), gi (Gumbel MuZero's selection below the root instead of PUCT; open-hand MaxN).

              --challenger AGENT     The agent tested
              --baseline AGENT       The agent it is compared with
              --iterations N         MCTS iterations per decision (default 5000)
              --seconds S            Seconds per decision instead of iterations; games then run one at a time
              --parallel N           Games played at once with an iteration budget (default: 1024 leaves in flight per net
                                     file, 16 to 64 games per file, e.g. 64 in batches of 16 with one file, 128 with
                                     two); each side's leaf batches reach the net merged across them
              --max-games N          Most games (default 4000)
              --name NAME            Names the duel; the maps are drawn from a seed derived from it
              --seed-base N          First map seed instead (default 30000)
              --sprt ELO0 ELO1       Hypotheses of the SPRT (default 0 40)
              --alpha A              False positive rate of the SPRT (default 0.05)
              --beta B               False negative rate of the SPRT (default 0.05)
              --max-minutes M        Stop after M minutes even if the SPRT is open (default 120)
              --provider cpu|dml|cuda  Where the nets run (default: the GPU if available)
              --free-trade           Trades between players in a mirror duel too (on at a table unless --no-free-trade)
              --no-free-trade        No trades between players at a table (e.g. against Open Seat Agents that can't trade)
              --transpositions       Mirror duel: after every search of an open-hand MCTS agent, counts how often positions
                                     of the turn repeat in its tree; one line per side at the end (see TurnTranspositions)
              --help                 Show this help
            """;

        public static CommandLine Parse(string[] args)
        {
            if (args.Length == 0 || args.Any(a => a is "--help" or "-h"))
                return new CommandLine((DuelSettings?)null);
            if (args[0] == "spsa")
                return new CommandLine(null, Tuning: ParseTuning(args));
            if (args[0] is not ("mirror" or "table"))
                throw new ArgumentException($"Unknown mode \"{args[0]}\".");
            bool table = args[0] == "table";

            AgentSpec? challenger = null, baseline = null;
            string? name = null;
            int? seedBase = null;
            long iterations = 5000;
            double? seconds = null;
            var settings = new DuelSettings { Challenger = null!, Baseline = null! };
            bool sprt = false, noFreeTrade = false;

            for (int i = 1; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                int IntValue() => int.Parse(Value(), CultureInfo.InvariantCulture);
                // A number with a decimal point: NumberStyles.Float refuses a decimal comma, which would otherwise be read
                // as a thousands separator (0,05 as 5)
                double DoubleValue() => Value() is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    ? value : throw new ArgumentException($"\"{args[i]}\" is not a number (with a decimal point).");

                switch (args[i])
                {
                    case "--challenger": challenger = AgentSpec.Parse(Value(), requireSearch: true); break;
                    case "--baseline": baseline = AgentSpec.Parse(Value(), requireSearch: true); break;
                    case "--iterations": iterations = long.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--seconds": seconds = DoubleValue(); break;
                    case "--parallel": settings = settings with { Parallel = IntValue() }; break;
                    case "--max-games": settings = settings with { MaxGames = IntValue() }; break;
                    case "--name": name = Value(); break;
                    case "--seed-base": seedBase = IntValue(); break;
                    case "--sprt": settings = settings with { Elo0 = DoubleValue(), Elo1 = DoubleValue() }; sprt = true; break;
                    case "--free-trade": settings = settings with { FreeTrade = true }; break;
                    case "--no-free-trade": noFreeTrade = true; break;
                    case "--transpositions": settings = settings with { CountTranspositions = true }; break;
                    case "--alpha": settings = settings with { Alpha = DoubleValue() }; break;
                    case "--beta": settings = settings with { Beta = DoubleValue() }; break;
                    case "--max-minutes": settings = settings with { MaxDuration = TimeSpan.FromMinutes(DoubleValue()) }; break;
                    case "--provider": settings = settings with { Provider = ProviderOf(Value()) }; break;
                    default: throw new ArgumentException($"Unknown option \"{args[i]}\".");
                }
            }

            if (challenger == null || baseline == null)
                throw new ArgumentException("A duel needs --challenger and --baseline.");
            // A table has free trade unless --no-free-trade; without --sprt it tests a win rate of 25% against 28%
            if (table)
            {
                if (settings.CountTranspositions) throw new ArgumentException("--transpositions counts in a mirror duel only.");
                settings = settings with { FreeTrade = !noFreeTrade };
                if (!sprt) settings = settings with { Elo0 = 0, Elo1 = 3 };
            }
            if (challenger.Name == baseline.Name)
                throw new ArgumentException("The challenger and the baseline need different names.");
            if (settings.Elo1 <= settings.Elo0)
                throw new ArgumentException("--sprt needs ELO0 < ELO1.");
            if (settings.MaxGames < 2 || settings.Parallel < 1)
                throw new ArgumentException("--max-games needs at least 2 and --parallel at least 1.");

            return new CommandLine(settings with
            {
                Challenger = challenger,
                Baseline = baseline,
                Iterations = seconds == null ? iterations : 0,
                Seconds = seconds ?? settings.Seconds,
                SeedBase = seedBase ?? (name == null ? settings.SeedBase : SeedOf(name)),
            }, table);
        }

        private static InferenceProvider ProviderOf(string name) => name switch
        {
            "cpu" => InferenceProvider.CPU,
            "dml" => InferenceProvider.DirectML,
            "cuda" => InferenceProvider.CUDA,
            _ => throw new ArgumentException($"Unknown provider \"{name}\" (cpu, dml or cuda)."),
        };

        /// <summary>
        /// The settings of an SPSA tuning (Arena spsa), with the start, shift and step checked here, before any net is loaded
        /// </summary>
        private static SPSASettings ParseTuning(string[] args)
        {
            AgentSpec? agent = null;
            List<TunedParameter> tuned = [];
            string? name = null;
            int? seedBase = null;
            var settings = new SPSASettings { Agent = null!, Parameters = [] };

            for (int i = 1; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                int IntValue() => int.Parse(Value(), CultureInfo.InvariantCulture);
                double DoubleValue() => Value() is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    ? value : throw new ArgumentException($"\"{args[i]}\" is not a number (with a decimal point).");

                switch (args[i])
                {
                    case "--agent": agent = AgentSpec.Parse(Value(), requireSearch: true); break;
                    case "--tune": tuned.Add(TunedParameter.Parse(Value())); break;
                    case "--iterations": settings = settings with { Iterations = long.Parse(Value(), CultureInfo.InvariantCulture) }; break;
                    case "--parallel": settings = settings with { Parallel = IntValue() }; break;
                    case "--max-pairs": settings = settings with { MaxPairs = IntValue() }; break;
                    case "--max-minutes": settings = settings with { MaxDuration = TimeSpan.FromMinutes(DoubleValue()) }; break;
                    case "--shift": settings = settings with { Shift = DoubleValue() }; break;
                    case "--step": settings = settings with { Step = DoubleValue() }; break;
                    case "--name": name = Value(); break;
                    case "--seed-base": seedBase = IntValue(); break;
                    case "--provider": settings = settings with { Provider = ProviderOf(Value()) }; break;
                    default: throw new ArgumentException($"Unknown option \"{args[i]}\" for spsa.");
                }
            }

            if (agent == null) throw new ArgumentException("A tuning needs --agent.");
            if (agent.IsOpenSeatAgent) throw new ArgumentException("A tuning needs an MCTS agent with a net, not an Open Seat Agent.");
            if (tuned.Count == 0) throw new ArgumentException("A tuning needs at least one --tune.");
            if (tuned.Select(parameter => parameter.Option).Distinct().Count() != tuned.Count)
                throw new ArgumentException("Each option can be tuned only once.");
            if (settings.Iterations <= 0) throw new ArgumentException("A tuning needs --iterations above 0.");
            if (settings.MaxPairs < 1 || settings.Parallel < 1)
                throw new ArgumentException("--max-pairs and --parallel need at least 1.");

            settings = settings with { Agent = agent, Parameters = tuned, SeedBase = seedBase ?? (name == null ? settings.SeedBase : SeedOf(name)) };
            // The start inside the ranges, the shift and the step as SPSA takes them
            _ = new SPSA(tuned, SPSATuning.StartOf(agent, tuned), settings.Shift, settings.Step, settings.SeedBase);
            return settings;
        }

        /// <summary>
        /// A map seed from 100,000 on derived from the duel's name (FNV-1a), the same on every run and platform, so duels
        /// with different names draw different maps
        /// </summary>
        public static int SeedOf(string name)
        {
            uint hash = 2166136261;
            foreach (char c in name)
                hash = (hash ^ c) * 16777619;
            return 100_000 + (int)(hash % 1_000_000_000);
        }
    }
}
