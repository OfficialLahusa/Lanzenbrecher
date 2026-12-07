using Common;
using Common.Serialization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Simulation
{
    /// <summary>
    /// Someone who played a logged game: the seat, the name they played under and whether they came through Discord
    /// </summary>
    public sealed record MatchPlayer(int Seat, string Name, bool Discord);

    /// <summary>
    /// The record of the rooms' games for the admins: every game from its start, saved again now and then while it runs and
    /// once more when it ends, so an admin can list them and open any game's last position with its whole history in the
    /// C# client. Each game has three files in a folder per month, named by the game's ID (its start time to the millisecond
    /// and a random hex digit):
    ///
    /// - ID.json, the game itself without anything personal: start, end and how it ended, the seats' kinds, rounds, points
    ///   and winner, kept for good
    /// - ID.players.json, who played it (the names and whether they came through Discord) and the room's code, deleted once
    ///   the game ended longer ago than the player data's time
    /// - ID.yaml.gz, the save file (the position and every move, which hold no names), kept for good
    ///
    /// The files are written one at a time on a writer of their own, each as a new file moved over the old one, so a game's
    /// files are never half written and the rooms never wait for the disk. Thread-safe.
    /// </summary>
    public sealed partial class MatchLog : IAsyncDisposable
    {
        /// <summary>
        /// How a game ended: still running, played to its end, left before its end (its room closed: everyone gone or
        /// gone back), closed by an admin, stopped with the server, or found running when the server started (it stopped
        /// without saying so)
        /// </summary>
        public const string Running = "running", Finished = "finished", Abandoned = "abandoned", ClosedByAdmin = "admin", Stopped = "stopped",
            Interrupted = "interrupted";

        private sealed class Item(string id, JsonObject summary, JsonObject? players)
        {
            public string Id { get; } = id;
            // The game without anything personal, as ID.json has it
            public JsonObject Summary { get; } = summary;
            // The room's code and who played, as ID.players.json has it, until they are deleted
            public JsonObject? Players { get; set; } = players;
        }

        private readonly string _dir;
        private readonly TimeSpan _playerData;
        private readonly object _lock = new();
        // Every game by ID, which sorts by start time
        private readonly SortedDictionary<string, Item> _items = new(StringComparer.Ordinal);
        private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writer;

        [GeneratedRegex(@"^\d{8}-\d{6}-[0-9a-f]{4}$")]
        private static partial Regex IdPattern();

        /// <param name="directory">The folder of the record (made if missing)</param>
        /// <param name="playerData">How long after a game's end who played it is kept</param>
        public MatchLog(string directory, TimeSpan playerData)
        {
            _dir = Path.GetFullPath(directory);
            _playerData = playerData;
            Directory.CreateDirectory(_dir);
            Load();
            _writer = Task.Run(WriteLoopAsync);
        }

        // Reads the record from disk: a game still running then ended when it was last saved (the server stopped without
        // saying so), which goes back to disk at once
        private void Load()
        {
            foreach (string file in Directory.EnumerateFiles(_dir, "*.json", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".players.json", StringComparison.Ordinal)) continue;
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject summary || (string?)summary["id"] is not string id || !IdPattern().IsMatch(id)
                        || Path.GetFileName(file) != $"{id}.json")
                        continue;
                    string playersFile = PathOf(id, ".players.json");
                    JsonObject? players = null;
                    try
                    {
                        players = File.Exists(playersFile) ? JsonNode.Parse(File.ReadAllText(playersFile)) as JsonObject : null;
                    }
                    catch (Exception e)
                    {
                        // Who played can't be read: the game counts without them, and the file goes with the next pruning
                        Console.WriteLine($"Match log: could not read who played {id}: {e.Message}");
                    }
                    if ((string?)summary["end"] == Running)
                    {
                        summary["end"] = Interrupted;
                        summary["ended"] = summary["updated"]?.DeepClone();
                        Queue(WriteText(PathOf(id, ".json"), summary.ToJsonString()));
                    }
                    _items[id] = new Item(id, summary, players);
                }
                catch (Exception e)
                {
                    // A file that doesn't read is left as it is, the others still count
                    Console.WriteLine($"Match log: could not read {Path.GetFileName(file)}: {e.Message}");
                }
            }
        }

        // A game's file: the folder of its month (from the ID's date), the ID and the kind
        private string PathOf(string id, string extension) => Path.Combine(_dir, $"{id[..4]}-{id[4..6]}", id + extension);

        /// <summary>
        /// Starts the record of a game: its summary and who plays it, written at once. The game's ID
        /// </summary>
        public string Begin(DateTime now, string room, bool discord, SeatKind bots, SeatKind[] seats, IReadOnlyList<MatchPlayer> players,
            (uint seed, bool centerDesert)? map = null)
        {
            JsonObject summary, people;
            string id;
            lock (_lock)
            {
                // The start to the millisecond and a random hex digit, so the IDs sort by start (two games started in the
                // same millisecond in either order); in the unlikely case that all sixteen are taken, four random digits
                int tries = 0;
                do id = ++tries <= 32
                    ? $"{now:yyyyMMdd-HHmmss-fff}{RandomNumberGenerator.GetInt32(16):x}"
                    : $"{now:yyyyMMdd-HHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";
                while (_items.ContainsKey(id));
                summary = new JsonObject
                {
                    ["id"] = id,
                    ["version"] = 1,
                    ["started"] = Time(now),
                    ["updated"] = Time(now),
                    ["ended"] = null,
                    ["end"] = Running,
                    ["discord"] = discord,
                    ["bots"] = Seats.Name(bots),
                    // The map's seed (MapGenerator.GenerateSeededClassic) and desert, when the game had one
                    ["seed"] = map?.seed,
                    ["centerDesert"] = map?.centerDesert,
                    ["seats"] = new JsonArray([.. seats.Select(k => (JsonNode)Seats.Name(k))]),
                    ["rounds"] = 0,
                    ["points"] = new JsonArray([.. seats.Select(_ => (JsonNode)0)]),
                    ["winner"] = null,
                    ["moves"] = 0,
                };
                people = new JsonObject
                {
                    ["id"] = id,
                    ["room"] = room,
                    ["players"] = new JsonArray([.. players.OrderBy(p => p.Seat).Select(p => (JsonNode)new JsonObject { ["seat"] = p.Seat, ["name"] = p.Name, ["discord"] = p.Discord })]),
                };
                _items[id] = new Item(id, summary, people);
                // The summary first: a players file without one would never be found again to be deleted
                Queue(WriteText(PathOf(id, ".json"), summary.ToJsonString()));
                Queue(WriteText(PathOf(id, ".players.json"), people.ToJsonString()));
            }
            return id;
        }

        /// <summary>
        /// Saves a game's position and history (the snapshot is the log's own from here on) with what it says: the rounds,
        /// points, moves and, once the game has ended, the winner. A game that reached its end counts as finished whatever
        /// ended it; otherwise end says how it ended, or null while it runs
        /// </summary>
        public void Record(string id, SnapshotEvent snapshot, DateTime now, string? end)
        {
            GameState state = snapshot.State;
            if (state.HasEnded) end = Finished;
            end ??= Running;
            lock (_lock)
            {
                if (!_items.TryGetValue(id, out Item? item)) return;
                JsonObject summary = item.Summary;
                // A checkpoint taken before the game's end may come after it: the end stays
                if (end == Running && (string?)summary["end"] != Running) return;
                summary["updated"] = Time(now);
                // The end stays when the game is saved again later (its room going back to the lobby or closing)
                summary["ended"] = end == Running ? null : summary["ended"]?.DeepClone() ?? Time(now);
                summary["end"] = end;
                summary["rounds"] = state.Turn.RoundCounter;
                summary["points"] = new JsonArray([.. state.Players.Select(p => (JsonNode)(int)p.VictoryPoints.Total)]);
                summary["winner"] = state.HasEnded ? state.Turn.PlayerIndex : null;
                summary["moves"] = snapshot.History.Count;
                string text = summary.ToJsonString();
                // The save file first: a summary never names more moves than its save file has
                Queue(() => WriteSave(PathOf(id, ".yaml.gz"), snapshot));
                Queue(WriteText(PathOf(id, ".json"), text));
            }
        }

        /// <summary>
        /// Deletes who played the games that ended longer ago than the player data's time (a running game keeps them), and
        /// files of that age that belong to no game the log knows (a players file whose summary never got written, a file
        /// left half written). How many games lost who played them
        /// </summary>
        public int Prune(DateTime now)
        {
            int pruned = 0;
            foreach (string file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                bool stray = name.EndsWith(".tmp", StringComparison.Ordinal);
                if (name.EndsWith(".players.json", StringComparison.Ordinal))
                {
                    string id = name[..^".players.json".Length];
                    lock (_lock) stray = !_items.TryGetValue(id, out Item? known) || known.Players == null;
                }
                if (!stray || now - File.GetLastWriteTimeUtc(file) <= _playerData) continue;
                Queue(() =>
                {
                    File.Delete(file);
                    return Task.CompletedTask;
                });
            }
            lock (_lock)
            {
                foreach (Item item in _items.Values)
                {
                    if (item.Players == null || (string?)item.Summary["end"] == Running) continue;
                    DateTime ended = DateTime.Parse((string?)item.Summary["ended"] ?? (string)item.Summary["updated"]!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                    if (now - ended <= _playerData) continue;
                    item.Players = null;
                    string file = PathOf(item.Id, ".players.json");
                    Queue(() =>
                    {
                        File.Delete(file);
                        return Task.CompletedTask;
                    });
                    pruned++;
                }
            }
            return pruned;
        }

        /// <summary>
        /// The admins' list, newest first: up to limit games started before the one named (or the newest), each with its
        /// summary, whether it runs now, and the room's code and who played while they are kept (null after). Whether more
        /// come after them
        /// </summary>
        public JsonObject List(string? before, int limit, Func<string, bool> isLive)
        {
            JsonArray matches = [];
            bool more = false;
            lock (_lock)
            {
                foreach (Item item in _items.Values.Reverse())
                {
                    if (before != null && string.CompareOrdinal(item.Id, before) >= 0) continue;
                    if (matches.Count == limit)
                    {
                        more = true;
                        break;
                    }
                    JsonObject match = (JsonObject)item.Summary.DeepClone();
                    match["live"] = isLive(item.Id);
                    match["room"] = item.Players?["room"]?.DeepClone();
                    match["players"] = item.Players?["players"]?.DeepClone();
                    matches.Add(match);
                }
            }
            return new JsonObject { ["matches"] = matches, ["more"] = more, ["playerDataDays"] = _playerData.TotalDays };
        }

        /// <summary>
        /// Whether the record has a game of this ID
        /// </summary>
        public bool Has(string id)
        {
            lock (_lock) return _items.ContainsKey(id);
        }

        /// <summary>
        /// A game's save file as the C# client loads it (after every save asked for so far), or null if there is no game of
        /// this ID or it has no save file yet
        /// </summary>
        public async Task<string?> SaveText(string id)
        {
            if (!IdPattern().IsMatch(id) || !Has(id)) return null;
            await FlushAsync();
            string file = PathOf(id, ".yaml.gz");
            if (!File.Exists(file)) return null;
            await using GZipStream unzip = new(File.OpenRead(file), CompressionMode.Decompress);
            using StreamReader reader = new(unzip, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        /// <summary>
        /// A game's moves as the game's log shows them to an admin (everything, nothing hidden), or null without a save file
        /// </summary>
        public async Task<JsonArray?> LinesAsync(string id) => await SaveText(id) is string text ? Lines(text) : null;

        /// <summary>
        /// The log of a save file's game, as WebView.LogView builds it for someone who sees everything
        /// </summary>
        public static JsonArray Lines(string saveText)
        {
            SaveFile save = SaveFileSerializer.Deserialize(saveText);
            ClientGame game = new();
            game.Apply(new SnapshotEvent(save.GameState, [.. save.PlayedActions.Select(HistoryEntry.Of)], [.. save.UndoHistory.Select(HistoryEntry.Of)],
                [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human], PlaybackState.Default, AgentSettings.Default));
            return WebView.LogView(game, null);
        }

        /// <summary>
        /// Waits until every write asked for so far is done
        /// </summary>
        public Task FlushAsync()
        {
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_work.Writer.TryWrite(() =>
            {
                done.SetResult();
                return Task.CompletedTask;
            }))
                done.SetResult();
            return done.Task;
        }

        public async ValueTask DisposeAsync()
        {
            _work.Writer.TryComplete();
            await _writer;
        }

        private static string Time(DateTime time) => time.ToUniversalTime().ToString("O");

        private void Queue(Func<Task> work) => _work.Writer.TryWrite(work);

        private static Func<Task> WriteText(string path, string text) => () => WriteFileAsync(path, Encoding.UTF8.GetBytes(text));

        /// <summary>
        /// The save file of a match's snapshot, as the C# client loads it: the position, the moves since the last edit and
        /// the moves to redo
        /// </summary>
        public static string SaveTextOf(SnapshotEvent snapshot)
        {
            GameRecord record = new(snapshot.State);
            record.Reset(snapshot.State, snapshot.History, snapshot.Redo);
            return SaveFileSerializer.Serialize(new SaveFile(record.State, record.ActionsSinceLastEdit(), record.RedoActionsUntilEdit()));
        }

        // The save file of a snapshot, made on the writer (the YAML of a long game takes a while), gzipped
        private static async Task WriteSave(string path, SnapshotEvent snapshot)
        {
            string yaml = SaveTextOf(snapshot);
            using MemoryStream zipped = new();
            using (GZipStream zip = new(zipped, CompressionLevel.Optimal, leaveOpen: true))
                zip.Write(Encoding.UTF8.GetBytes(yaml));
            await WriteFileAsync(path, zipped.ToArray());
        }

        // A file written whole beside its place, then moved over it
        private static async Task WriteFileAsync(string path, byte[] content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, content);
            File.Move(temp, path, true);
        }

        private async Task WriteLoopAsync()
        {
            await foreach (Func<Task> work in _work.Reader.ReadAllAsync())
            {
                try
                {
                    await work();
                }
                catch (Exception e)
                {
                    // A write that failed (a full disk) is reported; the rooms go on, and the next save tries again
                    Console.WriteLine($"Match log: {e.Message}");
                }
            }
        }
    }
}
