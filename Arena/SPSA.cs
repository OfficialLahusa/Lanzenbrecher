using System.Globalization;

namespace Arena
{
    /// <summary>
    /// A search option SPSA tunes (see SPSA): its option in an agent's spec (see AgentSpec), the range it is tuned in and
    /// whether the range is scaled logarithmically. SPSA moves positions from 0 to 1, which map onto the range evenly (or
    /// evenly in the logarithm). Only options that change neither the batches nor the net can be tuned, so all sides of a
    /// tuning share one net: c (exploration), pt (prior temperature), f (first play reduction), su (setup budget factor) and
    /// p (placement weight)
    /// </summary>
    internal sealed record TunedParameter(string Option, double Low, double High, bool Log)
    {
        // How each tunable option is read from and written to an agent's spec, and whether its value must be above 0
        private sealed record Field(Func<AgentSpec, double> Get, Func<AgentSpec, double, AgentSpec> Set, bool Positive);

        private static readonly Dictionary<string, Field> Tunable = new()
        {
            ["c"] = new(spec => spec.Exploration, (spec, value) => spec with { Exploration = value }, false),
            ["pt"] = new(spec => spec.PriorTemperature, (spec, value) => spec with { PriorTemperature = value }, true),
            ["f"] = new(spec => spec.FirstPlayReduction, (spec, value) => spec with { FirstPlayReduction = value }, false),
            ["su"] = new(spec => spec.SetupBudget, (spec, value) => spec with { SetupBudget = value }, true),
            ["p"] = new(spec => spec.PlacementWeight, (spec, value) => spec with { PlacementWeight = value }, false),
        };

        /// <summary>
        /// The option's value at a position from 0 (Low) to 1 (High)
        /// </summary>
        public double ValueAt(double position) => Log ? Low * Math.Pow(High / Low, position) : Low + (High - Low) * position;

        /// <summary>
        /// The position of a value (outside 0 to 1 if the value lies outside the range)
        /// </summary>
        public double PositionOf(double value) => Log ? Math.Log(value / Low) / Math.Log(High / Low) : (value - Low) / (High - Low);

        /// <summary>
        /// The option's value in an agent's spec
        /// </summary>
        public double ValueIn(AgentSpec spec) => Tunable[Option].Get(spec);

        /// <summary>
        /// The agent's spec with the option set to a value
        /// </summary>
        public AgentSpec Apply(AgentSpec spec, double value) => Tunable[Option].Set(spec, value);

        /// <summary>
        /// The option with a value as written in an agent's spec, e.g. c1.414 (rounded to five decimals)
        /// </summary>
        public string OptionAt(double value) => Option + value.ToString("0.#####", CultureInfo.InvariantCulture);

