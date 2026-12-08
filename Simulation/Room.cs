using System.Security.Cryptography;

namespace Simulation
{
    public enum RoomPhase { Lobby, Playing }

    /// <summary>
    /// How long a room waits for members who closed their page: in the lobby (and for watchers) before they leave, during
    /// a game before a bot stands in for their seat and before the host's role passes on. When the game waits on that seat
    /// (its turn), a bot comes after the turn's grace, so the others don't wait long for someone who left
    /// </summary>
    public sealed record RoomRules(TimeSpan LobbyGrace, TimeSpan GameGrace)
    {
        public TimeSpan TurnGrace { get; init; } = TimeSpan.FromSeconds(20);

        /// <summary>
        /// How long a second of the decision time lasts (shorter in tests)
        /// </summary>
        public TimeSpan DecisionUnit { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How long a room without a game (in its lobby, or after its game ended) stays open without anything happening, and
        /// how long before that it says so
        /// </summary>
        public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(30);
        public TimeSpan StaleWarning { get; init; } = TimeSpan.FromMinutes(5);

        public static readonly RoomRules Default = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// Someone in a room: a browser guest ("guest:" and the hash of the secret their page keeps) or a Discord user
    /// ("discord:" and the user's ID), known to the others by a random ID
    /// </summary>
    public sealed class RoomMember
    {
        public required string Id { get; init; }
        public required string Identity { get; init; }
        public required string Name { get; set; }
        public int? Seat { get; internal set; }
        public int Connections { get; internal set; }
        // When the last of the member's pages closed, while none is open
        public DateTime? GoneSince { get; internal set; }
        // A bot took the member's seat in the game while they were gone: it keeps it until they return
        public bool BotStandsIn { get; internal set; }

        public bool Discord => Identity.StartsWith("discord:", StringComparison.Ordinal);
    }

    /// <summary>
    /// A room of the public server: a lobby where the first four who come take the seats and the rest watch, and whoever
    /// opened it (the host) picks the bots for the empty seats, starts the game, locks the room or removes someone. Then the
    /// game, where a bot stands in for a player who is gone and hands the seat back when they return, and back to the lobby
    /// for the next one. Only the state: the server holds the match, applies the seats it asks for (DesiredSeats) and calls
    /// Tick now and then. The time comes from outside, so the rules can be checked without waiting. Thread-safe.
    /// </summary>
    public sealed class Room
    {
        public const int SeatCount = 4, MaxMembers = 16, MaxNameLength = 24;

        /// <summary>
        /// The bots a host can pick: the fair ones, which see what a player sees
        /// </summary>
        public static readonly SeatKind[] BotLevels = [SeatKind.PIMCEasy, SeatKind.PIMCMedium, SeatKind.PIMCHard];

        private readonly object _lock = new();
        private readonly RoomRules _rules;
        private readonly List<RoomMember> _members = [];
        private readonly HashSet<string> _kicked = [];
        // When the room last had nobody connected: its creation, or the last page closing
        private DateTime _emptySince;
        // When something last happened (a member's command, a chat line, someone joining, a game running), and when the room
        // closes once it said so
        private DateTime _activity;
        private DateTime? _closesAt;

        public string Code { get; }

        /// <summary>
        /// The Discord activity instance the room belongs to, or null for a room opened in a browser
        /// </summary>
        public string? InstanceId { get; }

        public RoomPhase Phase { get; private set; } = RoomPhase.Lobby;
        public SeatKind Bots { get; private set; }

        /// <summary>
        /// The map its games are played on: a seed (MapGenerator.GenerateSeededClassic, which the page previews by itself) and
        /// whether the desert lies in the center
        /// </summary>
        public uint MapSeed { get; private set; }
        public bool CenterDesert { get; private set; }

        /// <summary>
        /// The decision times a host may set (seconds, 0 for no limit): how long a player the game waits on has for each
        /// decision before the room's bot moves for them
        /// </summary>
        public static readonly int[] DecisionTimes = [0, 15, 30, 60, 120];
        public int DecisionSeconds { get; private set; }
        public bool Locked { get; private set; }
        public string? HostId { get; private set; }

        /// <summary>
        /// Listed on the start pages while a newcomer can take a seat in its lobby (the host's choice, or the admin's who
        /// opened it)
        /// </summary>
        public bool Public { get; private set; }

        /// <summary>
        /// Opened by an admin, with nobody in it at first: the first who comes hosts it, it doesn't close for being empty, and
        /// an admin may start it with bots only
        /// </summary>
        public bool AdminMade { get; }

        /// <summary>
        /// Counts the changes, so a page gets a new lobby view only when something changed
        /// </summary>
        public int Version { get; private set; }

        /// <param name="map">The map chosen before the room opened, or null for a random seed</param>
        /// <param name="admin">Opened by an admin (AdminMade)</param>
        /// <param name="isPublic">Listed from the start (Public)</param>
        /// <param name="decisionSeconds">The decision time from the start, one of DecisionTimes</param>
        public Room(string code, string? instanceId, SeatKind bots, RoomRules rules, DateTime now, (uint seed, bool centerDesert)? map = null,
            bool admin = false, bool isPublic = false, int decisionSeconds = 0)
        {
            if (!BotLevels.Contains(bots)) throw new ArgumentException($"{bots} is no bot a room can have.", nameof(bots));
            if (!DecisionTimes.Contains(decisionSeconds)) throw new ArgumentException($"{decisionSeconds} s is no decision time a room can have.", nameof(decisionSeconds));
            Code = code;
            InstanceId = instanceId;
            Bots = bots;
            AdminMade = admin;
            Public = isPublic;
            DecisionSeconds = decisionSeconds;
            (MapSeed, CenterDesert) = map ?? (BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)), false);
            _rules = rules;
            _emptySince = now;
            _activity = now;
        }

