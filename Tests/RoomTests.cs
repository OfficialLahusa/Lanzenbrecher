using Simulation;

namespace Tests
{
    /// <summary>
    /// The rooms of the public server (Room, RoomCodes): invite codes, the lobby's seats and its host, the start with bots,
    /// members who leave and come back, and the bots standing in for a player who is gone. The room is a plain state with
    /// the time passed in, so every rule is checked without a server.
    /// </summary>
    public class RoomTests
    {
        private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        private static readonly RoomRules Rules = new(LobbyGrace: TimeSpan.FromSeconds(30), GameGrace: TimeSpan.FromSeconds(60));

        private static Room NewRoom(string? instance = null) => new("K7QX4", instance, SeatKind.PIMCMedium, Rules, T0);

        // A member who joined and is connected, as the server does it
        private static RoomMember Arrive(Room room, string identity, string name, DateTime? now = null)
        {
            (RoomMember? member, string? refusal) = room.Join(identity, name, now ?? T0);
            Assert.Null(refusal);
            room.Connected(member!);
            return member!;
        }

        [Fact]
        public void CodesAreFiveCharactersWithoutLookalikes()
        {
            Assert.Equal(31, RoomCodes.Alphabet.Length);
            Assert.Equal(RoomCodes.Alphabet.Length, RoomCodes.Alphabet.Distinct().Count());
            foreach (char lookalike in "0O1IL") Assert.DoesNotContain(lookalike, RoomCodes.Alphabet);

            HashSet<string> codes = [];
            for (int i = 0; i < 2000; i++)
            {
                string code = RoomCodes.New();
                Assert.Equal(RoomCodes.Length, code.Length);
                Assert.All(code, c => Assert.Contains(c, RoomCodes.Alphabet));
                codes.Add(code);
            }
            // 31^5 codes: 2000 draws repeat one with a chance of about 7 %, never more than a few
            Assert.True(codes.Count >= 1995, $"{codes.Count} distinct codes");
            // Every character of the alphabet comes up, at both ends of the code
            Assert.Equal(RoomCodes.Alphabet.Length, codes.Select(c => c[0]).Distinct().Count());
            Assert.Equal(RoomCodes.Alphabet.Length, codes.Select(c => c[^1]).Distinct().Count());
        }

        [Fact]
        public void TheServersOwnPathsAreNeverDrawnAsCodes()
        {
            // "/match" reads as a code: a room named so would have its link lead to the match's socket
            Assert.Contains("MATCH", RoomCodes.Reserved);
            foreach (string path in new[] { Protocol.Path, Protocol.WebPath, SimulationServer.RoomPath, "/admin" })
                if (RoomCodes.Normalize(path[1..]) is string code) Assert.Contains(code, RoomCodes.Reserved);
            // A draw that spells one is drawn again
            int[] draws = [.. "MATCHK7QX4".Select(c => RoomCodes.Alphabet.IndexOf(c))];
            int next = 0;
            Assert.Equal("K7QX4", RoomCodes.New(_ => draws[next++]));
            Assert.Equal(draws.Length, next);
        }