        /// <summary>
        /// Reads OPTION=LOW..HIGH, with :log appended for a logarithmic range, e.g. c=0.7..2.8:log or f=0..0.3
        /// </summary>
        public static TunedParameter Parse(string text)
        {
            int equals = text.IndexOf('=');
            string range = equals > 0 ? text[(equals + 1)..] : "";
            bool log = range.EndsWith(":log", StringComparison.Ordinal);
            if (log) range = range[..^4];
            string[] bounds = range.Split("..");
            if (equals <= 0 || bounds.Length != 2
                || !double.TryParse(bounds[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double low) || !double.IsFinite(low)
                || !double.TryParse(bounds[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double high) || !double.IsFinite(high))
                throw new ArgumentException($"The tuned option \"{text}\" is not OPTION=LOW..HIGH[:log].");
            string option = text[..equals];
            if (!Tunable.TryGetValue(option, out Field? field))
                throw new ArgumentException($"The option \"{option}\" can't be tuned (c, pt, f, su or p).");
            if (!(low < high))
                throw new ArgumentException($"The range of \"{text}\" needs LOW below HIGH.");
            // A logarithmic range, or an option whose values must be above 0, needs a lower bound above 0
            if ((log || field.Positive) && !(low > 0))
                throw new ArgumentException($"The range of \"{text}\" needs LOW above 0.");
            return new TunedParameter(option, low, high, log);
        }

        public override string ToString() =>
            FormattableString.Invariant($"{Option} from {Low} to {High}{(Log ? " (log)" : "")}");
    }

    /// <summary>
    /// SPSA (simultaneous perturbation stochastic approximation, Spall 1992), as Fishtest tunes chess engines with game
    /// pairs: each pair plays the position shifted by Shift along a random direction (+1 or -1 per option) against the
    /// position shifted the other way, and the pair's result moves the position by Step / Shift along the direction, toward
    /// the side that scored (a split moves nothing). Positions lie from 0 to 1 (see TunedParameter) and are kept within
    /// Shift and 1 - Shift, so both sides stay inside the ranges. The result is the mean of the positions after the second
    /// half of the updates, which averages out much of the noise of single pairs. Not thread-safe: callers lock.
    /// </summary>
    internal sealed class SPSA
    {
        private readonly double[] _position;
        private readonly List<double[]> _after = [];
        private readonly ulong _seed;

        public IReadOnlyList<TunedParameter> Parameters { get; }
        public double Shift { get; }
        public double Step { get; }

        /// <summary>
        /// The position at the start, within Shift and 1 - Shift
        /// </summary>
        public double[] Start { get; }

        public SPSA(IReadOnlyList<TunedParameter> parameters, IReadOnlyList<double> start, double shift, double step, int seed)
        {
            if (parameters.Count is 0 or > 64) throw new ArgumentException("SPSA tunes 1 to 64 options.");
            if (start.Count != parameters.Count) throw new ArgumentException("The start needs a position for every option.");
            if (!(shift > 0 && shift < 0.5)) throw new ArgumentException($"The shift {shift.ToString(CultureInfo.InvariantCulture)} is not above 0 and below 0.5.");
            if (!(step > 0) || !double.IsFinite(step)) throw new ArgumentException($"The step {step.ToString(CultureInfo.InvariantCulture)} is not above 0.");
            for (int i = 0; i < start.Count; i++)
                if (!(start[i] >= 0 && start[i] <= 1))
                    throw new ArgumentException($"The start of {parameters[i].Option} lies outside its range {parameters[i]}.");
            Parameters = parameters;
            Shift = shift;
            Step = step;
            _seed = (uint)seed;
            // Both sides of the first pair inside the ranges
            _position = start.Select(x => Math.Clamp(x, shift, 1 - shift)).ToArray();
            Start = Position;
        }

        /// <summary>
        /// The position now (a copy)
        /// </summary>
        public double[] Position => (double[])_position.Clone();

        public int Updates => _after.Count;

        /// <summary>
        /// The updates the result averages over (counted from 1): the second half, the later one if their number is odd
        /// </summary>
        public (int From, int To) SecondHalf => (_after.Count / 2 + 1, _after.Count);

        /// <summary>
        /// The direction of a pair: +1 or -1 for each option, from the seed and the pair alone (SplitMix64, one bit per
        /// option), the same in every run and in any order
        /// </summary>
        public int[] Direction(int pair)
        {
            ulong bits = Mix((_seed << 32) | (uint)pair);
            return Enumerable.Range(0, Parameters.Count).Select(i => ((bits >> i) & 1) == 1 ? 1 : -1).ToArray();
        }

        private static ulong Mix(ulong x)
        {
            x += 0x9E3779B97F4A7C15;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
            return x ^ (x >> 31);
        }

        /// <summary>
        /// The positions the two sides of a pair play: the position now shifted by Shift along the direction (plus) and
        /// against it (minus)
        /// </summary>
        public (double[] Plus, double[] Minus) Sides(int[] direction)
        {
            var plus = new double[_position.Length];
            var minus = new double[_position.Length];
            for (int i = 0; i < _position.Length; i++)
            {
                plus[i] = _position[i] + Shift * direction[i];
                minus[i] = _position[i] - Shift * direction[i];
            }
            return (plus, minus);
        }

        /// <summary>
        /// Moves the position after a pair whose plus side scored plusScore of it (1 both games won, 0.5 a split, 0 both
        /// lost): by Step / Shift times the result from -1 to 1 along the direction, kept within Shift and 1 - Shift
        /// </summary>
        public void Update(int[] direction, double plusScore)
        {
            // From -1 (the minus side won both games) to 1 (the plus side did)
            double result = 2 * plusScore - 1;
            for (int i = 0; i < _position.Length; i++)
                _position[i] = Math.Clamp(_position[i] + Step / Shift * result * direction[i], Shift, 1 - Shift);
            _after.Add(Position);
        }

        /// <summary>
        /// The result: the mean of the positions after the updates of the second half (see SecondHalf), the start before
        /// any update
        /// </summary>
        public double[] MeanOfSecondHalf()
        {
            if (_after.Count == 0) return Position;
            int from = _after.Count / 2;
            return Enumerable.Range(0, _position.Length).Select(i => _after.Skip(from).Average(after => after[i])).ToArray();
        }
    }
}
