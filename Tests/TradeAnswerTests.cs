using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenSeat;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// The answers to our agent's trade offers in recorded JSettlers games (OpenSeat trade-answers), the data of an acceptance
    /// model: checked on the two trading games of the fixture (our agent in seat 3, then in seat 2) offer by offer against
    /// the log, and the positions and values against the referee's state rebuilt and judged by the net directly
    /// </summary>
    public class TradeAnswerTests
    {
        private static string Fixture => TestUtil.FixturePath("OpenSeat", "jsettlers-trading.jsonl.gz");

        // The agent's utilities (normalized win probabilities) of each position, the net run on them directly, all in one batch
        private static double[] Utilities(StateValueNet net, IStateVectorizer vectorizer, IReadOnlyList<GameState> states)
        {
            int dim = vectorizer.FeatureDim;
            float[] rows = new float[states.Count * dim];
            for (int s = 0; s < states.Count; s++) vectorizer.VectorizeInto(states[s], rows.AsSpan(s * dim, dim));
            float[] win = net.Run(new DenseTensor<float>(rows, [states.Count, dim]));
            double[] utilities = new double[states.Count * 4];
            for (int s = 0; s < states.Count; s++) MCTSSearch.LeafUtilities(win.AsSpan(s * 4, 4), default, 0, utilities.AsSpan(s * 4, 4));
            return utilities;
        }

        [Fact]
        public void EveryAddresseeOfOurOffersGetsItsAnswerAndTheNetsValueForBothSides()
        {
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", "placements_tiny.onnx"), provider: InferenceProvider.CPU);
            IStateVectorizer vectorizer = Vectorizers.For(net, 0);
            List<JsonNode> messages = Replay.Read(Fixture).ToList();
            List<TradeAnswers.Row> rows = TradeAnswers.Answers(messages, states => Utilities(net, vectorizer, states));

            // Our seats only (3 in the first game, 2 in the second), all 19 offers with their three addressees, in the
            // order of the log and the addressees' seats
            Assert.Equal(57, rows.Count);
            Assert.All(rows.Where(r => r.Game == "~botsOnly~1"), r => Assert.Equal(3, r.Offerer));
            Assert.All(rows.Where(r => r.Game == "~botsOnly~2"), r => Assert.Equal(2, r.Offerer));
            Assert.Equal(10 * 3, rows.Count(r => r.Game == "~botsOnly~1"));

            string Of(string game, int n, int seat)
            {
                TradeAnswers.Row row = rows.Single(r => r.Game == game && r.N == n && r.Responder == seat);
                return row.Answer + (row.Forced ? " forced" : "");
            }
            // A rejection forced by missing cards, two chosen ones
            Assert.Equal(["reject forced", "reject", "reject"], new[] { Of("~botsOnly~1", 33, 0), Of("~botsOnly~1", 33, 2), Of("~botsOnly~1", 33, 1) });
            // A counteroffer
            Assert.Equal(["reject forced", "counter", "reject"], new[] { Of("~botsOnly~1", 149, 2), Of("~botsOnly~1", 149, 0), Of("~botsOnly~1", 149, 1) });
            // The first acceptance trades at once: the others' answers are never asked for
            Assert.Equal(["accept", "censored", "censored"], new[] { Of("~botsOnly~1", 285, 1), Of("~botsOnly~1", 285, 0), Of("~botsOnly~1", 285, 2) });
            Assert.Equal(["reject forced", "reject", "accept"], new[] { Of("~botsOnly~2", 265, 1), Of("~botsOnly~2", 265, 0), Of("~botsOnly~2", 265, 3) });
            Assert.Equal(new[] { 0, 1, 2 }, rows.Where(r => r.Game == "~botsOnly~1" && r.N == 33).Select(r => r.Responder));

            // The positions: the referee's state at our decision, rebuilt independently here
            Dictionary<string, JsonNode> befores = messages.Where(m => m["type"]!.GetValue<string>() == "before").ToDictionary(m => m["game_id"]!.GetValue<string>());
            foreach (var offer in rows.GroupBy(r => (r.Game, r.N)))
            {
                int at = messages.FindIndex(m => m["type"]!.GetValue<string>() == "decide" && m["game_id"]!.GetValue<string>() == offer.Key.Game
                    && (int)m["n"]! == offer.Key.N);
                JsonNode decide = messages[at];
                Replica replica = new(befores[offer.Key.Game]);
                replica.Rebuild(decide["state"]!, decide["legal"]!.AsArray());
                GameState state = replica.State;
                // The last roll is no part of the referee's state: the dice of the last roll step of the game before the offer
                JsonNode roll = messages.Take(at).Last(m => m["type"]!.GetValue<string>() == "step" && m["game_id"]!.GetValue<string>() == offer.Key.Game
                    && m["action"]![0]!.GetValue<string>() == "roll");
                state.Turn.LastRoll = new RollResult { First = (byte)(int)roll["result"]!["dice"]![0]!, Second = (byte)(int)roll["result"]!["dice"]![1]! };
                TradeAnswers.Row first = offer.First();
                // Our hand pays the offer
                Assert.True(state.Players[first.Offerer].ResourceCards.Contains(first.Give));
                foreach (TradeAnswers.Row row in offer)
                {
                    bool holds = state.Players[row.Responder].ResourceCards.Contains(row.Get);
                    Assert.Equal(holds, row.Holds);
                    // A forced rejection is one without the cards, an acceptance needs them
                    if (row.Forced) Assert.False(holds, $"{row.Game} {row.N} seat {row.Responder}");
                    if (row.Answer == "accept") Assert.True(holds);
                    VictoryPointTracker points = state.Players[row.Responder].VictoryPoints;
                    Assert.Equal((int)(points.Total - points.DevelopmentCardPoints), row.ResponderPublicVP);
                    // In the tool's batch: the position, then the position after each trade an addressee can pay
                    List<GameState> batch = [state, .. offer.Where(r => state.Players[r.Responder].ResourceCards.Contains(r.Get))
                        .Select(r => TradeDecisions.AfterTrade(state, r.Offerer, r.Responder, r.Give, r.Get))];
                    double[] before = Utilities(net, vectorizer, batch);
                    Assert.Equal(before[row.Offerer], row.OffererBefore, 6);
                    Assert.Equal(before[row.Responder], row.ResponderBefore, 6);
                    if (!holds)
                    {
                        Assert.True(double.IsNaN(row.OffererAfter) && double.IsNaN(row.ResponderAfter));
                        continue;
                    }
                    double[] after = Utilities(net, vectorizer, [TradeDecisions.AfterTrade(state, row.Offerer, row.Responder, row.Give, row.Get)]);
                    Assert.Equal(after[row.Offerer], row.OffererAfter, 6);
                    Assert.Equal(after[row.Responder], row.ResponderAfter, 6);
                }
            }
            // Some trades move the values, so the after values are tested
            Assert.Contains(rows, r => r.Holds && Math.Abs(r.ResponderAfter - r.ResponderBefore) > 1e-4);

            // A censored answer follows another addressee's acceptance of the same offer; nobody else is censored
            Assert.All(rows.Where(r => r.Answer == "censored"), r => Assert.Contains(rows, o => o.Game == r.Game && o.N == r.N && o.Answer == "accept"));
        }

        [Fact]
        public void AnAnswerAfterTheAcceptanceStaysCensoredAndOnlyOurSeatsCount()
        {
            List<JsonNode> messages = Replay.Read(Fixture).ToList();
            // A late rejection by seat 0 right after seat 1 accepted our offer at move 285 of the first game
            int accepted = messages.FindIndex(m => m["type"]!.GetValue<string>() == "step" && m["game_id"]!.GetValue<string>() == "~botsOnly~1"
                && (int)m["n"]! == 286);
            Assert.Equal("respond", messages[accepted]["action"]![0]!.GetValue<string>());
            messages.Insert(accepted + 1, JsonNode.Parse("{\"type\":\"step\",\"game_id\":\"~botsOnly~1\",\"n\":287,\"seat\":0,\"action\":[\"respond\",{\"accept\":false}],\"result\":null}")!);
            List<TradeAnswers.Row> rows = TradeAnswers.Answers(messages, states => new double[states.Count * 4]);
            Assert.Equal("censored", rows.Single(r => r.Game == "~botsOnly~1" && r.N == 285 && r.Responder == 0).Answer);
            // The dice of the last roll before a move
            JsonNode roll = messages.Take(accepted).Last(m => m["type"]!.GetValue<string>() == "step" && m["action"]![0]!.GetValue<string>() == "roll");
            Assert.Equal((int)roll["result"]!["dice"]![0]! + (int)roll["result"]!["dice"]![1]!, TradeAnswers.LastDice(messages, accepted)!.Value.Total);
            Assert.Null(TradeAnswers.LastDice(messages, 3));
        }

        [Fact]
        public void TheCommandWritesOneLinePerAnswer()
        {
            string root = Path.Combine(Path.GetTempPath(), "lanzenbrecher-tradeanswers-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                File.Copy(Fixture, Path.Combine(root, "games.jsonl.gz"));
                string output = Path.Combine(root, "answers.csv");
                Assert.Equal(0, OpenSeat.Program.Main(["trade-answers", output, root, "--model", TestUtil.FixturePath("ValueNet", "placements_tiny.onnx"), "--provider", "cpu"]));
                string[] lines = File.ReadAllLines(output);
                Assert.Equal(TradeAnswers.Header, lines[0]);
                Assert.Equal(58, lines.Length);
                string[] header = lines[0].Split(',');
                Assert.All(lines.Skip(1), line => Assert.Equal(header.Length, line.Split(',').Length));
                // An existing output is never overwritten
                Assert.NotEqual(0, OpenSeat.Program.Main(["trade-answers", output, root, "--provider", "cpu"]));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }
}
