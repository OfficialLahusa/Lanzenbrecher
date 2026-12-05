using Agents.Inference;
using Arena;
using System.Collections.Concurrent;
using System.Globalization;

namespace Tests
{
    /// <summary>
    /// SPSA tuning of search options in the Arena: the scaling of a tuned option onto positions from 0 to 1, the directions
    /// and steps of the core, the runner's pairs (both games with the same two sides, seats swapped, the winner credited to
    /// its side) with a stand-in for the games, a short run of real games on a tiny net and the command line
    /// </summary>
    public class SPSATests
    {
        private static string PolicyModelPath => TestUtil.FixturePath("ValueNet", "policy_tiny.onnx");

        private static readonly TunedParameter Exploration = new("c", 0.7, 2.8, Log: true);
        private static readonly TunedParameter Temperature = new("pt", 0.7, 2.8, Log: true);
        private static readonly TunedParameter FirstPlay = new("f", 0, 0.3, Log: false);

        [Fact]
        public void ATunedOptionMapsPositionsOntoItsRangeAndBack()
        {
            // Logarithmic: the middle is the geometric mean
            Assert.Equal(0.7, Exploration.ValueAt(0), 12);
            Assert.Equal(1.4, Exploration.ValueAt(0.5), 12);
            Assert.Equal(2.8, Exploration.ValueAt(1), 12);
            Assert.Equal(Math.Log(1.414 / 0.7) / Math.Log(4), Exploration.PositionOf(1.414), 12);
            // Linear
            Assert.Equal(0.1, FirstPlay.ValueAt(1 / 3.0), 12);
            Assert.Equal(1 / 3.0, FirstPlay.PositionOf(0.1), 12);
            Assert.Equal(0.15, FirstPlay.ValueAt(0.5), 12);
            // Back and forth
            foreach (double position in new[] { 0, 0.13, 0.5, 0.77, 1 })
            {
                Assert.Equal(position, Exploration.PositionOf(Exploration.ValueAt(position)), 12);
                Assert.Equal(position, FirstPlay.PositionOf(FirstPlay.ValueAt(position)), 12);
            }
        }

        [Fact]
        public void ATunedOptionIsReadFromItsText()
        {
            Assert.Equal(new TunedParameter("c", 0.7, 2.8, true), TunedParameter.Parse("c=0.7..2.8:log"));
            Assert.Equal(new TunedParameter("f", 0, 0.3, false), TunedParameter.Parse("f=0..0.3"));
            Assert.Equal(new TunedParameter("pt", 0.5, 2, true), TunedParameter.Parse("pt=0.5..2:log"));
            Assert.Equal(new TunedParameter("su", 1, 16, true), TunedParameter.Parse("su=1..16:log"));
            // Options that change the batches or the net, or none at all, aren't tuned
            foreach (string bad in new[] { "b=8..64", "it=1..2", "x=0..1", "c=2.8..0.7", "c=1..1", "pt=0..2:log", "c=0.7-2.8", "c=0.7..2.8:lin", "c=..2", "c" })
                Assert.Throws<ArgumentException>(() => TunedParameter.Parse(bad));
        }

        [Fact]
        public void ASideIsTheAgentWithTheTunedOptionsAtTheirValues()
        {
            AgentSpec agent = AgentSpec.Parse("A=a.onnx=b16=c1.0=Paranoid");
            AgentSpec side = SPSATuning.Side(agent, "A+", [Exploration, Temperature, FirstPlay], [0.5, 1, 1 / 3.0]);
            Assert.Equal("A+", side.Name);
            Assert.Equal(1.4, side.Exploration, 12);
            Assert.Equal(2.8, side.PriorTemperature, 12);
            Assert.Equal(0.1, side.FirstPlayReduction, 12);
            // The rest of the agent stays
            Assert.Equal((16, Agents.MCTS.OpponentModel.Paranoid, "a.onnx"), (side.LeavesPerBatch, side.OpponentModel, side.ModelPath));
            // The start is where the agent's own values lie
            Assert.Equal(new[] { Exploration.PositionOf(1.0), Temperature.PositionOf(1), FirstPlay.PositionOf(0.1) },
                SPSATuning.StartOf(agent, [Exploration, Temperature, FirstPlay]));
            Assert.Equal(1.0, Exploration.ValueIn(agent));
            Assert.Equal(0.1, FirstPlay.ValueIn(agent));
            // An agent whose value lies outside the range can't start
            Assert.Throws<ArgumentException>(() => SPSATuning.StartOf(AgentSpec.Parse("A=a.onnx=c3"), [Exploration]));
        }