        [Theory]
        [InlineData("K7QX4", "K7QX4")]
        [InlineData("k7qx4", "K7QX4")]
        [InlineData(" K7QX4 ", "K7QX4")]
        [InlineData("K7QX", null)]
        [InlineData("K7QX44", null)]
        [InlineData("K7QX0", null)]
        [InlineData("K7QXI", null)]
        [InlineData("K7-X4", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void CodesAreReadInEitherCaseAndOnlyFromTheAlphabet(string? text, string? code)
        {
            Assert.Equal(code, RoomCodes.Normalize(text));
        }

        [Fact]
        public void TheFirstFourTakeTheSeatsInOrderAndTheRestWatch()
        {
            Room room = NewRoom();
            RoomMember[] members = Enumerable.Range(0, 6).Select(i => Arrive(room, $"guest:{i}", $"P{i}")).ToArray();
            Assert.Equal([0, 1, 2, 3, null, null], members.Select(m => m.Seat));
            Assert.Equal(members[0].Id, room.HostId);
            Assert.Equal(6, members.Select(m => m.Id).Distinct().Count());

            // A seat that frees up goes to whoever takes it, not to the next in line by itself
            Assert.Null(room.Watch(members[1].Id));
            Assert.Null(members[1].Seat);
            Assert.Null(members[5].Seat);
            Assert.NotNull(room.TakeSeat(members[4].Id, 2));
            Assert.Null(room.TakeSeat(members[5].Id, 1));
            Assert.Equal(1, members[5].Seat);
            Assert.NotNull(room.TakeSeat(members[4].Id, 4));
            Assert.NotNull(room.TakeSeat(members[4].Id, -1));
            // Moving to another free seat leaves the old one
            Assert.Null(room.Watch(members[3].Id));
            Assert.Null(room.TakeSeat(members[0].Id, 3));
            Assert.Equal(3, members[0].Seat);
            Assert.Null(room.TakeSeat(members[4].Id, 0));
            Assert.Equal([3, null, 2, null, 0, 1], members.Select(m => m.Seat));
        }

        [Fact]
        public void OnlyTheHostChoosesTheBotsLocksKicksAndStarts()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember other = Arrive(room, "guest:b", "B");

            Assert.NotNull(room.SetBots(other.Id, SeatKind.PIMCHard));
            Assert.NotNull(room.SetLocked(other.Id, true));
            Assert.NotNull(room.Kick(other.Id, host.Id));
            Assert.NotNull(room.Start(other.Id).refusal);
            Assert.Equal(SeatKind.PIMCMedium, room.Bots);
            Assert.False(room.Locked);
            Assert.Equal(RoomPhase.Lobby, room.Phase);

            Assert.Null(room.SetBots(host.Id, SeatKind.PIMCHard));
            Assert.Equal(SeatKind.PIMCHard, room.Bots);
            // Only the fair bots, which see what a player sees
            Assert.NotNull(room.SetBots(host.Id, SeatKind.MCTSHard));
            Assert.NotNull(room.SetBots(host.Id, SeatKind.Human));
            Assert.Equal(SeatKind.PIMCHard, room.Bots);
            Assert.NotNull(room.Kick(host.Id, host.Id));
        }

        [Fact]
        public void TheServerChangesTheBotsInTheLobbyAndDuringAGame()
        {
            // An admin switched the room's level off: the lobby shows the new one, and a running game's bot seats follow
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            int version = room.Version;
            Assert.True(room.ChangeBots(SeatKind.PIMCEasy));
            Assert.Equal(SeatKind.PIMCEasy, room.Bots);
            Assert.True(room.Version > version);
            Assert.False(room.ChangeBots(SeatKind.PIMCEasy));
            Assert.Null(room.Start(host.Id).refusal);
            Assert.True(room.ChangeBots(SeatKind.PIMCHard));
            Assert.Equal([SeatKind.Human, SeatKind.PIMCHard, SeatKind.PIMCHard, SeatKind.PIMCHard], room.DesiredSeats(T0));
            Assert.Throws<ArgumentException>(() => room.ChangeBots(SeatKind.Human));
        }

        [Fact]
        public void TheStartFillsTheEmptySeatsWithTheBotsAndNeedsAPlayer()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember other = Arrive(room, "guest:b", "B");
            Assert.Null(room.TakeSeat(other.Id, 3));
            Assert.Null(room.SetBots(host.Id, SeatKind.PIMCEasy));
            int version = room.Version;

            (SeatKind[]? seats, string? refusal) = room.Start(host.Id);
            Assert.Null(refusal);
            Assert.Equal([SeatKind.Human, SeatKind.PIMCEasy, SeatKind.PIMCEasy, SeatKind.Human], seats);
            Assert.Equal(RoomPhase.Playing, room.Phase);
            Assert.True(room.Version > version);
            Assert.NotNull(room.Start(host.Id).refusal);

            // A lobby where everyone watches has nobody to play for
            Room empty = NewRoom();
            RoomMember watcher = Arrive(empty, "guest:w", "W");
            Assert.Null(empty.Watch(watcher.Id));
            Assert.NotNull(empty.Start(watcher.Id).refusal);
            Assert.Equal(RoomPhase.Lobby, empty.Phase);
        }