        public IReadOnlyList<RoomMember> Members
        {
            get { lock (_lock) return _members.ToList(); }
        }

        /// <summary>
        /// Lets someone in, or back in with the same identity (keeping their seat, taking the new name). A newcomer takes the
        /// first free seat in the lobby and watches otherwise, or watches anyway if they came to (a watch link). Refused for
        /// someone the host removed, and for newcomers to a locked or full room.
        /// </summary>
        public (RoomMember? member, string? refusal) Join(string identity, string name, DateTime now, bool watch = false)
        {
            lock (_lock)
            {
                if (_kicked.Contains(identity)) return (null, "The host removed you from this game.");
                string clean = ServerConfig.CleanLabel(name, MaxNameLength);
                if (clean.Length == 0) clean = "Guest";

                if (_members.Find(m => m.Identity == identity) is RoomMember known)
                {
                    known.Name = clean;
                    Version++;
                    return (known, null);
                }
                if (Locked) return (null, "This game is locked.");
                if (_members.Count >= MaxMembers) return (null, "This game is full.");

                RoomMember member = new()
                {
                    Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
                    Identity = identity,
                    Name = clean,
                    Seat = Phase == RoomPhase.Lobby && !watch ? FreeSeat() : null,
                    GoneSince = now,
                };
                _members.Add(member);
                HostId ??= member.Id;
                Version++;
                return (member, null);
            }
        }

        public void Connected(RoomMember member)
        {
            lock (_lock)
            {
                member.Connections++;
                member.GoneSince = null;
                member.BotStandsIn = false;
                Version++;
            }
        }

        public void Disconnected(RoomMember member, DateTime now)
        {
            lock (_lock)
            {
                member.Connections = Math.Max(0, member.Connections - 1);
                if (member.Connections == 0)
                {
                    member.GoneSince = now;
                    if (!_members.Any(m => m.Connections > 0)) _emptySince = now;
                }
                Version++;
            }
        }

