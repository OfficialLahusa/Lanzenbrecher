using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using Common.Actions;
using Common.OSP;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Globalization;
using System.Text.Json.Nodes;

namespace OpenSeat
{
    /// <summary>
    /// The answers to our agent's trade offers in an outside referee's recorded games (JSettlers' first_accept flow), with the
    /// value net's judgement of each offer for the offerer and each addressee: the data of an acceptance model
    /// (DatasetProcessing/fit_acceptance.py). Our seats are those the game's after message names an agent for. Per offer and
    /// addressee one row: the answer (accept, reject, counter, or censored when another addressee's acceptance traded first
    /// and closed the offer), whether a rejection was forced (the addressee's decision listed no acceptance, so it lacked
    /// the cards), whether it holds the asked cards, the terms, both players' utilities before and after the trade
    /// (normalized win probabilities as the agents judge trades, NaN after it where the addressee can't pay) and both
    /// players' public victory points. The position is the referee's state at our decision to offer, rebuilt as the relay
    /// rebuilds it (Replica.Rebuild).
    /// </summary>
    internal static class TradeAnswers
    {
        public const string Header = "file,game,n,offerer,responder,answer,forced,holds,give_lumber,give_brick,give_wool,give_grain,give_ore,"
            + "get_lumber,get_brick,get_wool,get_grain,get_ore,offerer_before,offerer_after,responder_before,responder_after,offerer_public_vp,responder_public_vp";

        public sealed record Row(string Game, int N, int Offerer, int Responder, string Answer, bool Forced, bool Holds,
            CardSet<ResourceCardType> Give, CardSet<ResourceCardType> Get, double OffererBefore, double OffererAfter,
            double ResponderBefore, double ResponderAfter, int OffererPublicVP, int ResponderPublicVP);

        private static string Type(JsonNode message) => message["type"]!.GetValue<string>();

        /// <summary>
        /// The rows of every game in a referee's log, in the order of the log and the addressees' seats
        /// </summary>
        public static List<Row> Answers(IReadOnlyList<JsonNode> messages, Func<IReadOnlyList<GameState>, double[]> utilities)
        {
            List<Row> rows = [];
            for (int start = 0; start < messages.Count; start++)
            {
                if (Type(messages[start]) != "before") continue;
                int end = start + 1;
                while (end < messages.Count && Type(messages[end]) != "before") end++;
                rows.AddRange(GameAnswers(messages.Skip(start).Take(end - start).ToList(), utilities));
                start = end - 1;
            }
            return rows;
        }

        // One game's rows: the messages from its before to its after
        private static List<Row> GameAnswers(List<JsonNode> game, Func<IReadOnlyList<GameState>, double[]> utilities)
        {
            List<Row> rows = [];
            JsonNode before = game[0];
            string id = before["game_id"]!.GetValue<string>();
            // Our seats: those the after message names an agent for (a game cut before its end has none, so no rows)
            HashSet<int> ours = [];
            if (game.LastOrDefault(m => Type(m) == "after")?["result"]?["seats"] is JsonArray seats)
                foreach (JsonNode? seat in seats)
                    if (seat?["agent"] is JsonValue agent && agent.TryGetValue(out string? name) && name != null)
                        ours.Add((int)seat["seat"]!);
            if (ours.Count == 0) return rows;

            for (int i = 1; i < game.Count; i++)
            {
                JsonNode step = game[i];
                if (Type(step) != "step" || !ours.Contains((int)step["seat"]!) || OSPCodec.TradeAction(step["action"], (sbyte)(int)step["seat"]!) is not OfferTradeAction offer)
                    continue;
                int n = (int)step["n"]!;
                // Our decision to offer: the referee's state then, rebuilt on a fresh replica, so nothing of an earlier
                // offer's position carries over
                JsonNode? decide = game.Take(i).LastOrDefault(m => Type(m) == "decide" && (int)m["n"]! == n && (int)m["seat"]! == offer.PlayerIndex);
                if (decide?["legal"] is not JsonArray legal) continue;
                Replica replica = new(before);
                replica.Rebuild(decide["state"]!, legal);
                GameState state = new(replica.State);
                // The referee's state doesn't hold the last roll, whose total is one of the net's features (a rebuilt state
                // keeps a random one): the dice of the game's last roll before the offer
                if (LastDice(game, i) is RollResult dice) state.Turn.LastRoll = dice;

                // The answers until the offer closes: an acceptance trades at once, any other move ends it
                Dictionary<int, string> answers = [];
                HashSet<int> forced = [];
                for (int j = i + 1; j < game.Count; j++)
                {
                    JsonNode next = game[j];
                    int seat = next["seat"] is JsonNode s ? (int)s : -1;
                    bool addressed = seat >= 0 && (offer.Recipients & 1 << seat) != 0 && !answers.ContainsKey(seat);
                    if (Type(next) == "decide")
                    {
                        // An addressee whose decision lists no acceptance lacks the cards
                        if (addressed && next["legal"] is JsonArray choices && !choices.Any(IsAcceptance)) forced.Add(seat);
                        continue;
                    }
                    if (Type(next) != "step" || !addressed) break;
                    string? answer = next["action"]?[0]?.GetValue<string>() switch
                    {
                        "respond" => IsAcceptance(next["action"]) ? "accept" : "reject",
                        "counter" => "counter",
                        _ => null,
                    };
                    if (answer == null) break;
                    answers[seat] = answer;
                    if (answer == "accept") break;
                }

                // Per addressee in seat order: the position after the trade where it can pay, all judged in one batch
                List<int> addressees = Enumerable.Range(0, state.Players.Length).Where(seat => (offer.Recipients & 1 << seat) != 0).ToList();
                List<GameState> positions = [state];
                Dictionary<int, int> afterIndex = [];
                foreach (int seat in addressees)
                {
                    if (!state.Players[seat].ResourceCards.Contains(offer.Get)) continue;
                    afterIndex[seat] = positions.Count;
                    positions.Add(TradeDecisions.AfterTrade(state, offer.PlayerIndex, seat, offer.Give, offer.Get));
                }
                double[] values = utilities(positions);
                int players = values.Length / positions.Count;
                foreach (int seat in addressees)
                {
                    bool holds = afterIndex.TryGetValue(seat, out int a);
                    rows.Add(new Row(id, n, offer.PlayerIndex, seat, answers.GetValueOrDefault(seat, "censored"), forced.Contains(seat), holds,
                        offer.Give, offer.Get, values[offer.PlayerIndex], holds ? values[a * players + offer.PlayerIndex] : double.NaN,
                        values[seat], holds ? values[a * players + seat] : double.NaN, PublicPoints(state, offer.PlayerIndex), PublicPoints(state, seat)));
                }
            }
            return rows;
        }