        [Fact]
        public void AGameThatCouldntStartGoesBackToTheLobby()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            Assert.Null(room.Start(host.Id).refusal);
            int version = room.Version;
            room.CancelStart();
            Assert.Equal(RoomPhase.Lobby, room.Phase);
            Assert.True(room.Version > version);
            Assert.Equal(0, host.Seat);
            Assert.Null(room.Start(host.Id).refusal);
        }

        [Fact]
        public void AReturningMemberKeepsTheirSeatAndTakesTheirNewName()
        {
            Room room = NewRoom();
            RoomMember a = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "discord:42", "Bea");
            room.Disconnected(b, T0.AddSeconds(5));

            (RoomMember? again, string? refusal) = room.Join("discord:42", "Bea B.", T0.AddSeconds(10));
            Assert.Null(refusal);
            Assert.Same(b, again);
            Assert.Equal(1, again!.Seat);
            Assert.Equal("Bea B.", again.Name);
            Assert.True(again.Discord);
            Assert.False(a.Discord);
            // Two pages of the same member: gone only once both closed
            room.Connected(again);
            room.Connected(again);
            room.Disconnected(again, T0.AddSeconds(11));
            room.Tick(T0.AddSeconds(100));
            Assert.Contains(b, room.Members);
            Assert.Equal(1, b.Seat);
        }

        [Fact]
        public void ALockedRoomTakesNoNewcomersButItsMembersComeBack()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            Assert.Null(room.SetLocked(host.Id, true));
            Assert.NotNull(room.Join("guest:c", "C", T0).refusal);
            room.Disconnected(b, T0);
            Assert.Null(room.Join("guest:b", "B", T0.AddSeconds(1)).refusal);
            Assert.Null(room.SetLocked(host.Id, false));
            Assert.Null(room.Join("guest:c", "C", T0.AddSeconds(2)).refusal);
        }

        [Fact]
        public void AKickedMemberLosesTheSeatAndCantComeBack()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            RoomMember c = Arrive(room, "guest:c", "C");
            Assert.Null(room.Kick(host.Id, b.Id));
            Assert.DoesNotContain(b, room.Members);
            Assert.NotNull(room.Join("guest:b", "B", T0).refusal);
            Assert.NotNull(room.Kick(host.Id, b.Id));
            // The freed seat is open for the next one
            RoomMember d = Arrive(room, "guest:d", "D");
            Assert.Equal(1, d.Seat);
            Assert.Equal(2, c.Seat);
        }

        [Fact]
        public void InTheLobbyAMemberGoneLongerThanTheGraceLeavesAndTheHostPassesOn()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            RoomMember c = Arrive(room, "guest:c", "C");
            room.Disconnected(host, T0.AddSeconds(10));
            room.Disconnected(b, T0.AddSeconds(10));

            // A reload within the grace changes nothing
            room.Tick(T0.AddSeconds(39));
            Assert.Equal(3, room.Members.Count);
            Assert.Equal(host.Id, room.HostId);

            room.Tick(T0.AddSeconds(41));
            Assert.Equal([c], room.Members);
            Assert.Equal(c.Id, room.HostId);
            Assert.Equal(2, c.Seat);

            // Coming back after that is joining anew
            RoomMember again = Arrive(room, "guest:a", "A", T0.AddSeconds(50));
            Assert.NotSame(host, again);
            Assert.Equal(0, again.Seat);
            Assert.Equal(c.Id, room.HostId);
        }

        [Fact]
        public void TheHostPassesToAConnectedMemberOnceTheHostIsGone()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            RoomMember c = Arrive(room, "guest:c", "C");
            Assert.Null(room.Start(host.Id).refusal);
            // During a game seated members stay, so the host's role goes to the first one still there
            room.Disconnected(host, T0.AddSeconds(1));
            room.Disconnected(b, T0.AddSeconds(1));
            room.Tick(T0.AddSeconds(30));
            Assert.Equal(host.Id, room.HostId);
            room.Tick(T0.AddSeconds(62));
            Assert.Equal(c.Id, room.HostId);
            Assert.Equal(3, room.Members.Count);
        }

        [Fact]
        public void ABotStandsInSoonerForAPlayerTheGameWaitsOn()
        {
            // The game waits on the first seat: its player gets the turn's grace (20 s), the others the game's (60 s)
            SeatKind M = SeatKind.PIMCMedium, H = SeatKind.Human;
            Room room = NewRoom();
            RoomMember ada = Arrive(room, "guest:a", "A");
            RoomMember bo = Arrive(room, "guest:b", "B");
            Assert.Null(room.Start(ada.Id).refusal);
            room.Disconnected(ada, T0);
            room.Disconnected(bo, T0);
            Assert.Equal(TimeSpan.FromSeconds(20), RoomRules.Default.TurnGrace);
            Assert.Equal([H, H, M, M], room.DesiredSeats(T0.AddSeconds(19), waitingOn: [0]));
            Assert.False(ada.BotStandsIn);
            Assert.Equal([M, H, M, M], room.DesiredSeats(T0.AddSeconds(21), waitingOn: [0]));
            Assert.True(ada.BotStandsIn);
            // Once the bot has the seat it keeps it, also when the game no longer waits on it (the bot ended the turn)
            Assert.Equal([M, H, M, M], room.DesiredSeats(T0.AddSeconds(22)));
            Assert.Equal([M, H, M, M], room.DesiredSeats(T0.AddSeconds(40), waitingOn: [2]));
            Assert.Equal([M, M, M, M], room.DesiredSeats(T0.AddSeconds(61)));
            // Back, the player has the seat again, and a new absence starts the grace again
            room.Connected(ada);
            Assert.False(ada.BotStandsIn);
            Assert.Equal([H, M, M, M], room.DesiredSeats(T0.AddSeconds(62), waitingOn: [0]));
            room.Disconnected(ada, T0.AddSeconds(70));
            Assert.Equal([H, M, M, M], room.DesiredSeats(T0.AddSeconds(89), waitingOn: [0]));
            Assert.Equal([M, M, M, M], room.DesiredSeats(T0.AddSeconds(91), waitingOn: [0]));

            // A new game starts every left player's grace afresh: a bot from the last game keeps no seat
            Room again = NewRoom();
            RoomMember fay = Arrive(again, "guest:f", "F"), gus = Arrive(again, "guest:g", "G");
            Assert.Null(again.Start(fay.Id).refusal);
            again.Disconnected(gus, T0);
            Assert.Equal([H, M, M, M], again.DesiredSeats(T0.AddSeconds(21), waitingOn: [1]));
            Assert.Null(again.BackToLobby(fay.Id, gameEnded: true));
            Assert.Null(again.Start(fay.Id).refusal);
            Assert.False(gus.BotStandsIn);
            Assert.Equal([H, H, M, M], again.DesiredSeats(T0.AddSeconds(25)));

            // Several seats the game waits on (the discards after a seven): each gets the turn's grace, not only the first
            Room sevens = NewRoom();
            RoomMember cy = Arrive(sevens, "guest:c", "C"), dee = Arrive(sevens, "guest:d", "D");
            Assert.Null(sevens.TakeSeat(dee.Id, 3));
            Assert.Null(sevens.Start(cy.Id).refusal);
            sevens.Disconnected(dee, T0);
            Assert.Equal([H, M, M, M], sevens.DesiredSeats(T0.AddSeconds(21), waitingOn: [0, 3]));

            // A turn's grace longer than the game's never makes a player wait longer
            Room quick = new("K7QX4", null, SeatKind.PIMCMedium, Rules with { GameGrace = TimeSpan.FromSeconds(5) }, T0);
            RoomMember eve = Arrive(quick, "guest:e", "E");
            Assert.Null(quick.Start(eve.Id).refusal);
            quick.Disconnected(eve, T0);
            Assert.Equal([M, M, M, M], quick.DesiredSeats(T0.AddSeconds(6), waitingOn: [0]));
        }

        [Fact]
        public void ABotStandsInForAPlayerWhoIsGoneAndHandsTheSeatBack()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            Assert.Null(room.TakeSeat(b.Id, 2));
            Assert.Null(room.Start(host.Id).refusal);
            SeatKind M = SeatKind.PIMCMedium, H = SeatKind.Human;
            Assert.Equal([H, M, H, M], room.DesiredSeats(T0));

            room.Disconnected(b, T0.AddSeconds(10));
            Assert.Equal([H, M, H, M], room.DesiredSeats(T0.AddSeconds(69)));
            Assert.Equal([H, M, M, M], room.DesiredSeats(T0.AddSeconds(71)));
            room.Tick(T0.AddSeconds(200));
            Assert.Equal(2, b.Seat);

            (RoomMember? again, _) = room.Join("guest:b", "B", T0.AddSeconds(300));
            room.Connected(again!);
            Assert.Same(b, again);
            Assert.Equal([H, M, H, M], room.DesiredSeats(T0.AddSeconds(300)));
        }

        [Fact]
        public void NewcomersDuringAGameWatchAndSeatsStayUntilTheLobby()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            Assert.Null(room.Start(host.Id).refusal);
            RoomMember late = Arrive(room, "guest:z", "Z");
            Assert.Null(late.Seat);
            Assert.NotNull(room.TakeSeat(late.Id, 1));
            Assert.NotNull(room.Watch(host.Id));
            Assert.NotNull(room.SetBots(host.Id, SeatKind.PIMCHard));

            // Back to the lobby only once the game has ended, and only by the host
            Assert.NotNull(room.BackToLobby(host.Id, gameEnded: false));
            Assert.NotNull(room.BackToLobby(late.Id, gameEnded: true));
            Assert.Null(room.BackToLobby(host.Id, gameEnded: true));
            Assert.Equal(RoomPhase.Lobby, room.Phase);
            Assert.Equal(0, host.Seat);
            Assert.Null(room.TakeSeat(late.Id, 1));
        }

        [Fact]
        public void AKickDuringAGameGivesTheSeatToABot()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            RoomMember b = Arrive(room, "guest:b", "B");
            Assert.Null(room.Start(host.Id).refusal);
            Assert.Null(room.Kick(host.Id, b.Id));
            Assert.Equal([SeatKind.Human, SeatKind.PIMCMedium, SeatKind.PIMCMedium, SeatKind.PIMCMedium], room.DesiredSeats(T0));
        }

        [Fact]
        public void ARoomHoldsSixteenMembers()
        {
            Room room = NewRoom();
            for (int i = 0; i < Room.MaxMembers; i++) Arrive(room, $"guest:{i}", $"P{i}");
            Assert.NotNull(room.Join("guest:x", "X", T0).refusal);
            // A member coming back still gets in
            Assert.Null(room.Join("guest:3", "P3", T0).refusal);
        }

        [Fact]
        public void WatchersWhoLeaveGoAfterTheGraceInAGameToo()
        {
            Room room = NewRoom();
            RoomMember host = Arrive(room, "guest:a", "A");
            Assert.Null(room.Start(host.Id).refusal);
            RoomMember watcher = Arrive(room, "guest:w", "W");
            room.Disconnected(watcher, T0.AddSeconds(1));
            room.Tick(T0.AddSeconds(60));
            Assert.DoesNotContain(watcher, room.Members);
        }

        [Fact]
        public void ARoomIsIdleOnceNobodyHasBeenConnectedForTheIdleTime()
        {
            Room room = NewRoom();
            Assert.False(room.IsIdle(T0.AddMinutes(9), TimeSpan.FromMinutes(10)));
            Assert.True(room.IsIdle(T0.AddMinutes(11), TimeSpan.FromMinutes(10)));

            RoomMember a = Arrive(room, "guest:a", "A", T0.AddMinutes(11));
            Assert.False(room.IsIdle(T0.AddMinutes(30), TimeSpan.FromMinutes(10)));
            room.Disconnected(a, T0.AddMinutes(31));
            Assert.False(room.IsIdle(T0.AddMinutes(40), TimeSpan.FromMinutes(10)));
            Assert.True(room.IsIdle(T0.AddMinutes(42), TimeSpan.FromMinutes(10)));
        }

        [Fact]
        public void NamesAreCleanedAndNeverEmpty()
        {
            Room room = NewRoom();
            RoomMember a = Arrive(room, "guest:a", "  Lasse‮\u0007  ");
            Assert.Equal("Lasse", a.Name);
            RoomMember b = Arrive(room, "guest:b", "   ");
            Assert.Equal("Guest", b.Name);
            RoomMember c = Arrive(room, "guest:c", new string('x', 100));
            Assert.Equal(Room.MaxNameLength, c.Name.Length);
        }
    
        [Fact]
        public void TheHostPicksTheMapInTheLobbyAndANewRoomHasOne()
        {
            Room room = new("K7QX4", null, SeatKind.PIMCMedium, Rules, T0, (1234u, true));
            Assert.Equal((1234u, true), (room.MapSeed, room.CenterDesert));
            RoomMember host = Arrive(room, "guest:a", "Ada");
            RoomMember guest = Arrive(room, "guest:b", "Bo");
            int version = room.Version;
            Assert.Null(room.SetMap(host.Id, 99, false));
            Assert.Equal((99u, false), (room.MapSeed, room.CenterDesert));
            Assert.True(room.Version > version);
            Assert.Equal("Only the host can do that.", room.SetMap(guest.Id, 5, true));
            Assert.Equal((99u, false), (room.MapSeed, room.CenterDesert));
            room.Start(host.Id);
            Assert.Equal("The map is chosen in the lobby.", room.SetMap(host.Id, 5, true));

            // Without a choice a room gets a random seed of its own
            HashSet<uint> seeds = [.. Enumerable.Range(0, 20).Select(_ => NewRoom().MapSeed)];
            Assert.True(seeds.Count > 15);
            Assert.False(NewRoom().CenterDesert);
        }

        [Fact]
        public void TheHostSetsTheDecisionTimeInTheLobbyFromTheOfferedOnes()
        {
            Room room = NewRoom();
            Assert.Equal(0, room.DecisionSeconds);
            RoomMember host = Arrive(room, "guest:a", "Ada");
            RoomMember guest = Arrive(room, "guest:b", "Bo");
            Assert.Equal([0, 15, 30, 60, 120], Room.DecisionTimes);
            Assert.Null(room.SetDecisionTime(host.Id, 30));
            Assert.Equal(30, room.DecisionSeconds);
            Assert.Equal("There is no such decision time.", room.SetDecisionTime(host.Id, 31));
            Assert.Equal("Only the host can do that.", room.SetDecisionTime(guest.Id, 60));
            Assert.Equal(30, room.DecisionSeconds);
            room.Start(host.Id);
            Assert.Equal("The decision time is chosen in the lobby.", room.SetDecisionTime(host.Id, 0));
        }

        [Fact]
        public void AWaitingRoomWarnsBeforeItClosesAndActivityKeepsItOpen()
        {
            TimeSpan after = TimeSpan.FromMinutes(30), warning = TimeSpan.FromMinutes(5);
            Room room = NewRoom();
            Arrive(room, "guest:a", "Ada");
            // Quiet for 24 minutes: nothing yet
            Assert.Equal((false, (double?)null), room.CheckStale(T0.AddMinutes(24), waiting: true, after, warning));
            Assert.Null(room.ClosesIn(T0.AddMinutes(24)));
            // From 25 minutes on the room says when it closes, once (a new view for the pages)
            int version = room.Version;
            Assert.Equal((false, (double?)300), room.CheckStale(T0.AddMinutes(25), waiting: true, after, warning));
            Assert.True(room.Version > version);
            Assert.Equal(240, room.ClosesIn(T0.AddMinutes(26)));
            version = room.Version;
            room.CheckStale(T0.AddMinutes(26), waiting: true, after, warning);
            Assert.Equal(version, room.Version);
            // Something happens: the notice goes, the clock starts over
            room.Touch(T0.AddMinutes(27));
            Assert.Null(room.ClosesIn(T0.AddMinutes(27)));
            Assert.True(room.Version > version);
            Assert.Equal((false, (double?)null), room.CheckStale(T0.AddMinutes(51), waiting: true, after, warning));
            // Then 30 quiet minutes close it
            Assert.True(room.CheckStale(T0.AddMinutes(57).AddSeconds(1), waiting: true, after, warning).close);

            // A running game keeps the room open however long it takes, and its end starts the clock
            Room playing = NewRoom();
            Assert.Equal((false, (double?)null), playing.CheckStale(T0.AddHours(3), waiting: false, after, warning));
            Assert.Equal((false, (double?)null), playing.CheckStale(T0.AddHours(3).AddMinutes(20), waiting: true, after, warning));
            Assert.True(playing.CheckStale(T0.AddHours(3).AddMinutes(30).AddSeconds(1), waiting: true, after, warning).close);
        }

        [Fact]
        public void AnAdminsRoomHasNobodyUntilTheFirstWhoComesHostsIt()
        {
            Room room = new("K7QX4", null, SeatKind.PIMCEasy, Rules, T0, (7, true), admin: true, isPublic: true, decisionSeconds: 30);
            Assert.True(room.AdminMade);
            Assert.True(room.Public);
            Assert.Equal(30, room.DecisionSeconds);
            Assert.Equal((7u, true), (room.MapSeed, room.CenterDesert));
            Assert.Empty(room.Members);
            Assert.Null(room.HostId);
            RoomMember ada = Arrive(room, "guest:a", "Ada");
            Assert.Equal(ada.Id, room.HostId);
            // A player's room is neither, and a decision time that isn't offered is refused at once
            Assert.False(NewRoom().AdminMade);
            Assert.False(NewRoom().Public);
            Assert.Throws<ArgumentException>(() => new Room("K7QX4", null, SeatKind.PIMCEasy, Rules, T0, decisionSeconds: 7));
        }

        [Fact]
        public void OnlyTheHostMakesTheGamePublic()
        {
            Room room = NewRoom();
            RoomMember ada = Arrive(room, "guest:a", "Ada"), bo = Arrive(room, "guest:b", "Bo");
            int version = room.Version;
            Assert.Equal("Only the host can do that.", room.SetPublic(bo.Id, true));
            Assert.False(room.Public);
            Assert.Equal(version, room.Version);
            Assert.Null(room.SetPublic(ada.Id, true));
            Assert.True(room.Public);
            Assert.True(room.Version > version);
            Assert.Null(room.SetPublic(ada.Id, false));
            Assert.False(room.Public);
        }

        [Fact]
        public void AnAdminStartsAGameWithNobodySeatedWhereTheHostCannot()
        {
            Room room = NewRoom();
            RoomMember ada = Arrive(room, "guest:a", "Ada");
            Assert.Null(room.Watch(ada.Id));
            Assert.Equal("Somebody needs to take a seat first.", room.Start(ada.Id).refusal);
            Assert.Equal(RoomPhase.Lobby, room.Phase);
            (SeatKind[]? seats, string? refusal) = room.StartByAdmin();
            Assert.Null(refusal);
            Assert.Equal([SeatKind.PIMCMedium, SeatKind.PIMCMedium, SeatKind.PIMCMedium, SeatKind.PIMCMedium], seats);
            Assert.Equal(RoomPhase.Playing, room.Phase);
            Assert.Equal("The game is already running.", room.StartByAdmin().refusal);
            // Players who sit play their seats in an admin's start too
            Room seated = NewRoom();
            Arrive(seated, "guest:a", "Ada");
            Assert.Equal([SeatKind.Human, SeatKind.PIMCMedium, SeatKind.PIMCMedium, SeatKind.PIMCMedium], seated.StartByAdmin().seats);
        }
}
}
