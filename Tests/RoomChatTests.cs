using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// A room's chat (RoomChat): messages cleaned and limited in length, a member who sends too fast held back for a moment,
    /// the recent messages kept for newcomers (only so many, in memory), the server's announcements beside them, and their
    /// JSON as the pages get it
    /// </summary>
    public class RoomChatTests
    {
        private static readonly DateTime T0 = new(2026, 12, 8, 1, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void MessagesAreCleanedOfControlsAndTurnsAndTrimmed()
        {
            Assert.Equal("hello there", RoomChat.Clean("  hello\nthere  "));
            Assert.Equal("a b c", RoomChat.Clean("a\t\tb\r\n\u0000c"));
            Assert.Equal("ab", RoomChat.Clean("a\u0007b"));
            // Text that turns the line around (shown backwards to spoof a name) is dropped, emoji with their joiners stay
            Assert.Equal("abc", RoomChat.Clean("a\u202Eb\u2066c\u2069"));
            Assert.Equal("👨‍👩‍👧 ok", RoomChat.Clean("👨‍👩‍👧 ok"));
            Assert.Equal("", RoomChat.Clean(null));
            Assert.Equal("", RoomChat.Clean(" \n\t "));
        }

        [Fact]
        public void AMemberSaysSomethingAndEveryoneGetsItWithTheirNameAndSeat()
        {
            RoomChat chat = new();
            (ChatLine? line, string? refusal) = chat.Say("m1", "Ada", 0, "  Good luck!  ", T0);
            Assert.Null(refusal);
            Assert.Equal(new ChatLine(ChatLine.Player, "m1", "Ada", 0, "Good luck!", T0), line);
            JsonObject json = line!.ToJson();
            Assert.Equal("player", (string?)json["kind"]);
            Assert.Equal("m1", (string?)json["member"]);
            Assert.Equal("Ada", (string?)json["name"]);
            Assert.Equal(0, (int?)json["seat"]);
            Assert.Equal("Good luck!", (string?)json["text"]);
            Assert.Equal(T0, DateTime.Parse((string)json["at"]!).ToUniversalTime());
            // A watcher has no seat
            Assert.Null(chat.Say("m2", "Cy", null, "hi", T0).line!.ToJson()["seat"]);
        }

        [Fact]
        public void EmptyAndOverlongMessagesAreRefused()
        {
            RoomChat chat = new();
            Assert.Equal("Write something first.", chat.Say("m1", "Ada", 0, " \n ", T0).refusal);
            Assert.Equal("Write something first.", chat.Say("m1", "Ada", 0, null, T0).refusal);
            Assert.Null(chat.Say("m1", "Ada", 0, new string('x', RoomChat.MaxLength), T0).refusal);
            Assert.Equal($"A message has at most {RoomChat.MaxLength} characters.", chat.Say("m1", "Ada", 0, new string('x', RoomChat.MaxLength + 1), T0).refusal);
            Assert.Single(chat.Recent);
        }

        [Fact]
        public void AMemberWhoSendsTooFastWaitsAMomentAndTheOthersDont()
        {
            RoomChat chat = new();
            for (int i = 0; i < RoomChat.Burst; i++) Assert.Null(chat.Say("m1", "Ada", 0, $"spam {i}", T0).refusal);
            Assert.Equal("You're sending messages too fast. Wait a moment.", chat.Say("m1", "Ada", 0, "more", T0).refusal);
            // Someone else isn't held back by it
            Assert.Null(chat.Say("m2", "Bo", 1, "hi", T0).refusal);
            // A second later one more goes
            Assert.Null(chat.Say("m1", "Ada", 0, "later", T0 + RoomChat.Refill).refusal);
            Assert.NotNull(chat.Say("m1", "Ada", 0, "again", T0 + RoomChat.Refill).refusal);
            // A refused message isn't kept
            Assert.DoesNotContain(chat.Recent, l => l.Text is "more" or "again");
        }

        [Fact]
        public void OnlyTheRecentMessagesAreKeptForNewcomers()
        {
            RoomChat chat = new();
            for (int i = 0; i < RoomChat.Backlog + 7; i++) Assert.Null(chat.Say($"m{i}", "Ada", 0, $"line {i}", T0.AddSeconds(i)).refusal);
            IReadOnlyList<ChatLine> recent = chat.Recent;
            Assert.Equal(RoomChat.Backlog, recent.Count);
            Assert.Equal("line 7", recent[0].Text);
            Assert.Equal($"line {RoomChat.Backlog + 6}", recent[^1].Text);
        }

        [Fact]
        public void AnAnnouncementIsTheServersOwnLine()
        {
            RoomChat chat = new();
            ChatLine line = chat.Announce("  The server restarts\nin 5 minutes. ", T0);
            Assert.Equal(new ChatLine(ChatLine.Announcement, null, "Server", null, "The server restarts in 5 minutes.", T0), line);
            Assert.Equal("announcement", (string?)line.ToJson()["kind"]);
            Assert.Null(line.ToJson()["member"]);
            Assert.Same(line, Assert.Single(chat.Recent));
            Assert.Equal("Write something first.", RoomChat.CheckAnnouncement(" "));
            Assert.Equal($"An announcement has at most {RoomChat.MaxAnnouncementLength} characters.", RoomChat.CheckAnnouncement(new string('x', RoomChat.MaxAnnouncementLength + 1)));
            Assert.Null(RoomChat.CheckAnnouncement("Maintenance at 2:00"));
        }
    }
}