        /// <summary>
        /// The dice of the last roll among the game's messages before index end, or null before the first roll
        /// </summary>
        public static RollResult? LastDice(IReadOnlyList<JsonNode> game, int end)
        {
            for (int i = end - 1; i >= 0; i--)
                if (Type(game[i]) == "step" && game[i]["action"]?[0]?.GetValue<string>() == "roll" && game[i]["result"]?["dice"] is JsonArray { Count: 2 } dice)
                    return new RollResult { First = (byte)(int)dice[0]!, Second = (byte)(int)dice[1]! };
            return null;
        }

        // A respond move that accepts, as a step's action or an entry of a legal list
        private static bool IsAcceptance(JsonNode? move) =>
            move is JsonArray { Count: 2 } parts && parts[0]?.GetValue<string>() == "respond" && parts[1]?["accept"] is JsonValue accept && accept.TryGetValue(out bool yes) && yes;

        // The points everyone sees, without hidden victory point cards
        private static int PublicPoints(GameState state, int seat)
        {
            VictoryPointTracker points = state.Players[seat].VictoryPoints;
            return (int)(points.Total - points.DevelopmentCardPoints);
        }

        /// <summary>
        /// Writes the rows of every log (files, or folders of *.jsonl and *.jsonl.gz) into a new CSV file; returns the rows
        /// </summary>
        public static int Run(string output, IEnumerable<string> logs, string modelPath, InferenceProvider provider, TextWriter log)
        {
            if (File.Exists(output)) throw new IOException($"The output \"{Path.GetFullPath(output)}\" already exists.");
            StateValueNet net = new(modelPath, provider: provider);
            IStateVectorizer vectorizer = Vectorizers.For(net, 0);
            if (vectorizer is ViewVectorizer) throw new InvalidOperationException("The answers are judged on full positions: a net of the view layout can't evaluate them.");
            int dim = vectorizer.FeatureDim;
            double[] Utilities(IReadOnlyList<GameState> states)
            {
                float[] features = new float[states.Count * dim];
                for (int s = 0; s < states.Count; s++) vectorizer.VectorizeInto(states[s], features.AsSpan(s * dim, dim));
                float[] win = net.Run(new DenseTensor<float>(features, [states.Count, dim]));
                double[] utilities = new double[states.Count * MCTSNode.PlayerCount];
                for (int s = 0; s < states.Count; s++)
                    MCTSSearch.LeafUtilities(win.AsSpan(s * MCTSNode.PlayerCount, MCTSNode.PlayerCount), default, 0, utilities.AsSpan(s * MCTSNode.PlayerCount, MCTSNode.PlayerCount));
                return utilities;
            }

            List<string> files = logs.SelectMany(path => Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*.jsonl").Concat(Directory.EnumerateFiles(path, "*.jsonl.gz")).Order(StringComparer.Ordinal)
                : (IEnumerable<string>)[path]).ToList();
            int total = 0;
            using StreamWriter writer = new(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
            writer.WriteLine(Header);
            static string Number(double value) => double.IsNaN(value) ? "" : value.ToString("R", CultureInfo.InvariantCulture);
            static string Cards(CardSet<ResourceCardType> cards) => string.Join(',', CardTypeExtensions.ResourceTypes.Select(type => cards.Get(type)));
            foreach (string file in files)
            {
                foreach (Row row in Answers(Replay.Read(file).ToList(), Utilities))
                {
                    writer.WriteLine(string.Join(',', $"{Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file)))}/{Path.GetFileName(file)}", row.Game, row.N, row.Offerer, row.Responder, row.Answer, row.Forced ? 1 : 0, row.Holds ? 1 : 0,
                        Cards(row.Give), Cards(row.Get), Number(row.OffererBefore), Number(row.OffererAfter), Number(row.ResponderBefore), Number(row.ResponderAfter),
                        row.OffererPublicVP, row.ResponderPublicVP));
                    total++;
                }
            }
            log.WriteLine($"{total} answers to our offers in {files.Count} logs written to {output}");
            return total;
        }
    }
}