        /// <summary>
        /// Moves a member to a free seat, in the lobby
        /// </summary>
        public string? TakeSeat(string memberId, int seat)
        {
            lock (_lock)
            {
                if (Find(memberId) is not RoomMember member) return "You aren't in this game.";
                if (Phase != RoomPhase.Lobby) return "Seats change in the lobby only.";
                if (seat is < 0 or >= SeatCount) return "There is no such seat.";
                if (_members.Any(m => m.Seat == seat && m != member)) return "That seat is taken.";
                member.Seat = seat;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// Leaves a member's seat to watch, in the lobby
        /// </summary>
        public string? Watch(string memberId)
        {
            lock (_lock)
            {
                if (Find(memberId) is not RoomMember member) return "You aren't in this game.";
                if (Phase != RoomPhase.Lobby) return "Seats change in the lobby only.";
                member.Seat = null;
                Version++;
                return null;
            }
        }

        public string? SetBots(string memberId, SeatKind bots)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                if (Phase != RoomPhase.Lobby) return "The bots are chosen in the lobby.";
                if (!BotLevels.Contains(bots)) return "There is no such bot.";
                Bots = bots;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// The server's change of the bots (an admin switched their level off), in the lobby and during a game, whose bot
        /// seats then follow (DesiredSeats). Whether anything changed
        /// </summary>
        public bool ChangeBots(SeatKind bots)
        {
            if (!BotLevels.Contains(bots)) throw new ArgumentException($"{bots} is no bot a room can have.", nameof(bots));
            lock (_lock)
            {
                if (Bots == bots) return false;
                Bots = bots;
                Version++;
                return true;
            }
        }

        /// <summary>
        /// The host's decision time for the next game (one of DecisionTimes), in the lobby
        /// </summary>
        public string? SetDecisionTime(string memberId, int seconds)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                if (Phase != RoomPhase.Lobby) return "The decision time is chosen in the lobby.";
                if (!DecisionTimes.Contains(seconds)) return "There is no such decision time.";
                DecisionSeconds = seconds;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// The host's map for the next game, in the lobby
        /// </summary>
        public string? SetMap(string memberId, uint seed, bool centerDesert)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                if (Phase != RoomPhase.Lobby) return "The map is chosen in the lobby.";
                MapSeed = seed;
                CenterDesert = centerDesert;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// The host lists the game on the start pages, or not any more
        /// </summary>
        public string? SetPublic(string memberId, bool listed)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                Public = listed;
                Version++;
                return null;
            }
        }

