using Agents.Inference;
using Agents.MCTS;
using Common;
using OpenSeat;
using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The search settings tuned for a net (TunedSearch): known by the SHA-256 of the net's file, applied where an agent plays
    /// for Lanzenbrecher (the seats of the client and the server, the Open Seat Agent), the agent's own defaults for a net
    /// without them
    /// </summary>
    public class TunedSearchTests
    {
        // SHA-256 of state_value_net-aru1cjq2.onnx (StateValueNetModelSha256 in Agents.csproj)
        private const string Aru1cjq2 = "798e8bce4cfb7ea4cb140be2bff5c41ea6a425b8dd7a179eb2184ea79ed67207";

        private static readonly TunedSearch Aru1cjq2Tuned = new(0.86209, 2.06849, 0.14784);

        // A net's settings as the agent searches with them
        private static TunedSearch SettingsOf(MCTSAgent agent) => new(agent.ExplorationParameter, agent.PriorTemperature, agent.FirstPlayReduction);

        private static StateValueNet TinyNet() => new(TestUtil.FixturePath("ValueNet", "plain_tiny.onnx"), provider: InferenceProvider.CPU);

        // A file of its own in the temp folder, deleted by the caller
        private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"tunedsearch-{Guid.NewGuid():N}-{name}");

        [Fact]
        public void ANetWithoutTuningSearchesWithTheAgentsOwnDefaults()
        {
            // The defaults are the ones a new agent searches with, so an untuned net plays as before
            MCTSAgent agent = new(0, TestUtil.NewGame(), valueNet: TinyNet());
            Assert.Equal(TunedSearch.Defaults, SettingsOf(agent));
            Assert.Equal(new TunedSearch(1.414, 1, 0.1), TunedSearch.Defaults);
            Assert.Equal(TunedSearch.Defaults, TunedSearch.ForHash(new string('0', 64)));
        }

        [Fact]
        public void Aru1cjq2SearchesWithTheSettingsTunedForIt()
        {
            Assert.Equal(Aru1cjq2Tuned, TunedSearch.ForHash(Aru1cjq2));
            // Upper-case hex as MSBuild's GetFileHash writes it
            Assert.Equal(Aru1cjq2Tuned, TunedSearch.ForHash(Aru1cjq2.ToUpperInvariant()));
            // Written as the Arena's options, which play the same agent there
            Assert.Equal("c0.86209=pt2.06849=f0.14784", Aru1cjq2Tuned.ToString());
            Assert.Equal("c1.414=pt1=f0.1", TunedSearch.Defaults.ToString());
        }

        [Fact]
        public void AModelIsKnownByTheHashOfItsFile()
        {
            string path = TempFile("abc.onnx");
            try
            {
                File.WriteAllText(path, "abc");
                Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", TunedSearch.SHA256Of(path));
                Assert.Equal(TunedSearch.Defaults, TunedSearch.ForModel(path));
            }
            finally
            {
                File.Delete(path);
            }
            // A missing file has no tuning (the net fails to load on its own)
            Assert.Equal(TunedSearch.Defaults, TunedSearch.ForModel(TempFile("missing.onnx")));
        }

        [SkippableFact]
        public void TheDeployedNetGetsItsTuningUnderAnyFileName()
        {
            TestUtil.SkipWithoutModel();
            Skip.IfNot(TunedSearch.SHA256Of(StateValueNet.DefaultModelPath) == Aru1cjq2, "The deployed net is not aru1cjq2.");
            Assert.Equal(Aru1cjq2Tuned, TunedSearch.ForModel(StateValueNet.DefaultModelPath));
            string copy = TempFile("renamed.onnx");
            try
            {
                File.Copy(StateValueNet.DefaultModelPath, copy);
                Assert.Equal(Aru1cjq2Tuned, TunedSearch.ForModel(copy));
            }
            finally
            {
                File.Delete(copy);
            }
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
        public void EverySearchingSeatPlaysWithTheDeployedNetsTuning()
        {
            TestUtil.SkipWithoutModel();
            TunedSearch deployed = TunedSearch.ForModel(StateValueNet.DefaultModelPath);
            Skip.If(deployed == TunedSearch.Defaults, "The deployed net has no tuning, so the seats can't show they take it.");
            GameState state = TestUtil.NewGame();
            // The open-hand presets, the fair ones around their search, and a human seat's stand-in
            foreach (SeatKind kind in new[] { SeatKind.MCTSEasy, SeatKind.MCTSMedium, SeatKind.MCTSHard, SeatKind.Human })
                Assert.Equal(deployed, SettingsOf(Assert.IsType<MCTSAgent>(Seats.CreateAgent(kind, 1, state, AgentSettings.Default, true))));
            foreach (SeatKind kind in new[] { SeatKind.PIMCEasy, SeatKind.PIMCMedium, SeatKind.PIMCHard })
                Assert.Equal(deployed, SettingsOf(Assert.IsType<InformationSetMCTSAgent>(Seats.CreateAgent(kind, 1, state, AgentSettings.Default, true)).Search));
            // Also with one budget for all seats
            Assert.Equal(deployed, SettingsOf(Assert.IsType<InformationSetMCTSAgent>(Seats.CreateAgent(SeatKind.PIMCHard, 2, state, new AgentSettings(null, 500, OpponentModel.MaxN), true)).Search));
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
            SeatAgent open = new(TinyNet(), 16, 0, log, search: tuned);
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
            SeatAgent fair = new(TinyNet(), 16, 0, TextWriter.Null, fair: true, search: tuned);
            fair.Handle(Before());
            Assert.Same(fair.Search, fair.Fair!.Search);
            Assert.Equal(tuned, SettingsOf(fair.Search!));
        }

        [Fact]
        public void WithoutSettingsTheOpenSeatAgentTakesItsNetsOwn()
        {
            // The tiny net has no tuning: the agent's defaults
            SeatAgent open = new(TinyNet(), 16, 0, TextWriter.Null);
            open.Handle(Before());
            Assert.Equal(TunedSearch.Defaults, SettingsOf(open.Search!));
        }

        [SkippableFact]
        public void WithoutSettingsTheOpenSeatAgentWithTheDeployedNetPlaysItsTuning()
        {
            TestUtil.SkipWithoutModel();
            TunedSearch deployed = TunedSearch.ForModel(StateValueNet.DefaultModelPath);
            Skip.If(deployed == TunedSearch.Defaults, "The deployed net has no tuning, so the agent can't show it takes it.");
            SeatAgent open = new(new StateValueNet(StateValueNet.DefaultModelPath, provider: InferenceProvider.CPU), 16, 0, TextWriter.Null, fair: true);
            open.Handle(Before());
            Assert.Equal(deployed, SettingsOf(open.Search!));
        }
    }
}