        [Fact]
        public void APairsDirectionComesFromTheSeedAndThePairAlone()
        {
            SPSA first = new([Exploration, Temperature, FirstPlay], [0.5, 0.5, 0.5], 0.1, 0.001, seed: 7);
            SPSA again = new([Exploration, Temperature, FirstPlay], [0.3, 0.6, 0.4], 0.1, 0.001, seed: 7);
            SPSA other = new([Exploration, Temperature, FirstPlay], [0.5, 0.5, 0.5], 0.1, 0.001, seed: 8);
            // The same in any order, whatever the position
            for (int pair = 99; pair >= 0; pair--)
                Assert.Equal(first.Direction(pair), again.Direction(pair));
            Assert.Contains(Enumerable.Range(0, 100), pair => !first.Direction(pair).SequenceEqual(other.Direction(pair)));

            int[][] directions = Enumerable.Range(0, 2000).Select(first.Direction).ToArray();
            Assert.All(directions, direction => Assert.All(direction, sign => Assert.True(sign is 1 or -1)));
            // Each option goes up about as often as down, independently of the others
            for (int i = 0; i < 3; i++)
                Assert.InRange(directions.Count(d => d[i] == 1), 880, 1120);
            for (int i = 0; i < 3; i++)
                for (int j = i + 1; j < 3; j++)
                    Assert.InRange(directions.Count(d => d[i] == d[j]), 880, 1120);
        }

        [Fact]
        public void TheSidesAreThePositionShiftedAlongTheDirectionAndAgainstIt()
        {
            SPSA spsa = new([Exploration, Temperature, FirstPlay], [0.5, 0.3, 0.4], 0.1, 0.001, seed: 1);
            (double[] plus, double[] minus) = spsa.Sides([1, -1, 1]);
            Assert.Equal(new[] { 0.6, 0.2, 0.5 }, plus.Select(x => Math.Round(x, 12)));
            Assert.Equal(new[] { 0.4, 0.4, 0.3 }, minus.Select(x => Math.Round(x, 12)));
        }

        [Fact]
        public void APairMovesThePositionTowardTheSideThatScored()
        {
            // Step over shift: 0.02 per decided pair
            SPSA Fresh() => new([Exploration, Temperature, FirstPlay], [0.5, 0.5, 0.5], 0.1, 0.002, seed: 1);
            int[] direction = [1, -1, 1];
            SPSA won = Fresh(), lost = Fresh(), split = Fresh(), most = Fresh();
            won.Update(direction, 1);
            lost.Update(direction, 0);
            split.Update(direction, 0.5);
            most.Update(direction, 0.75);
            Assert.Equal(new[] { 0.52, 0.48, 0.52 }, won.Position.Select(x => Math.Round(x, 12)));
            Assert.Equal(new[] { 0.48, 0.52, 0.48 }, lost.Position.Select(x => Math.Round(x, 12)));
            Assert.Equal(new[] { 0.5, 0.5, 0.5 }, split.Position.Select(x => Math.Round(x, 12)));
            Assert.Equal(new[] { 0.51, 0.49, 0.51 }, most.Position.Select(x => Math.Round(x, 12)));
            Assert.Equal((1, 1), (won.Updates, split.Updates));
        }