        public string? SetLocked(string memberId, bool locked)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                Locked = locked;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// Removes a member for good: their seat frees up (a bot takes it during a game), and they can't come back
        /// </summary>
        public string? Kick(string memberId, string targetId)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                if (targetId == memberId) return "You can't remove yourself.";
                if (Find(targetId) is not RoomMember target) return "There is nobody like that in this game.";
                _members.Remove(target);
                _kicked.Add(target.Identity);
                Version++;
                return null;
            }
        }

        /// <summary>
        /// Starts the game: the seats with a member are played by them, the others by the room's bots
        /// </summary>
        public (SeatKind[]? seats, string? refusal) Start(string memberId)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return (null, refusal);
                if (Phase == RoomPhase.Lobby && !_members.Any(m => m.Seat != null)) return (null, "Somebody needs to take a seat first.");
                return StartLocked();
            }
        }

        /// <summary>
        /// An admin starts the game, also with nobody seated (bots only): the seats with a member are played by them
        /// </summary>
        public (SeatKind[]? seats, string? refusal) StartByAdmin()
        {
            lock (_lock) return StartLocked();
        }

        private (SeatKind[]? seats, string? refusal) StartLocked()
        {
            if (Phase != RoomPhase.Lobby) return (null, "The game is already running.");
            Phase = RoomPhase.Playing;
            foreach (RoomMember m in _members) m.BotStandsIn = false;
            Version++;
            return (SeatsLocked(_ => true), null);
        }

        /// <summary>
        /// Back to the lobby after a start whose game couldn't be made (the server's side failed, not the host)
        /// </summary>
        public void CancelStart()
        {
            lock (_lock)
            {
                Phase = RoomPhase.Lobby;
                Version++;
            }
        }

        /// <summary>
        /// Back to the lobby once the game has ended, with everyone in the seats they had
        /// </summary>
        public string? BackToLobby(string memberId, bool gameEnded)
        {
            lock (_lock)
            {
                if (HostOnly(memberId) is string refusal) return refusal;
                if (Phase != RoomPhase.Playing) return "There is no game running.";
                if (!gameEnded) return "The game hasn't ended yet.";
                Phase = RoomPhase.Lobby;
                Version++;
                return null;
            }
        }

        /// <summary>
        /// Who plays each seat now: its member, or the room's bots for an empty seat and, during a game, for a member gone
        /// longer than the grace: the game's, or the turn's for a seat the game waits on (never longer than the game's). A bot
        /// that took a seat keeps it until its member returns, also once the game no longer waits on it
        /// </summary>
        public SeatKind[] DesiredSeats(DateTime now, IReadOnlyCollection<int>? waitingOn = null)
        {
            TimeSpan Grace(RoomMember m) => m.Seat is int seat && waitingOn?.Contains(seat) == true && _rules.TurnGrace < _rules.GameGrace ? _rules.TurnGrace : _rules.GameGrace;
            lock (_lock)
            {
                return SeatsLocked(m =>
                {
                    if (m.GoneSince is not DateTime gone) return true;
                    if (Phase == RoomPhase.Playing && !m.BotStandsIn && now - gone > Grace(m))
                    {
                        m.BotStandsIn = true;
                        Version++;
                    }
                    return !m.BotStandsIn && now - gone <= Grace(m);
                });
            }
        }

        private SeatKind[] SeatsLocked(Func<RoomMember, bool> plays)
        {
            SeatKind[] seats = new SeatKind[SeatCount];
            for (int seat = 0; seat < SeatCount; seat++)
                seats[seat] = _members.Any(m => m.Seat == seat && plays(m)) ? SeatKind.Human : Bots;
            return seats;
        }

        /// <summary>
        /// Lets members go who are gone longer than the grace (in the lobby everyone, during a game the watchers: a seat
        /// stays its player's until the lobby), and passes the host's role to the first member still there once the host is
        /// gone. Returns whether anything changed.
        /// </summary>
        public bool Tick(DateTime now)
        {
            lock (_lock)
            {
                int removed = _members.RemoveAll(m => m.GoneSince is DateTime gone && now - gone > _rules.LobbyGrace
                    && (Phase == RoomPhase.Lobby || m.Seat == null));

                bool hostChanged = false;
                RoomMember? host = HostId != null ? Find(HostId) : null;
                TimeSpan hostGrace = Phase == RoomPhase.Lobby ? _rules.LobbyGrace : _rules.GameGrace;
                if (host == null || host.GoneSince is DateTime hostGone && now - hostGone > hostGrace)
                {
                    string? next = _members.Find(m => m.Connections > 0)?.Id ?? host?.Id ?? _members.FirstOrDefault()?.Id;
                    hostChanged = next != HostId;
                    HostId = next;
                }
                if (removed > 0 || hostChanged) Version++;
                return removed > 0 || hostChanged;
            }
        }

        /// <summary>
        /// Something happened in the room: its clock for closing starts over, and a notice that it closes goes
        /// </summary>
        public void Touch(DateTime now)
        {
            lock (_lock)
            {
                _activity = now;
                if (_closesAt == null) return;
                _closesAt = null;
                Version++;
            }
        }

        /// <summary>
        /// Whether a room without a game (waiting: in its lobby or after its game ended) has been quiet for too long and closes,
        /// and else how many seconds it has left once it is close to that (the first time a new view, for the pages' notice).
        /// A running game counts as something happening
        /// </summary>
        public (bool close, double? closesIn) CheckStale(DateTime now, bool waiting, TimeSpan after, TimeSpan warning)
        {
            lock (_lock)
            {
                if (!waiting)
                {
                    _activity = now;
                    if (_closesAt != null)
                    {
                        _closesAt = null;
                        Version++;
                    }
                    return (false, null);
                }
                TimeSpan quiet = now - _activity;
                if (quiet > after) return (true, null);
                if (quiet < after - warning) return (false, null);
                if (_closesAt == null)
                {
                    _closesAt = _activity + after;
                    Version++;
                }
                return (false, (_closesAt.Value - now).TotalSeconds);
            }
        }

        /// <summary>
        /// The seconds until the room closes, once it said so; null otherwise
        /// </summary>
        public double? ClosesIn(DateTime now)
        {
            lock (_lock) return _closesAt is DateTime at ? Math.Max(0, (at - now).TotalSeconds) : null;
        }

        /// <summary>
        /// Whether nobody has been connected for the given time
        /// </summary>
        public bool IsIdle(DateTime now, TimeSpan idle)
        {
            lock (_lock) return !_members.Any(m => m.Connections > 0) && now - _emptySince > idle;
        }

        private RoomMember? Find(string memberId) => _members.Find(m => m.Id == memberId);

        /// <summary>
        /// Whether the room has players (members in seats) and none of them has a page open: watchers don't count, and a
        /// game of bots only (an admin's start) has no players to be away
        /// </summary>
        public bool PlayersAway
        {
            get { lock (_lock) return _members.Any(m => m.Seat != null) && !_members.Any(m => m.Seat != null && m.Connections > 0); }
        }

        /// <summary>
        /// Whether the one with this identity hosts the room now (also while gone, until the host's role passes on)
        /// </summary>
        public bool IsHostedBy(string identity)
        {
            lock (_lock) return HostId != null && Find(HostId)?.Identity == identity;
        }

        private string? HostOnly(string memberId)
        {
            if (Find(memberId) == null) return "You aren't in this game.";
            return memberId == HostId ? null : "Only the host can do that.";
        }

        private int? FreeSeat()
        {
            for (int seat = 0; seat < SeatCount; seat++)
                if (!_members.Any(m => m.Seat == seat)) return seat;
            return null;
        }
    }
}
