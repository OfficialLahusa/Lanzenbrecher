using Agents.Inference;
using Agents.MCTS;
using Agents.OpenSeat;
using Arena;
using Common;
using OpenSeat;
using Simulation;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The search settings a call names (TunedSearch): "default" or a settings file tuned for one net, which names that net's
    /// SHA-256 and is refused for any other. Every place an agent searches for Lanzenbrecher names its choice: Agents.csproj
    /// for the seats of the client and the server, --search for the Open Seat Agent, search: in the Arena's agents.
    /// </summary>
    public class TunedSearchTests
    {
        // SHA-256 of state_value_net-aru1cjq2.onnx (StateValueNetModelSha256 in Agents.csproj)
        private const string Aru1cjq2 = "798e8bce4cfb7ea4cb140be2bff5c41ea6a425b8dd7a179eb2184ea79ed67207";

        // SHA-256 of a file holding "abc"
        private const string Abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        private static readonly TunedSearch Aru1cjq2Tuned = new(0.86209, 2.06849, 0.14784);

        // A net's settings as the agent searches with them
        private static TunedSearch SettingsOf(MCTSAgent agent) => new(agent.ExplorationParameter, agent.PriorTemperature, agent.FirstPlayReduction);

        private static string TinyNetPath => TestUtil.FixturePath("ValueNet", "plain_tiny.onnx");

        private static StateValueNet TinyNet() => new(TinyNetPath, provider: InferenceProvider.CPU);

        /// <summary>
        /// Files of a test in a folder of its own in the temp folder, deleted with it
        /// </summary>
        private sealed class TempFolder : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tunedsearch-{Guid.NewGuid():N}");

            public TempFolder() => Directory.CreateDirectory(Path);

            public string File(string name, string content)
            {
                string path = System.IO.Path.Combine(Path, name);
                System.IO.File.WriteAllText(path, content);
                return path;
            }

            // A net file holding "abc" (only its hash counts where nothing loads it)
            public string AbcNet() => File("abc.onnx", "abc");

            // A settings file with the given fields, written as JSON
            public string Settings(string name, JsonObject fields) => File(name, fields.ToJsonString());

            public void Dispose() => Directory.Delete(Path, true);
        }

        // The fields of a complete settings file
        private static JsonObject Fields(string netSHA256, double exploration = 0.9, double priorTemperature = 1.7, double firstPlayReduction = 0.2) => new()
        {
            ["net"] = "abc.onnx",
            ["net_sha256"] = netSHA256,
            ["exploration"] = exploration,
            ["prior_temperature"] = priorTemperature,
            ["first_play_reduction"] = firstPlayReduction,
            ["tuned"] = "by hand, for a test",
        };

        [Fact]
        public void TheDefaultChoiceIsTheAgentsOwnDefaults()
        {
            // The defaults are the ones a new agent searches with, so "default" plays as an agent made without settings
            MCTSAgent agent = new(0, TestUtil.NewGame(), valueNet: TinyNet());
            Assert.Equal(TunedSearch.Defaults, SettingsOf(agent));
            Assert.Equal(new TunedSearch(1.414, 1, 0.1), TunedSearch.Defaults);
            // For any net, even one that isn't there (nothing of it is read)
            Assert.Equal(TunedSearch.Defaults, TunedSearch.Choose("default", TinyNetPath));
            Assert.Equal(TunedSearch.Defaults, TunedSearch.Choose("default", "no-such-net.onnx"));
            // Written as the Arena's options, which play the same agent there
            Assert.Equal("c1.414=pt1=f0.1", TunedSearch.Defaults.ToString());
            Assert.Equal("c0.86209=pt2.06849=f0.14784", Aru1cjq2Tuned.ToString());
        }

        [Fact]
        public void AFilesHashIsItsSHA256()
        {
            using TempFolder folder = new();
            Assert.Equal(Abc, TunedSearch.SHA256Of(folder.AbcNet()));
        }

        [Fact]
        public void ASettingsFileGivesItsSettingsForTheNetItNames()
        {
            using TempFolder folder = new();
            string net = folder.AbcNet();
            string settings = folder.Settings("abc.search.json", Fields(Abc, 0.9, 1.7, 0.2));
            Assert.Equal(new TunedSearch(0.9, 1.7, 0.2), TunedSearch.Choose(settings, net));
            // Upper-case hex as MSBuild's GetFileHash writes it
            string upper = folder.Settings("upper.search.json", Fields(Abc.ToUpperInvariant(), 0.95, 1.2, 0.05));
            Assert.Equal(new TunedSearch(0.95, 1.2, 0.05), TunedSearch.Choose(upper, net));
            // The same net under another name gets them too: the net is known by its content
            string renamed = folder.File("renamed.onnx", "abc");
            Assert.Equal(new TunedSearch(0.9, 1.7, 0.2), TunedSearch.Choose(settings, renamed));
        }

        [Fact]
        public void ASettingsFileIsRefusedForAnotherNet()
        {
            using TempFolder folder = new();
            string other = folder.File("other.onnx", "abd");
            string settings = folder.Settings("abc.search.json", Fields(Abc));
            ArgumentException refused = Assert.Throws<ArgumentException>(() => TunedSearch.Choose(settings, other));
            // The message names the file and both nets' hashes, so the call can be fixed
            Assert.Contains("abc.search.json", refused.Message);
            Assert.Contains(Abc[..12], refused.Message);
            Assert.Contains(TunedSearch.SHA256Of(other)[..12], refused.Message);
            // And a net that isn't there can't be checked
            Assert.Throws<ArgumentException>(() => TunedSearch.Choose(settings, Path.Combine(folder.Path, "missing.onnx")));
        }

        [Fact]
        public void ASettingsFileHoldsEverySettingAndNothingElse()
        {
            using TempFolder folder = new();
            string net = folder.AbcNet();
            // Read without the net, so each is refused for the file's own fault (a bad hash would fail the net check anyway)
            void Refused(string name, JsonObject fields) =>
                Assert.Throws<ArgumentException>(() => TunedSearch.Load(folder.Settings(name, fields)));

            // Each required field missing
            foreach (string field in new[] { "net_sha256", "exploration", "prior_temperature", "first_play_reduction" })
            {
                JsonObject fields = Fields(Abc);
                fields.Remove(field);
                Refused($"without-{field}.search.json", fields);
            }
            // The informative fields may be left out
            JsonObject bare = Fields(Abc);
            bare.Remove("net");
            bare.Remove("tuned");
            Assert.Equal(new TunedSearch(0.9, 1.7, 0.2), TunedSearch.Choose(folder.Settings("bare.search.json", bare), net));

            // A misspelt field would leave its setting at nothing, so it is refused
            JsonObject misspelt = Fields(Abc);
            misspelt["prior_temp"] = 1.5;
            Refused("misspelt.search.json", misspelt);
            // Settings out of their range
            Refused("c0.search.json", Fields(Abc, exploration: 0));
            Refused("pt0.search.json", Fields(Abc, priorTemperature: 0));
            Refused("ptneg.search.json", Fields(Abc, priorTemperature: -1));
            JsonObject text = Fields(Abc);
            text["exploration"] = "0.9";
            Refused("text.search.json", text);
            // A hash that isn't one
            Refused("short.search.json", Fields(Abc[..63]));
            Refused("nothex.search.json", Fields(string.Concat(Abc[..63], "g")));
            // A missing file and one that isn't JSON are refused as arguments too (the Arena and the agent show them as such)
            Assert.Throws<ArgumentException>(() => TunedSearch.Choose(Path.Combine(folder.Path, "missing.search.json"), net));
            Assert.Throws<ArgumentException>(() => TunedSearch.Choose(folder.File("broken.search.json", "{\"exploration\": "), net));
            Assert.Throws<ArgumentException>(() => TunedSearch.Choose(folder.File("array.search.json", "[1, 2]"), net));
        }

        [Fact]
        public void TheSettingsGoOntoAnAgentMadeWithTheirExploration()
        {
            TunedSearch tuned = new(0.9, 1.7, 0.2);
            MCTSAgent agent = tuned.ApplyTo(new MCTSAgent(1, TestUtil.NewGame(), explorationParameter: tuned.Exploration, valueNet: TinyNet()));
            Assert.Equal(tuned, SettingsOf(agent));
            // The exploration is fixed when the agent is made (its trees take it), so an agent made without it is refused
            // rather than left searching with another one
            Assert.Throws<ArgumentException>(() => tuned.ApplyTo(new MCTSAgent(1, TestUtil.NewGame(), valueNet: TinyNet())));
        }

        [SkippableFact]
        public void TheSeatsPlayTheSettingsDeployedWithTheNet()
        {
            // Agents.csproj names them next to the net, and copies the file next to every program
            Assert.Equal("aru1cjq2.search.json", TunedSearch.DeployedChoice);
            Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, TunedSearch.DeployedChoice)));
            TestUtil.SkipWithoutModel();
            Assert.Equal(Aru1cjq2, TunedSearch.SHA256Of(StateValueNet.DefaultModelPath));
            Assert.Equal(Aru1cjq2Tuned, TunedSearch.Deployed);

            GameState state = TestUtil.NewGame();
            // The open-hand presets, the fair ones around their search, and a human seat's stand-in
            foreach (SeatKind kind in new[] { SeatKind.MCTSEasy, SeatKind.MCTSMedium, SeatKind.MCTSHard, SeatKind.Human })
                Assert.Equal(Aru1cjq2Tuned, SettingsOf(Assert.IsType<MCTSAgent>(Seats.CreateAgent(kind, 1, state, AgentSettings.Default, true))));
            foreach (SeatKind kind in new[] { SeatKind.PIMCEasy, SeatKind.PIMCMedium, SeatKind.PIMCHard })
                Assert.Equal(Aru1cjq2Tuned, SettingsOf(Assert.IsType<InformationSetMCTSAgent>(Seats.CreateAgent(kind, 1, state, AgentSettings.Default, true)).Search));
            // Also with one budget for all seats
            Assert.Equal(Aru1cjq2Tuned, SettingsOf(Assert.IsType<InformationSetMCTSAgent>(Seats.CreateAgent(SeatKind.PIMCHard, 2, state, new AgentSettings(null, 500, OpponentModel.MaxN), true)).Search));
        }

        [SkippableFact]
        public void ASettingsFileIsFoundNextToTheProgramFromAnyFolder()
        {
            TestUtil.SkipWithoutModel();
            Skip.If(TunedSearch.DeployedChoice == TunedSearch.DefaultChoice, "No settings file is deployed.");
            using TempFolder folder = new();
            // The agent started in another folder: the call names the deployed settings and net by file name only, both
            // found next to the program
            ProcessStartInfo start = new("dotnet")
            {
                WorkingDirectory = folder.Path, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string argument in new[] { Path.Combine(AppContext.BaseDirectory, "OpenSeat.dll"), "agent", "--search", TunedSearch.DeployedChoice,
                "--net", StateValueNet.DefaultModelFile, "--provider", "cpu", "--iterations", "16" })
                start.ArgumentList.Add(argument);
            using Process agent = Process.Start(start)!;
            Task<string> output = agent.StandardOutput.ReadToEndAsync();
            // No referee: the agent ends with the end of its input
            agent.StandardInput.Close();
            string said = agent.StandardError.ReadToEnd();
            Assert.True(agent.WaitForExit(60_000), "The agent didn't end with its input.");
            Assert.True(agent.ExitCode == 0, $"The agent ended with {agent.ExitCode}: {said}");
            output.Wait();
        }

        // The before message of a game, as a referee sends it, for seat 3 (the recording names no seat)
        private static JsonNode Before()
        {
            JsonNode before = Replay.Read(TestUtil.FixturePath("OpenSeat", "jsettlers-trading.jsonl.gz")).First(m => m["type"]!.GetValue<string>() == "before").DeepClone();
            before["seat"] = 3;
            return before;
        }

        [Fact]
        public void TheOpenSeatAgentSearchesWithTheSettingsItIsGivenInEveryGame()
        {
            TunedSearch tuned = new(0.9, 1.7, 0.2);
            StringWriter log = new();
            SeatAgent open = new(TinyNet(), tuned, 16, 0, log);
            open.Handle(Before());
            Assert.Equal(tuned, SettingsOf(open.Search!));
            // A new game gets a new agent, with the settings again
            open.Handle(Before());
            Assert.Equal(tuned, SettingsOf(open.Search!));
            // The game's statistics name them, so a log tells which settings played
            JsonNode before = Before();
            open.Handle(JsonNode.Parse($$"""{"type":"after","game_id":"{{before["game_id"]!.GetValue<string>()}}"}""")!);
            JsonNode stats = JsonNode.Parse(log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Last(line => line.Contains("\"stats\"")))!;
            Assert.Equal(tuned.ToString(), stats["search"]!.GetValue<string>());

            // The fair agent searches with the same search agent
            SeatAgent fair = new(TinyNet(), tuned, 16, 0, TextWriter.Null, fair: true);
            fair.Handle(Before());
            Assert.Same(fair.Search, fair.Fair!.Search);
            Assert.Equal(tuned, SettingsOf(fair.Search!));
        }

        [Fact]
        public void TheOpenSeatAgentStartsOnlyWithASearchChoiceThatFitsItsNet()
        {
            using TempFolder folder = new();
            // Each refused before the agent reads its first message (standard input stays untouched)
            string[] start = ["agent", "--net", TinyNetPath, "--iterations", "16", "--provider", "cpu"];
            // Each for its own reason, which the agent says on standard error
            (int code, string said) = StartAgent(start);
            Assert.Equal(2, code);
            Assert.Contains("needs --search", said);
            (code, said) = StartAgent([.. start, "--search"]);
            Assert.Equal(2, code);
            Assert.Contains("needs --search", said);
            (code, said) = StartAgent([.. start, "--search", folder.Settings("abc.search.json", Fields(Abc))]);
            Assert.Equal(2, code);
            Assert.Contains("were tuned for the net", said);
            (code, said) = StartAgent([.. start, "--search", Path.Combine(folder.Path, "missing.search.json")]);
            Assert.Equal(2, code);
            Assert.Contains("aren't there", said);
        }

        // The agent's exit code and what it wrote to standard error (it refuses before it reads standard input)
        private static (int Code, string Said) StartAgent(params string[] args)
        {
            TextWriter error = Console.Error;
            StringWriter said = new();
            Console.SetError(said);
            try
            {
                return (OpenSeat.Program.Main(args), said.ToString());
            }
            finally
            {
                Console.SetError(error);
            }
        }

        [Fact]
        public void TheOpenSeatAgentProcessStartsWithASettingsFileForItsNet()
        {
            using TempFolder folder = new();
            string settings = folder.Settings("tiny.search.json", Fields(TunedSearch.SHA256Of(TinyNetPath)));
            using OpenSeatAgentProcess process = OpenSeatAgentProcess.Start(
                $"dotnet \"{Path.Combine(AppContext.BaseDirectory, "OpenSeat.dll")}\" agent --search \"{settings}\" --net \"{TinyNetPath}\" --provider cpu --iterations 16",
                TimeSpan.FromSeconds(60));
            Assert.StartsWith("lanzenbrecher", OpenSeatHandshake.Exchange(process).Name);
        }

        [Fact]
        public void AnArenaAgentNamesItsSearchSettings()
        {
            // Every agent with a net in a call names "default" or a settings file, the challenger and the baseline alike
            Assert.Throws<ArgumentException>(() => CommandLine.Parse(["mirror", "--challenger", "C=c.onnx", "--baseline", "B=b.onnx=search:default"]));
            Assert.Throws<ArgumentException>(() => CommandLine.Parse(["mirror", "--challenger", "C=c.onnx=search:default", "--baseline", "B=b.onnx"]));
            Assert.Throws<ArgumentException>(() => CommandLine.Parse(["table", "--challenger", "C=c.onnx=is", "--baseline", "B=b.onnx=search:default"]));
            Assert.Throws<ArgumentException>(() => CommandLine.Parse(["spsa", "--agent", "A=a.onnx", "--tune", "c=0.7..2.8:log"]));
            DuelSettings duel = CommandLine.Parse(["mirror", "--challenger", "C=c.onnx=search:default", "--baseline", "B=b.onnx=is=search:default"]).Settings!;
            Assert.Equal(("default", "default"), (duel.Challenger.Search, duel.Baseline.Search));
            Assert.NotNull(CommandLine.Parse(["spsa", "--agent", "A=a.onnx=search:default", "--tune", "c=0.7..2.8:log"]).Tuning);
            // An Open Seat Agent's command names its own (--search)
            Assert.Null(CommandLine.Parse(["mirror", "--challenger", "O=command:python bot.py", "--baseline", "B=b.onnx=search:default"]).Settings!.Challenger.Search);
            // Only once
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse("A=a.onnx=search:default=search:default"));
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse("A=a.onnx=search:"));
        }

        [Fact]
        public void AnArenaAgentSearchesWithItsSettingsFileAndTheOptionsChangeThem()
        {
            using TempFolder folder = new();
            string net = folder.AbcNet();
            string settings = folder.Settings("abc.search.json", Fields(Abc, 0.9, 1.7, 0.2));

            AgentSpec tuned = AgentSpec.Parse($"T={net}=is=search:{settings}");
            Assert.Equal((0.9, 1.7, 0.2), (tuned.Exploration, tuned.PriorTemperature, tuned.FirstPlayReduction));
            Assert.Equal(settings, tuned.Search);
            // The log's line names the file and the settings
            Assert.Equal("T abc.onnx MaxN search:abc.search.json c0.9 f0.2 pt1.7 is", tuned.ToString());

            // cX, ptX and fX change the file's settings, before or after it in the spec
            foreach (string spec in new[] { $"C={net}=c0.6=search:{settings}", $"C={net}=search:{settings}=c0.6" })
            {
                AgentSpec changed = AgentSpec.Parse(spec);
                Assert.Equal((0.6, 1.7, 0.2), (changed.Exploration, changed.PriorTemperature, changed.FirstPlayReduction));
            }
            AgentSpec all = AgentSpec.Parse($"A={net}=pt1.1=search:{settings}=f0.05");
            Assert.Equal((0.9, 1.1, 0.05), (all.Exploration, all.PriorTemperature, all.FirstPlayReduction));

            // The defaults, from "default" and with the options on top
            AgentSpec plain = AgentSpec.Parse("D=d.onnx=search:default");
            Assert.Equal((1.414, 1.0, 0.1), (plain.Exploration, plain.PriorTemperature, plain.FirstPlayReduction));
            Assert.Equal("D d.onnx MaxN search:default", plain.ToString());
            Assert.Equal(0.7, AgentSpec.Parse("D=d.onnx=c0.7=search:default").Exploration);

            // A file for another net is refused
            string other = folder.File("other.onnx", "abd");
            Assert.Throws<ArgumentException>(() => AgentSpec.Parse($"T={other}=search:{settings}"));
        }

        [Fact]
        public void AnArenaAgentMadeFromASettingsFileSearchesWithIt()
        {
            using TempFolder folder = new();
            string settings = folder.Settings("tiny.search.json", Fields(TunedSearch.SHA256Of(TinyNetPath), 0.9, 1.7, 0.2));
            GameState state = TestUtil.NewGame();
            StateValueNet net = TinyNet();
            // Open-hand, and the fair agent around its search
            MCTSAgent open = Assert.IsType<MCTSAgent>(AgentSpec.Parse($"T={TinyNetPath}=search:{settings}").Create(1, state, net, 16, 0));
            Assert.Equal(new TunedSearch(0.9, 1.7, 0.2), SettingsOf(open));
            InformationSetMCTSAgent fair = Assert.IsType<InformationSetMCTSAgent>(AgentSpec.Parse($"T={TinyNetPath}=is=search:{settings}=c0.6").Create(1, state, net, 16, 0));
            Assert.Equal(new TunedSearch(0.6, 1.7, 0.2), SettingsOf(fair.Search));
        }
    }
}