        [Fact]
        public void ThePositionStaysWhereBothSidesFitInTheRange()
        {
            // Step over shift 1: one pair would carry it far outside
            SPSA spsa = new([Exploration, FirstPlay], [0.95, 0.02], 0.1, 0.1, seed: 1);
            Assert.Equal(new[] { 0.9, 0.1 }, spsa.Position.Select(x => Math.Round(x, 12)));
            spsa.Update([1, -1], 1);
            Assert.Equal(new[] { 0.9, 0.1 }, spsa.Position.Select(x => Math.Round(x, 12)));
            (double[] plus, double[] minus) = spsa.Sides([1, -1]);
            Assert.All(plus.Concat(minus), x => Assert.InRange(x, 0, 1));
            // A lost pair carries it a whole unit the other way: to the other bounds
            spsa.Update([1, -1], 0);
            Assert.Equal(new[] { 0.1, 0.9 }, spsa.Position.Select(x => Math.Round(x, 12)));

            Assert.Throws<ArgumentException>(() => new SPSA([Exploration], [1.2], 0.1, 0.001, seed: 1));
            Assert.Throws<ArgumentException>(() => new SPSA([Exploration], [0.5], 0.5, 0.001, seed: 1));
            Assert.Throws<ArgumentException>(() => new SPSA([Exploration], [0.5], 0.1, 0, seed: 1));
            Assert.Throws<ArgumentException>(() => new SPSA([Exploration, FirstPlay], [0.5], 0.1, 0.001, seed: 1));
        }

        [Fact]
        public void TheResultIsTheMeanOfThePositionsAfterTheSecondHalfOfTheUpdates()
        {
            SPSA spsa = new([Exploration], [0.5], 0.1, 0.002, seed: 1);
            // Before any update, the start
            Assert.Equal(0.5, spsa.MeanOfSecondHalf()[0], 12);
            spsa.Update([1], 1);
            Assert.Equal(0.52, spsa.MeanOfSecondHalf()[0], 12);
            spsa.Update([1], 1);
            spsa.Update([1], 1);
            // Three updates: the last two (0.54, 0.56)
            Assert.Equal(0.55, spsa.MeanOfSecondHalf()[0], 12);
            spsa.Update([1], 1);
            // Four: the last two (0.56, 0.58)
            Assert.Equal(0.57, spsa.MeanOfSecondHalf()[0], 12);
            Assert.Equal((3, 4), spsa.SecondHalf);
        }

        [Fact]
        public void SPSAFindsTheBestPositionOfANoisySurface()
        {
            // Strength as a parabola around a best position per option (Elo, the curvature of c_puct and FPU in the
            // duels so far), pairs drawn as in the mirror duels: 62 % split, the rest decided by the Elo difference
            double[] best = [0.3, 0.65, 0.45];
            double[] curvature = [150, 150, 150];
            double Elo(double[] position) => -Enumerable.Range(0, 3).Sum(i => curvature[i] * (position[i] - best[i]) * (position[i] - best[i]));
            var random = new Random(3);
            SPSA spsa = new([Exploration, Temperature, FirstPlay], [0.5, 0.35, 0.6], 0.1, 0.0006, seed: 11);
            for (int pair = 0; pair < 40000; pair++)
            {
                int[] direction = spsa.Direction(pair);
                (double[] plus, double[] minus) = spsa.Sides(direction);
                double edge = Math.Clamp(0.001439 * (Elo(plus) - Elo(minus)), -0.19, 0.19);
                double draw = random.NextDouble();
                spsa.Update(direction, draw < 0.19 + edge ? 1 : draw < 0.38 ? 0 : 0.5);
            }
            double[] mean = spsa.MeanOfSecondHalf();
            for (int i = 0; i < 3; i++)
                Assert.InRange(mean[i], best[i] - 0.08, best[i] + 0.08);
        }

        /// <summary>
        /// The games a stand-in plays: each game's seats as the runner made them
        /// </summary>
        private sealed class StandIn(Func<int, AgentSpec[], string?> winner)
        {
            public readonly ConcurrentDictionary<int, AgentSpec[]> Seats = new();

