using Common;
using Common.Actions;
using Simulation;
using System.Numerics;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// What the web client plays when a move comes (Simulation.WebEffects, as the C# client's GameScreen shows it): the
    /// sound, the ring on the placed piece, and the cards flying from where to where, each move of a whole game against what
    /// that move does, and the cards a viewer may not know face down
    /// </summary>
    public class WebEffectsTests
    {
        private static ClientGame SceneGame(string scene = "endgame")
        {
            ClientGame game = new();
            game.Apply(Protocol.DeserializeEvent(File.ReadAllText(TestUtil.FixturePath("Web", $"{scene}.snapshot.json"))));
            return game;
        }

        // The game's start: the record's own, or its position with every move taken back
        private static GameState Start(GameRecord record)
        {
            if (record.Start is GameState start) return new GameState(start);
            GameState replay = new(record.State);
            for (int i = record.History.Count - 1; i >= 0; i--) record.History[i].Action!.Clone().Revert(replay);
            return replay;
        }

        private static Vector2 At(JsonNode? endpoint) => new((float)(double)endpoint!["at"]![0]!, (float)(double)endpoint["at"]![1]!);
        private static string?[] Cards(JsonArray flights) => [.. flights.Select(f => (string?)f!["card"])];

        [Fact]
        public void EveryMoveOfAGameFliesTheCardsItMovesWithItsSoundAndRing()
        {
            GameRecord record = SceneGame().Record;
            GameState replay = Start(record);
            int rolls = 0, yields = 0, builds = 0, steals = 0, buys = 0, trades = 0;
            for (int i = 0; i < record.History.Count; i++)
            {
                Action action = record.History[i].Action!.Clone();
                action.Apply(replay);
                JsonObject effect = WebEffects.Of(i, action, replay, viewer: null);
                JsonArray flights = effect["flights"]!.AsArray();
                Assert.Equal(i, (int)effect["index"]!);
                Assert.Equal(action.PlayerIndex, (int)effect["player"]!);
                BoardLayout geometry = new(replay.Board);
                int player = action.PlayerIndex;
                bool FromSeat(JsonNode? f, int seat) => (int?)f!["from"]!["seat"] == seat;
                bool ToSeat(JsonNode? f, int seat) => (int?)f!["to"]!["seat"] == seat;

                switch (action)
                {
                    case RollAction roll:
                        rolls++;
                        Assert.Equal("dice", (string?)effect["sound"]);
                        Assert.Null(effect["ring"]);
                        // One card per resource paid out, from a tile with the rolled number to its player
                        uint[,]? awarded = roll.History!.TriggeredRobber ? null : roll.History.AwardedYields;
                        int paid = 0;
                        if (awarded != null)
                            for (int p = 0; p < awarded.GetLength(0); p++)
                                for (int r = 0; r < awarded.GetLength(1); r++) paid += (int)awarded[p, r];
                        Assert.Equal(paid, flights.Count);
                        yields += paid;
                        foreach (JsonNode? f in flights)
                        {
                            Assert.Contains(replay.Board.Map.Values, t => t.HasYield() && t.Number == roll.History!.RollResult.Total
                                && Vector2.Distance(geometry.TileCenter(t), At(f!["from"])) < 0.01f);
                            int seat = (int)f!["to"]!["seat"]!;
                            Assert.True(awarded![seat, CardSet<ResourceCardType>.ToInt(Enum.Parse<ResourceCardType>((string)f["card"]!))] > 0);
                        }
                        break;

                    case SettlementAction settlement:
                        builds++;
                        Vector2 spot = geometry.IntersectionCenter(replay.Board.Intersections[settlement.IntersectionIndex]);
                        Assert.Equal(["Lumber", "Brick", "Wool", "Grain"], Cards(flights));
                        Assert.All(flights, f => Assert.True(FromSeat(f, player) && Vector2.Distance(At(f!["to"]), spot) < 0.01f));
                        Assert.Equal(player, (int?)effect["ring"]!["seat"]);
                        Assert.True(Vector2.Distance(At(effect["ring"]), spot) < 0.01f);
                        Assert.Equal("place", (string?)effect["sound"]);
                        break;

                    case CityAction:
                        builds++;
                        Assert.Equal(["Grain", "Grain", "Ore", "Ore", "Ore"], Cards(flights));
                        Assert.Equal("place", (string?)effect["sound"]);
                        break;

                    case RoadAction road:
                        Assert.Equal(road.History!.WasFree ? [] : ["Lumber", "Brick"], Cards(flights));
                        Assert.Equal("place", (string?)effect["sound"]);
                        Assert.NotNull(effect["ring"]);
                        break;

                    case RobberAction robber:
                        // The robber's ring is white (no seat), the stolen card flies from the victim to the thief
                        Assert.Null(effect["ring"]!["seat"]);
                        Assert.True(Vector2.Distance(At(effect["ring"]), geometry.TileCenter(replay.Board.Map.Values[robber.TargetTileIndex])) < 0.01f);
                        if (robber.History!.StolenCard is ResourceCardType stolen)
                        {
                            steals++;
                            JsonNode only = Assert.Single(flights)!;
                            Assert.True(FromSeat(only, robber.TargetPlayerIndex!.Value) && ToSeat(only, player));
                            Assert.Equal(stolen.ToString(), (string?)only["card"]);
                        }
                        else Assert.Empty(flights);
                        break;

                    case BuyDevelopmentCardAction buy:
                        buys++;
                        Assert.Equal(["Wool", "Grain", "Ore", $"dev:{buy.History!.DrawnType}"], Cards(flights));
                        Assert.Equal("dev", (string?)flights[3]!["from"]!["bank"]);
                        Assert.True(ToSeat(flights[3], player));
                        // The drawn card waits for the payment: 3 cards 0.08 apart, then 0.15
                        Assert.Equal(0.39, (double)flights[3]!["delay"]!, 3);
                        break;

                    case ConfirmTradeAction confirm when confirm.History?.TermsWith(confirm.Partner) is { } terms:
                        trades++;
                        Assert.Equal((int)(terms.give.Count() + terms.get.Count()), flights.Count);
                        Assert.Equal((int)terms.give.Count(), flights.Count(f => FromSeat(f, player) && ToSeat(f, confirm.Partner)));
                        break;

                    case EndTurnAction:
                        Assert.Empty(flights);
                        Assert.Null(effect["sound"]);
                        Assert.Null(effect["ring"]);
                        break;
                }
            }
            // The game holds every kind, so none of the checks above went untried
            Assert.True(rolls > 10 && yields > 10 && builds > 4 && steals > 0 && buys > 0, $"{rolls} rolls, {yields} yields, {builds} builds, {steals} steals, {buys} buys, {trades} trades");
        }

        [Fact]
        public void ACardAViewerMayNotKnowFliesFaceDown()
        {
            GameRecord record = SceneGame().Record;
            GameState replay = Start(record);
            bool stealSeen = false, buySeen = false;
            for (int i = 0; i < record.History.Count; i++)
            {
                Action action = record.History[i].Action!.Clone();
                action.Apply(replay);
                if (action is RobberAction { TargetPlayerIndex: sbyte victim } robber && robber.History!.StolenCard is ResourceCardType stolen)
                {
                    int outsider = Enumerable.Range(0, 4).First(s => s != victim && s != action.PlayerIndex);
                    Assert.Equal(stolen.ToString(), (string?)WebEffects.Of(i, action, replay, victim)["flights"]![0]!["card"]);
                    Assert.Equal(stolen.ToString(), (string?)WebEffects.Of(i, action, replay, action.PlayerIndex)["flights"]![0]!["card"]);
                    Assert.Equal("hidden", (string?)WebEffects.Of(i, action, replay, outsider)["flights"]![0]!["card"]);
                    Assert.Equal("hidden", (string?)WebEffects.Of(i, action, replay, BeliefTracker.Public)["flights"]![0]!["card"]);
                    stealSeen = true;
                }
                if (action is BuyDevelopmentCardAction)
                {
                    int other = (action.PlayerIndex + 1) % 4;
                    Assert.Equal("hiddenDev", (string?)WebEffects.Of(i, action, replay, other)["flights"]![3]!["card"]);
                    Assert.StartsWith("dev:", (string?)WebEffects.Of(i, action, replay, action.PlayerIndex)["flights"]![3]!["card"]);
                    buySeen = true;
                }
            }
            Assert.True(stealSeen && buySeen);
        }

        [Fact]
        public void TheViewCarriesTheLatestMovesEffectsWhereTheyHappened()
        {
            ClientGame game = SceneGame();
            GameRecord record = game.Record;
            JsonArray latest = WebEffects.Latest(record, null);
            Assert.Equal(WebEffects.Recent, latest.Count);
            Assert.Equal(Enumerable.Range(record.History.Count - WebEffects.Recent, WebEffects.Recent), latest.Select(e => (int)e!["index"]!));
            // Each as the move made it, in its own position: replayed from the start, the same
            GameState replay = Start(record);
            for (int i = 0; i < record.History.Count; i++)
            {
                Action action = record.History[i].Action!.Clone();
                action.Apply(replay);
                if (i >= record.History.Count - WebEffects.Recent)
                    Assert.Equal(WebEffects.Of(i, action, replay, null).ToJsonString(), latest[i - (record.History.Count - WebEffects.Recent)]!.ToJsonString());
            }
            // The view sends them with the history's length
            JsonObject view = WebView.Build(game, new WebViewer(Viewer: 3, HumanSeat: 3, Network: "Local game"));
            Assert.Equal(record.History.Count, (int)view["history"]!);
            Assert.Equal(WebEffects.Recent, view["effects"]!.AsArray().Count);
        }

        [Fact]
        public void TheRollChartCountsEveryRollOfTheGame()
        {
            ClientGame game = SceneGame();
            JsonArray counts = WebView.Build(game, new WebViewer(Viewer: 3, HumanSeat: 3, Network: "Local game"))["rollCounts"]!.AsArray();
            Assert.Equal(11, counts.Count);
            List<int> totals = [.. game.Record.History.Select(h => h.Action).OfType<RollAction>().Select(r => r.History!.RollResult.Total)];
            for (int total = 2; total <= 12; total++) Assert.Equal(totals.Count(t => t == total), (int)counts[total - 2]!);
        }
    }
}
