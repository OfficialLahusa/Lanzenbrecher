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
        public void RandomGamesFlyTheCardsOfEveryKindOfMove()
        {
            // Moves the endgame doesn't hold: monopolies, discards, trades with the bank and through ports, and rolls whose
            // number the robber blocks on a tile that would pay a player who gets the same resource from another tile
            int monopolies = 0, discards = 0, ports = 0, generic = 0, bank = 0, plenty = 0, blocked = 0;
            static bool Seat(JsonNode? endpoint, int seat) => (int?)endpoint!["seat"] == seat;
            static string? Bank(JsonNode? endpoint) => (string?)endpoint!["bank"];
            static bool Near(JsonNode? endpoint, Vector2 point) => endpoint!["at"] is not null && Vector2.Distance(At(endpoint), point) < 0.01f;
            for (int seed = 1; seed <= 12; seed++)
            {
                GameState state = HiddenInformationTests.NewGame(seed);
                Agents.Agent[] agents = TestUtil.RandomAgents();
                for (int i = 0; !state.HasEnded && i < 3000; i++)
                {
                    Action action = agents[TestUtil.ActingPlayer(state)].Act(state);
                    action.Apply(state);
                    JsonArray flights = WebEffects.Of(i, action, state, null)["flights"]!.AsArray();
                    Board board = state.Board;
                    BoardLayout geometry = new(board);
                    int player = action.PlayerIndex;

                    // A trade's input cards to the port (or the bank without one), then the output back to the player
                    void Trade(ResourceCardType input, int ratio, ResourceCardType output, Func<JsonNode?, string, bool> place)
                    {
                        Assert.Equal(ratio + 1, flights.Count);
                        for (int k = 0; k < ratio; k++)
                        {
                            Assert.Equal(input.ToString(), (string?)flights[k]!["card"]);
                            Assert.True(Seat(flights[k]!["from"], player) && place(flights[k]!["to"], input.ToString()));
                        }
                        Assert.Equal(output.ToString(), (string?)flights[ratio]!["card"]);
                        Assert.True(place(flights[ratio]!["from"], output.ToString()) && Seat(flights[ratio]!["to"], player));
                    }
                    Func<JsonNode?, string, bool> PortPlace(Port.TradeType type) => WebEffects.PortPosition(board, geometry, player, type) is Vector2 point
                        ? (endpoint, _) => Near(endpoint, point) : (endpoint, card) => Bank(endpoint) == card;

                    switch (action)
                    {
                        case RollAction roll when !roll.History!.TriggeredRobber && roll.History.AwardedYields is uint[,] awarded:
                            {
                                int total = roll.History.RollResult.Total;
                                // Every card from a tile with the number that the robber doesn't stand on
                                foreach (JsonNode? f in flights)
                                {
                                    Tile tile = Assert.Single(board.Map.Values, t => t.HasYield() && Vector2.Distance(geometry.TileCenter(t), At(f!["from"])) < 0.01f);
                                    Assert.Equal(total, (int?)tile.Number);
                                    Assert.False(board.HasRobber(tile));
                                }
                                if (board.Map.Values.Any(t => t.HasYield() && t.Number == total && board.HasRobber(t)
                                        && board.Adjacency.GetIntersections(t).Any(x => board.HasBuilding(x.Index)
                                            && awarded[board.GetBuildingOwner(x.Index), CardSet<ResourceCardType>.ToInt(t.Type.ToCardType())] > 0)))
                                    blocked++;
                                break;
                            }

                        case MonopolyAction monopoly when monopoly.History!.TransferredCards.Sum(t => t.Item2) > 0:
                            monopolies++;
                            Assert.All(flights, f => Assert.Equal(monopoly.ChosenType.ToString(), (string?)f!["card"]));
                            Assert.All(flights, f => Assert.True(Seat(f!["to"], player)));
                            foreach ((int victim, uint amount) in monopoly.History.TransferredCards)
                                Assert.Equal((int)amount, flights.Count(f => Seat(f!["from"], victim)));
                            Assert.Equal((int)monopoly.History.TransferredCards.Sum(t => t.Item2), flights.Count);
                            break;

                        case DiscardAction discard:
                            discards++;
                            Assert.Equal((int)discard.SelectedCards.Count(), flights.Count);
                            Assert.All(flights, f => Assert.True(Seat(f!["from"], player) && Bank(f["to"]) == (string?)f["card"]));
                            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes)
                                Assert.Equal((int)discard.SelectedCards.Get(type), flights.Count(f => (string?)f!["card"] == type.ToString()));
                            break;

                        case TwoToOneTradeAction trade:
                            ports++;
                            Trade(trade.InputType, 2, trade.OutputType, PortPlace(Enum.Parse<Port.TradeType>(trade.InputType.ToString())));
                            break;

                        case ThreeToOneTradeAction trade:
                            generic++;
                            Trade(trade.InputType, 3, trade.OutputType, PortPlace(Port.TradeType.Generic));
                            break;

                        case FourToOneTradeAction trade:
                            bank++;
                            Trade(trade.InputType, 4, trade.OutputType, (endpoint, card) => Bank(endpoint) == card);
                            break;

                        case YearOfPlentyAction year:
                            plenty++;
                            ResourceCardType[] chosen = year.SecondChoice is ResourceCardType second ? [year.FirstChoice, second] : [year.FirstChoice];
                            Assert.Equal([.. chosen.Select(c => c.ToString())], Cards(flights));
                            Assert.All(flights, f => Assert.True(Bank(f!["from"]) == (string?)f["card"] && Seat(f["to"], player)));
                            break;
                    }
                }
            }
            Assert.True(monopolies > 0 && discards > 0 && ports > 0 && generic > 0 && bank > 0 && plenty > 0 && blocked > 0,
                $"{monopolies} monopolies, {discards} discards, {ports} 2:1, {generic} 3:1, {bank} 4:1, {plenty} years of plenty, {blocked} blocked rolls");
        }

        [Fact]
        public void EveryViewOfASeatReplaysItsLatestMoves()
        {
            // The same records as a seat's page gets them (its view, its redacted history, its view of the start), built
            // from seeded games on this thread, so the same games every run: each position of each game for each seat
            // gives the effects of all its latest moves
            SnapshotEvent template = (SnapshotEvent)Protocol.DeserializeEvent(File.ReadAllText(TestUtil.FixturePath("Web", "main.snapshot.json")));
            int checkedViews = 0;
            foreach (int seed in Enumerable.Range(1, 12))
            {
                GameState start = HiddenInformationTests.NewGame(seed), truth = new(start);
                RecordBeliefs beliefs = new(start, 4);
                List<HistoryEntry> played = [];
                Agents.Agent[] agents = TestUtil.RandomAgents();
                while (!truth.HasEnded && played.Count < 400)
                {
                    Action action = agents[TestUtil.ActingPlayer(truth)].Act(truth);
                    GameState before = new(truth);
                    action.Apply(truth);
                    HistoryEntry entry = HistoryEntry.Of(action);
                    played.Add(entry);
                    beliefs.Apply(before, entry, truth);
                    for (int seat = 0; seat < 4; seat++)
                    {
                        ClientGame page = new();
                        page.Apply(template with { State = beliefs.View(truth, seat), History = beliefs.Redact(played, seat), Redo = [], Start = beliefs.StartView(seat) });
                        Assert.Equal(Math.Min(WebEffects.Recent, played.Count), WebEffects.Latest(page.Record, seat).Count);
                        checkedViews++;
                    }
                }
            }
            Assert.True(checkedViews > 10000);
        }

        [Fact]
        public void AnEditEndsTheEffectsBeforeIt()
        {
            // A few moves, an edit, three moves: every page plays those three only, a seat's (forward from its start) and
            // the admins' (taken back from the end)
            SessionInfo admin = new("admin", "Admin", Role.Admin, null);
            Utils.Random.SeedCurrentThread(9);
            using Match match = new(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human], valueNetAvailable: false);
            SessionInfo[] players = [.. Enumerable.Range(0, 4).Select(s => new SessionInfo($"player{s}", $"Player {s}", Role.Player, s))];
            ClientGame[] pages = [.. players.Select(_ => new ClientGame())];
            ClientGame full = new();
            match.Published += (e, to) =>
            {
                for (int s = 0; s < 4; s++) if (Match.IsFor(to, players[s])) pages[s].Apply(e);
                if (Match.IsFor(to, admin)) full.Apply(e);
            };
            for (int s = 0; s < 4; s++) pages[s].Apply(match.SnapshotFor(players[s]));
            full.Apply(match.SnapshotFor(admin));
            Random random = new(9);
            void Play(int moves)
            {
                for (int i = 0; i < moves; i++)
                {
                    GameState state = match.Record.State;
                    int acting = Enumerable.Range(0, 4).First(p => state.CanPlayerAct(p));
                    List<Action> legal = LegalActionProvider.GetActionsForState(state, (sbyte)acting);
                    match.Handle(admin, new PlayMove(legal[random.Next(legal.Count)]));
                }
            }
            Play(30);
            GameState edited = new(match.Record.State);
            edited.Players[1].ResourceCards.Add(ResourceCardType.Ore, 1);
            edited.ResourceBank.Remove(ResourceCardType.Ore, 1);
            match.Handle(admin, new ApplyEdit(new BoardEdit("gave Red an ore card", 1, match.Record.State, edited)));
            Play(3);
            int count = match.Record.History.Count;
            foreach (ClientGame page in pages.Append(full))
                Assert.Equal([count - 3, count - 2, count - 1], WebEffects.Latest(page.Record, null).Select(e => (int)e!["index"]!));
        }

        [Fact]
        public void EveryPlayersPageBuildsItsEffectsFromItsOwnViewOfTheGame()
        {
            // Four players' pages follow a match as the server feeds them: each its seat's view and a history with the
            // others' hidden cards redacted, which can't be taken back from the view (a steal whose card the seat's tracker
            // had worked out, then the moves before it). Every view after every move builds, with the effects of all its
            // latest moves, and a steal the seat took no part in flies face down
            SessionInfo admin = new("admin", "Admin", Role.Admin, null);
            int steals = 0;
            foreach (int seed in Enumerable.Range(1, 16))
            {
                Utils.Random.SeedCurrentThread(seed);
                using Match match = new(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human], valueNetAvailable: false);
                SessionInfo[] players = [.. Enumerable.Range(0, 4).Select(s => new SessionInfo($"player{s}", $"Player {s}", Role.Player, s))];
                ClientGame[] pages = [.. players.Select(_ => new ClientGame())];
                match.Published += (e, to) =>
                {
                    for (int s = 0; s < 4; s++) if (Match.IsFor(to, players[s])) pages[s].Apply(e);
                };
                for (int s = 0; s < 4; s++) pages[s].Apply(match.SnapshotFor(players[s]));

                Random random = new(seed);
                for (int move = 0; move < 500 && !match.Record.State.HasEnded; move++)
                {
                    GameState state = match.Record.State;
                    int acting = Enumerable.Range(0, 4).First(p => state.CanPlayerAct(p));
                    List<Action> legal = LegalActionProvider.GetActionsForState(state, (sbyte)acting);
                    Action next = legal[random.Next(legal.Count)];
                    match.Handle(admin, new PlayMove(next));
                    for (int s = 0; s < 4; s++)
                    {
                        JsonObject view = WebView.Build(pages[s], new WebViewer(Viewer: s, HumanSeat: s, Network: "Online"));
                        int history = pages[s].Record.History.Count;
                        JsonArray effects = view["effects"]!.AsArray();
                        Assert.Equal(Math.Min(WebEffects.Recent, history), effects.Count);
                        if (match.Record.History[^1].Action is RobberAction { TargetPlayerIndex: sbyte victim } robber && robber.History?.StolenCard is ResourceCardType
                            && s != victim && s != robber.PlayerIndex)
                        {
                            Assert.Equal("hidden", (string?)effects[^1]!["flights"]![0]!["card"]);
                            steals++;
                        }
                    }
                }
            }
            Assert.True(steals > 0);
        }

        [Fact]
        public void TheViewShowsAnotherPlayersDrawnCardFaceDown()
        {
            // A random game up to a development card another seat buys, followed by a client as the match would send it
            SnapshotEvent snapshot = (SnapshotEvent)Protocol.DeserializeEvent(File.ReadAllText(TestUtil.FixturePath("Web", "endgame.snapshot.json")));
            for (int seed = 1; seed < 50; seed++)
            {
                GameState start = HiddenInformationTests.NewGame(seed), state = new(start);
                Agents.Agent[] agents = TestUtil.RandomAgents();
                List<HistoryEntry> played = [];
                while (!state.HasEnded && played.Count < 3000)
                {
                    Action action = agents[TestUtil.ActingPlayer(state)].Act(state);
                    action.Apply(state);
                    played.Add(HistoryEntry.Of(action));
                    if (action is not BuyDevelopmentCardAction || action.PlayerIndex == 3) continue;

                    ClientGame game = new();
                    game.Apply(snapshot with { State = state, History = played, Redo = [], Start = start });
                    JsonArray effects = WebView.Build(game, new WebViewer(Viewer: 3, HumanSeat: 3, Network: "Local game"))["effects"]!.AsArray();
                    Assert.Equal("hiddenDev", (string?)effects[effects.Count - 1]!["flights"]![3]!["card"]);
                    Assert.Equal(WebEffects.Latest(game.Record, 3).ToJsonString(), effects.ToJsonString());
                    return;
                }
            }
            Assert.Fail("no game bought a development card");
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