            public string? Play(int game, AgentSpec[] seats, CancellationToken cancellation, out string details)
            {
                Seats[game] = seats;
                details = "stand-in";
                return winner(game, seats);
            }
        }

        private static SPSASettings Settings(int pairs, int parallel, params TunedParameter[] tuned) => new()
        {
            Agent = AgentSpec.Parse("A=a.onnx=b16"),
            Parameters = tuned,
            Iterations = 800,
            MaxPairs = pairs,
            Parallel = parallel,
            Shift = 0.1,
            Step = 0.001,
            SeedBase = 5,
            Provider = InferenceProvider.CPU,
        };

        [Fact]
        public void BothGamesOfAPairHaveTheSameSidesWithTheSeatsSwapped()
        {
            // The side with the smaller exploration constant wins
            var standIn = new StandIn((game, seats) => seats.MinBy(seat => seat.Exploration)!.Name);
            var log = new StringWriter();
            SPSA spsa = new SPSATuning(Settings(40, 4, Exploration, Temperature), log, standIn.Play).Run();

            Assert.Equal(80, standIn.Seats.Count);
            Assert.Equal(40, spsa.Updates);
            for (int pair = 0; pair < 40; pair++)
            {
                AgentSpec[] even = standIn.Seats[2 * pair], odd = standIn.Seats[2 * pair + 1];
                Assert.Equal(new[] { "A+", "A-", "A+", "A-" }, even.Select(seat => seat.Name));
                Assert.Equal(new[] { "A-", "A+", "A-", "A+" }, odd.Select(seat => seat.Name));
                Assert.Equal(even[0], odd[1]);
                Assert.Equal(even[1], odd[0]);
                // Two shifts apart on every option, the plus side along the pair's direction
                int[] direction = spsa.Direction(pair);
                Assert.Equal(0.2 * direction[0], Exploration.PositionOf(even[0].Exploration) - Exploration.PositionOf(even[1].Exploration), 9);
                Assert.Equal(0.2 * direction[1], Temperature.PositionOf(even[0].PriorTemperature) - Temperature.PositionOf(even[1].PriorTemperature), 9);
            }
            // Every pair went to the side with the smaller constant, so each moved the position down by step over shift
            Assert.Equal(Exploration.PositionOf(1.414) - 40 * 0.01, spsa.Position[0], 9);
        }

        [Fact]
        public void BothGamesOfAPairStartOnTheSameMapWithTheSameDice()
        {
            var tuning = new SPSATuning(Settings(2, 1, Exploration), new StringWriter());
            Assert.Equal(tuning.NewGame(0), tuning.NewGame(1));
            Assert.Equal(tuning.NewGame(2), tuning.NewGame(3));
            // Another pair, another map
            Assert.NotEqual(tuning.NewGame(1), tuning.NewGame(2));
            // The dice and cards drawn after the start are the pair's too
            tuning.NewGame(2);
            int[] first = Enumerable.Range(0, 20).Select(_ => Common.Utils.Random.NextDie()).ToArray();
            tuning.NewGame(3);
            Assert.Equal(first, Enumerable.Range(0, 20).Select(_ => Common.Utils.Random.NextDie()));
        }

        [Fact]
        public void AGameWithoutAWinnerCountsHalfForEachSide()
        {
            // The plus side wins the first game, the second ends without a winner: three quarters of the pair
            var standIn = new StandIn((game, seats) => game % 2 == 0 ? "A+" : null);
            SPSA spsa = new SPSATuning(Settings(1, 1, Exploration), new StringWriter(), standIn.Play).Run();
            Assert.Equal(Exploration.PositionOf(1.414) + 0.5 * 0.01 * spsa.Direction(0)[0], spsa.Position[0], 9);
        }

