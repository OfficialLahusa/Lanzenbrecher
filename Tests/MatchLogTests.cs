using Common;
using Common.Serialization;
using Simulation;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The record of the rooms' games for the admins (MatchLog): each game's summary, who played it and its save file with
    /// the whole history, the names dropped after the player data's time while the game itself stays, the record read again
    /// after a restart (a game still running then counts as interrupted), the admins' list in pages, and the moves as the
    /// game's log reads them
    /// </summary>
    public class MatchLogTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "lanzenbrecher-matchlog-" + Guid.NewGuid().ToString("N"));
        private static readonly DateTime T0 = new(2026, 12, 8, 0, 12, 34, DateTimeKind.Utc);
        private static readonly SeatKind[] Seats = [SeatKind.Human, SeatKind.PIMCMedium, SeatKind.Human, SeatKind.PIMCMedium];
        private static readonly MatchPlayer[] Players = [new(0, "Ada Lovelace", false), new(2, "Bo of Discord", true)];
        private static readonly TimeSpan Month = TimeSpan.FromDays(30);

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        // A random game as a match's snapshot has it (the position and every move so far), with its start position
        private static (SnapshotEvent snapshot, GameState start) Game(int seed, int maxMoves = int.MaxValue)
        {
            TestUtil.Seed(seed);
            GameState state = TestUtil.NewGame();
            GameState start = new(state);
            List<Action> played = TestUtil.PlayRandomGame(state, maxActions: maxMoves);
            return (new SnapshotEvent(state, [.. played.Select(HistoryEntry.Of)], [], (SeatKind[])Seats.Clone(), PlaybackState.Default, AgentSettings.Default), start);
        }

        private static string Yaml(GameState state) => SaveFileSerializer.Serialize(new SaveFile(state, [], []));

        [Fact]
        public async Task AGameIsLoggedWithItsSummaryItsPlayersAndASaveFileWhoseHistoryLeadsBackToTheStart()
        {
            (SnapshotEvent game, GameState start) = Game(5);
            Assert.True(game.State.HasEnded);
            string id;
            await using (MatchLog log = new(_dir, Month))
            {
                id = log.Begin(T0, "K7QX4", discord: true, SeatKind.PIMCMedium, Seats, Players);
                log.Record(id, game, T0.AddMinutes(25), MatchLog.Abandoned);
                await log.FlushAsync();

                JsonObject list = log.List(null, 50, _ => false);
                JsonNode match = Assert.Single(list["matches"]!.AsArray())!;
                Assert.Equal(id, (string?)match["id"]);
                Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{4}$", id);
                Assert.StartsWith("20261208-001234-", id);
                Assert.Equal(T0, DateTime.Parse((string)match["started"]!).ToUniversalTime());
                Assert.Equal(T0.AddMinutes(25), DateTime.Parse((string)match["ended"]!).ToUniversalTime());
                // A game that reached its end counts as finished, whatever closed its room afterwards
                Assert.Equal(MatchLog.Finished, (string?)match["end"]);
                Assert.Equal(game.State.Turn.RoundCounter, (int?)match["rounds"]);
                Assert.Equal(game.State.Players.Select(p => (int)p.VictoryPoints.Total), match["points"]!.AsArray().Select(p => (int)p!));
                Assert.Equal(game.State.Turn.PlayerIndex, (int?)match["winner"]);
                Assert.Equal(game.History.Count, (int?)match["moves"]);
                Assert.Equal(["Human", "MCTS Medium", "Human", "MCTS Medium"], match["seats"]!.AsArray().Select(s => (string?)s));
                Assert.Equal("MCTS Medium", (string?)match["bots"]);
                Assert.True((bool)match["discord"]!);
                Assert.False((bool)match["live"]!);
                Assert.Equal("K7QX4", (string?)match["room"]);
                Assert.Equal([0, 2], match["players"]!.AsArray().Select(p => (int)p!["seat"]!));
                Assert.Equal(["Ada Lovelace", "Bo of Discord"], match["players"]!.AsArray().Select(p => (string?)p!["name"]));
                Assert.Equal([false, true], match["players"]!.AsArray().Select(p => (bool)p!["discord"]!));
                Assert.False((bool)list["more"]!);

                // The save file is the end position with every move, which taken back one by one lead to the start
                SaveFile save = SaveFileSerializer.Deserialize((await log.SaveText(id))!);
                Assert.Equal(Yaml(game.State), Yaml(save.GameState));
                Assert.Equal(game.History.Count, save.PlayedActions.Count);
                Assert.Empty(save.UndoHistory);
                GameState back = new(save.GameState);
                for (int i = save.PlayedActions.Count - 1; i >= 0; i--) save.PlayedActions[i].Revert(back);
                Assert.Equal(Yaml(start), Yaml(back));
            }
        }

        [Fact]
        public async Task TheGameItselfHoldsNoNamesAndNoRoomCodeOnlyThePlayersFileDoes()
        {
            (SnapshotEvent game, _) = Game(6, maxMoves: 200);
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            log.Record(id, game, T0.AddMinutes(3), null);
            await log.FlushAsync();

            string[] files = Directory.GetFiles(_dir, "*", SearchOption.AllDirectories);
            Assert.Equal(3, files.Length);
            string summary = Assert.Single(files, f => f.EndsWith($"{id}.json"));
            string players = Assert.Single(files, f => f.EndsWith($"{id}.players.json"));
            string save = Assert.Single(files, f => f.EndsWith($"{id}.yaml.gz"));
            // The month's folder, so a year of games doesn't crowd one folder
            Assert.Equal(Path.Combine(_dir, "2026-12"), Path.GetDirectoryName(summary));
            using (GZipStream unzip = new(File.OpenRead(save), CompressionMode.Decompress))
            using (StreamReader reader = new(unzip, Encoding.UTF8))
            {
                string yaml = await reader.ReadToEndAsync();
                Assert.Contains("PlayedActions", yaml);
                foreach (string personal in new[] { "Ada", "Lovelace", "Bo of Discord", "K7QX4" }) Assert.DoesNotContain(personal, yaml);
            }
            string summaryText = await File.ReadAllTextAsync(summary);
            foreach (string personal in new[] { "Ada", "Lovelace", "Bo of Discord", "K7QX4" }) Assert.DoesNotContain(personal, summaryText);
            string playersText = await File.ReadAllTextAsync(players);
            Assert.Contains("Ada Lovelace", playersText);
            Assert.Contains("K7QX4", playersText);
        }

        [Fact]
        public async Task AfterThePlayerDataTimeOnlyTheGameItselfStays()
        {
            (SnapshotEvent game, _) = Game(7, maxMoves: 100);
            DateTime ended = T0.AddMinutes(40);
            string id;
            await using (MatchLog log = new(_dir, Month))
            {
                id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
                log.Record(id, game, ended, MatchLog.Abandoned);
                await log.FlushAsync();

                // Kept up to the day: counted from the game's end, not its start
                Assert.Equal(0, log.Prune(T0 + Month + TimeSpan.FromMinutes(39)));
                await log.FlushAsync();
                Assert.NotNull(log.List(null, 10, _ => false)["matches"]![0]!["players"]);

                Assert.Equal(1, log.Prune(ended + Month + TimeSpan.FromSeconds(1)));
                await log.FlushAsync();
                JsonNode match = log.List(null, 10, _ => false)["matches"]![0]!;
                Assert.Null(match["players"]);
                Assert.Null(match["room"]);
                Assert.Equal(MatchLog.Abandoned, (string?)match["end"]);
                Assert.Equal(game.History.Count, (int?)match["moves"]);
                Assert.NotNull(await log.SaveText(id));
                Assert.Empty(Directory.GetFiles(_dir, "*.players.json", SearchOption.AllDirectories));
                // Pruning again finds nothing more
                Assert.Equal(0, log.Prune(ended + Month + TimeSpan.FromDays(1)));
            }

            // Read again from disk, the names are still gone and the game still there
            await using MatchLog again = new(_dir, Month);
            JsonNode reread = Assert.Single(again.List(null, 10, _ => false)["matches"]!.AsArray())!;
            Assert.Equal(id, (string?)reread["id"]);
            Assert.Null(reread["players"]);
            Assert.Equal(game.History.Count, (int?)reread["moves"]);
        }

        [Fact]
        public async Task ARestartReadsTheLogAgainAndAGameThatWasStillRunningCountsAsInterrupted()
        {
            (SnapshotEvent running, _) = Game(8, maxMoves: 150);
            (SnapshotEvent finished, _) = Game(9);
            string runningId, finishedId;
            await using (MatchLog log = new(_dir, Month))
            {
                finishedId = log.Begin(T0, "AAAAA", discord: false, SeatKind.PIMCEasy, Seats, Players);
                log.Record(finishedId, finished, T0.AddMinutes(30), MatchLog.Abandoned);
                runningId = log.Begin(T0.AddMinutes(1), "BBBBB", discord: false, SeatKind.PIMCHard, Seats, Players);
                log.Record(runningId, running, T0.AddMinutes(6), null);
                await log.FlushAsync();
                JsonNode live = log.List(null, 10, id => id == runningId)["matches"]![0]!;
                Assert.Equal(MatchLog.Running, (string?)live["end"]);
                Assert.Null(live["ended"]);
                Assert.True((bool)live["live"]!);
            }

            await using MatchLog again = new(_dir, Month);
            JsonArray matches = again.List(null, 10, _ => false)["matches"]!.AsArray();
            Assert.Equal([runningId, finishedId], matches.Select(m => (string?)m!["id"]));
            Assert.Equal(MatchLog.Interrupted, (string?)matches[0]!["end"]);
            // It ended when it was last saved, which is all the record knows
            Assert.Equal(T0.AddMinutes(6), DateTime.Parse((string)matches[0]!["ended"]!).ToUniversalTime());
            Assert.Equal(running.History.Count, (int?)matches[0]!["moves"]);
            Assert.Equal("BBBBB", (string?)matches[0]!["room"]);
            Assert.Equal(MatchLog.Finished, (string?)matches[1]!["end"]);
            // The change is on disk too: a third start reads it as interrupted, not running
            await again.FlushAsync();
            await using MatchLog third = new(_dir, Month);
            Assert.Equal(MatchLog.Interrupted, (string?)third.List(null, 10, _ => false)["matches"]![0]!["end"]);
        }

        [Fact]
        public async Task TheListComesNewestFirstInPages()
        {
            await using MatchLog log = new(_dir, Month);
            List<string> ids = [];
            for (int i = 0; i < 5; i++) ids.Add(log.Begin(T0.AddMinutes(i), $"CODE{i}", discord: false, SeatKind.PIMCEasy, Seats, Players));
            await log.FlushAsync();

            JsonObject first = log.List(null, 2, _ => false);
            Assert.Equal([ids[4], ids[3]], first["matches"]!.AsArray().Select(m => (string?)m!["id"]));
            Assert.True((bool)first["more"]!);
            JsonObject second = log.List(ids[3], 2, _ => false);
            Assert.Equal([ids[2], ids[1]], second["matches"]!.AsArray().Select(m => (string?)m!["id"]));
            Assert.True((bool)second["more"]!);
            JsonObject last = log.List(ids[1], 2, _ => false);
            Assert.Equal([ids[0]], last["matches"]!.AsArray().Select(m => (string?)m!["id"]));
            Assert.False((bool)last["more"]!);
            // Two games started in the same second still get their own records
            string twin = log.Begin(T0.AddMinutes(4), "TWINS", discord: false, SeatKind.PIMCEasy, Seats, Players);
            Assert.NotEqual(ids[4], twin);
            Assert.Equal(6, log.List(null, 50, _ => false)["matches"]!.AsArray().Count);
        }

        [Fact]
        public async Task ACheckpointOfARunningGameReplacesItsSaveFile()
        {
            (SnapshotEvent early, _) = Game(10, maxMoves: 10);
            (SnapshotEvent later, _) = Game(10, maxMoves: 40);
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            log.Record(id, early, T0.AddSeconds(30), null);
            log.Record(id, later, T0.AddSeconds(60), null);
            await log.FlushAsync();

            Assert.Equal(40, SaveFileSerializer.Deserialize((await log.SaveText(id))!).PlayedActions.Count);
            JsonNode match = log.List(null, 10, _ => true)["matches"]![0]!;
            Assert.Equal(40, (int?)match["moves"]);
            Assert.Equal(MatchLog.Running, (string?)match["end"]);
            Assert.Null(match["winner"]);
            Assert.Equal(T0.AddSeconds(60), DateTime.Parse((string)match["updated"]!).ToUniversalTime());
        }

        [Fact]
        public async Task AGameThatEndedStaysEndedWhenALateCheckpointComes()
        {
            (SnapshotEvent game, _) = Game(10, maxMoves: 30);
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            log.Record(id, game, T0.AddMinutes(2), MatchLog.ClosedByAdmin);
            // A checkpoint taken just before the room closed, which comes after its end
            log.Record(id, game, T0.AddMinutes(3), null);
            await log.FlushAsync();
            JsonNode match = log.List(null, 10, _ => false)["matches"]![0]!;
            Assert.Equal(MatchLog.ClosedByAdmin, (string?)match["end"]);
            Assert.Equal(T0.AddMinutes(2), DateTime.Parse((string)match["ended"]!).ToUniversalTime());
        }

        [Fact]
        public async Task AFinishedGameKeepsItsEndWhenItsRoomSavesItAgainLater()
        {
            (SnapshotEvent game, _) = Game(5);
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            log.Record(id, game, T0.AddMinutes(20), null);
            // Its room goes back to the lobby half an hour later, which saves it once more
            log.Record(id, game, T0.AddMinutes(50), MatchLog.Abandoned);
            await log.FlushAsync();
            JsonNode match = log.List(null, 10, _ => false)["matches"]![0]!;
            Assert.Equal(MatchLog.Finished, (string?)match["end"]);
            Assert.Equal(T0.AddMinutes(20), DateTime.Parse((string)match["ended"]!).ToUniversalTime());
        }

        [Fact]
        public async Task FilesOfNoKnownGameGoOnceTheyAreAsOldAsThePlayerData()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "2026-11"));
            string orphan = Path.Combine(_dir, "2026-11", "20261101-101010-1234.players.json");
            string half = Path.Combine(_dir, "2026-11", "20261101-101010-5678.json.tmp");
            string recent = Path.Combine(_dir, "2026-11", "20261130-101010-1234.players.json");
            foreach (string file in new[] { orphan, half, recent }) await File.WriteAllTextAsync(file, "{\"room\": \"K7QX4\", \"players\": []}");
            File.SetLastWriteTimeUtc(orphan, T0 - Month - TimeSpan.FromDays(1));
            File.SetLastWriteTimeUtc(half, T0 - Month - TimeSpan.FromDays(1));
            File.SetLastWriteTimeUtc(recent, T0 - TimeSpan.FromDays(3));
            await using MatchLog log = new(_dir, Month);
            log.Prune(T0);
            await log.FlushAsync();
            Assert.False(File.Exists(orphan));
            Assert.False(File.Exists(half));
            // Younger than the player data's time it stays (its summary may still be on its way)
            Assert.True(File.Exists(recent));
        }

        [Fact]
        public async Task NamesThatArentTheLogsOwnRecordsFindNothing()
        {
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            await log.FlushAsync();
            Assert.Null(await log.SaveText("../../server.json"));
            Assert.Null(await log.SaveText("20261208-001234-zzzz"));
            Assert.Null(await log.SaveText("20261208-001234-abcd"));
            // A game begun but not yet saved has no save file yet
            Assert.Null(await log.SaveText(id));
            Assert.Null(await log.LinesAsync("..\\x"));
        }

        [Fact]
        public async Task TheMovesReadAsTheGamesLog()
        {
            (SnapshotEvent game, _) = Game(11);
            await using MatchLog log = new(_dir, Month);
            string id = log.Begin(T0, "K7QX4", discord: false, SeatKind.PIMCEasy, Seats, Players);
            log.Record(id, game, T0.AddMinutes(20), MatchLog.Abandoned);
            await log.FlushAsync();

            JsonArray lines = (await log.LinesAsync(id))!;
            string text = string.Join("\n", lines.Select(l => l!["wrapped"] is JsonNode w ? (string)w! : l["segments"] is JsonArray s ? string.Concat(s.Select(p => (string)p![0]!)) : ""));
            Assert.Contains("Round 0", text);
            Assert.Contains($"Round {game.State.Turn.RoundCounter}", text);
            Assert.Contains("rolled", text);
            Assert.Contains("won", text);
            Assert.DoesNotContain("Could not rebuild", text);
        }
    }
}