        [Fact]
        public void TheLogEndsWithTheTunedOptions()
        {
            var standIn = new StandIn((game, seats) => seats.MinBy(seat => seat.PriorTemperature)!.Name);
            var log = new StringWriter();
            SPSA spsa = new SPSATuning(Settings(20, 2, Exploration, Temperature), log, standIn.Play).Run();
            string[] lines = log.ToString().TrimEnd().Split('\n').Select(line => line.TrimEnd()).ToArray();
            double[] mean = spsa.MeanOfSecondHalf();
            string options = $"c{Exploration.ValueAt(mean[0]).ToString("0.#####", CultureInfo.InvariantCulture)}"
                + $"=pt{Temperature.ValueAt(mean[1]).ToString("0.#####", CultureInfo.InvariantCulture)}";
            Assert.EndsWith($"tuned options: {options}", lines[^1]);
            Assert.Contains(lines, line => line.Contains("all pairs played: 40 games, 20 pairs | now c "));
            Assert.Equal(20, lines.Count(line => line.Contains(" pair ") && line.Contains(" update ")));
            Assert.Equal(40, lines.Count(line => line.Contains(" game ")));
        }

        [Fact]
        public void AShortRunPlaysRealGames()
        {
            SPSASettings settings = new()
            {
                Agent = AgentSpec.Parse($"A={PolicyModelPath}=b8"),
                Parameters = [Exploration, FirstPlay],
                Iterations = 16,
                MaxPairs = 1,
                Parallel = 2,
                SeedBase = 77,
                Provider = InferenceProvider.CPU,
            };
            var log = new StringWriter();
            SPSA spsa = new SPSATuning(settings, log).Run();
            Assert.Equal(1, spsa.Updates);
            Assert.Contains("tuned options: c", log.ToString());
            Assert.Matches(@"game [12] \(\d done\): seats [+-] [+-] [+-] [+-], winner (A\+|A-|none), VP \d+/\d+/\d+/\d+, \d+ rounds", log.ToString());
        }

        [Fact]
        public void TheCommandLineAsksForATuning()
        {
            SPSASettings tuning = CommandLine.Parse(["spsa", "--agent", "A=a.onnx=search:default=c1.0", "--tune", "c=0.7..2.8:log", "--tune", "f=0..0.3",
                "--iterations", "800", "--max-pairs", "100", "--max-minutes", "30", "--shift", "0.08", "--step", "0.0005", "--parallel", "8", "--name", "night"]).Tuning!;
            Assert.Equal(("A", 1.0), (tuning.Agent.Name, tuning.Agent.Exploration));
            Assert.Equal(new[] { Exploration, FirstPlay }, tuning.Parameters);
            Assert.Equal((800L, 100, 30.0, 0.08, 0.0005, (int?)8, CommandLine.SeedOf("night")),
                (tuning.Iterations, tuning.MaxPairs, tuning.MaxDuration.TotalMinutes, tuning.Shift, tuning.Step, tuning.Parallel, tuning.SeedBase));
            Assert.Null(CommandLine.Parse(["spsa", "--agent", "A=a.onnx=search:default", "--tune", "c=0.7..2.8:log"]).Settings);

            // A tuning needs an agent and an option, each option once, a start inside the range and an iteration budget
            foreach (string[] bad in new[]
            {
                new[] { "spsa", "--tune", "c=0.7..2.8:log" },
                ["spsa", "--agent", "A=a.onnx=search:default"],
                ["spsa", "--agent", "A=a.onnx=search:default", "--tune", "c=0.7..2.8:log", "--tune", "c=1..2"],
                ["spsa", "--agent", "A=a.onnx=search:default=c3", "--tune", "c=0.7..2.8:log"],
                ["spsa", "--agent", "A=a.onnx=search:default", "--tune", "c=0.7..2.8:log", "--seconds", "1"],
                ["spsa", "--agent", "A=a.onnx=search:default", "--tune", "c=0.7..2.8:log", "--shift", "0.6"],
                ["spsa", "--agent", "A=command:python bot.py", "--tune", "c=0.7..2.8:log"],
            })
                Assert.Throws<ArgumentException>(() => CommandLine.Parse(bad));
        }
    }
}
