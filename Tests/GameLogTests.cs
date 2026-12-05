using Common;
using Common.Actions;
using Simulation;
using Action = Common.Actions.Action;

namespace Tests
{
    /// <summary>
    /// The shared game log (Simulation.GameLog), which the C# client draws and the web client's view sends: its sentences,
    /// hidden information only for those who know it, separators when the turn passes, round headers and the winner
    /// </summary>
    public class GameLogTests
    {
        private static string Text(IEnumerable<LogPiece> pieces) => string.Concat(pieces.Select(p => p.Text));

        // A seeded random game to its end, each move with the lines it logged and the state before and after it
        private static List<(Action action, GameState before, GameState after, List<LogLine> lines)> LoggedGame(int seed)
        {
            TestUtil.Seed(seed);
            GameState state = TestUtil.NewGame();
            GameLog log = new();
            Assert.Equal([LogLine.RoundHeader(0)], log.Start());
            List<(Action, GameState, GameState, List<LogLine>)> moves = [];
            GameState before = new(state);
            TestUtil.PlayRandomGame(state, beforeApply: (s, _) => before = new GameState(s),
                afterApply: (s, action) => moves.Add((action, before, new GameState(s), log.Lines(action, s))));
            return moves;
        }

        [Fact]
        public void EveryMoveIsASentenceStartingWithItsPlayer()
        {
            foreach ((Action action, _, GameState after, List<LogLine> lines) in LoggedGame(3))
            {
                LogLine first = lines[0];
                Assert.Equal(LogLineKind.Sentence, first.Kind);
                // Answers to an offer are indented under it, every other move starts with the mover's name
                if (action is RespondToTradeAction or CounterTradeAction)
                    Assert.Equal([new LogPiece("   ", LogTone.Plain), new LogPiece(GameLog.PlayerName(action.PlayerIndex), LogTone.Player, action.PlayerIndex)], first.Pieces[..2]);
                else
                    Assert.Equal(new LogPiece(GameLog.PlayerName(action.PlayerIndex), LogTone.Player, action.PlayerIndex), first.Pieces[0]);
                if (action is RollAction roll)
                {
                    RollResult dice = roll.History!.RollResult;
                    Assert.Equal($"{GameLog.PlayerName(roll.PlayerIndex)} rolled {dice.Total} ({dice.First}+{dice.Second})", Text(first.Pieces));
                    Assert.Equal(LogTone.Muted, first.Pieces[^1].Tone);
                }
            }
        }

        [Fact]
        public void AYieldLineNamesEachPlayersCards()
        {
            bool checkedOne = false;
            foreach ((Action action, _, _, List<LogLine> lines) in LoggedGame(5))
            {
                if (action is not RollAction { History: { TriggeredRobber: false, AwardedYields: uint[,] yields } }) continue;
                List<LogLine> yieldLines = lines.Skip(1).Where(l => l.Kind == LogLineKind.Sentence && l.Pieces[0].Text == "   ").ToList();
                int receiving = Enumerable.Range(0, yields.GetLength(0)).Count(p => Enumerable.Range(0, yields.GetLength(1)).Any(r => yields[p, r] > 0));
                Assert.Equal(receiving, yieldLines.Count);
                foreach (LogLine line in yieldLines)
                {
                    int p = line.Pieces[1].Player;
                    string expected = string.Join(", ", Enumerable.Range(0, yields.GetLength(1)).Where(r => yields[p, r] > 0)
                        .Select(r => $"+{yields[p, r]} {CardSet<ResourceCardType>.Values[r].GetName().ToLower()}"));
                    Assert.Equal($"   {GameLog.PlayerName(p)} {expected}", Text(line.Pieces));
                    checkedOne = true;
                }
            }
            Assert.True(checkedOne, "no roll paid out in the game");
        }

        [Fact]
        public void AStolenCardIsNamedOnlyForTheThiefAndTheVictim()
        {
            int steals = 0;
            foreach (int seed in new[] { 3, 5, 7 })
            {
                foreach ((Action action, _, _, List<LogLine> lines) in LoggedGame(seed))
                {
                    if (action is not RobberAction { TargetPlayerIndex: sbyte victim, History.StolenCard: ResourceCardType card } robber) continue;
                    LogLine line = lines[1];
                    int thief = robber.PlayerIndex, other = Enumerable.Range(0, 4).First(p => p != thief && p != victim);
                    string named = $"{GameLog.PlayerName(thief)} stole {("aeiou".Contains(card.GetName().ToLower()[0]) ? "an" : "a")} {card.GetName().ToLower()} from {GameLog.PlayerName(victim)}";
                    string hidden = $"{GameLog.PlayerName(thief)} stole a card from {GameLog.PlayerName(victim)}";
                    Assert.Equal(named, Text(line.VisibleTo(thief)));
                    Assert.Equal(named, Text(line.VisibleTo(victim)));
                    Assert.Equal(named, Text(line.VisibleTo(null)));
                    Assert.Equal(hidden, Text(line.VisibleTo(other)));
                    steals++;
                }
            }
            Assert.True(steals > 0, "no card was stolen in the games");
        }

        [Fact]
        public void ADrawnDevelopmentCardIsNamedOnlyForItsBuyer()
        {
            int buys = 0;
            foreach ((Action action, _, _, List<LogLine> lines) in LoggedGame(3))
            {
                if (action is not BuyDevelopmentCardAction buy) continue;
                LogLine line = lines[0];
                string bought = $"{GameLog.PlayerName(buy.PlayerIndex)} bought a development card";
                Assert.Equal($"{bought} ({buy.History!.DrawnType.GetName()})", Text(line.VisibleTo(buy.PlayerIndex)));
                Assert.Equal(bought, Text(line.VisibleTo((buy.PlayerIndex + 1) % 4)));
                buys++;
            }
            Assert.True(buys > 0, "no development card was bought in the game");
        }

        [Fact]
        public void TheTurnPassingIsASeparatorAndANewRoundAHeader()
        {
            List<(Action action, GameState before, GameState after, List<LogLine> lines)> moves = LoggedGame(7);
            foreach ((_, GameState before, GameState after, List<LogLine> lines) in moves)
            {
                List<LogLine> dividers = lines.Where(l => l.Kind != LogLineKind.Sentence).ToList();
                bool newRound = after.Turn.RoundCounter > before.Turn.RoundCounter;
                bool turnPassed = !newRound && after.Turn.PlayerIndex != before.Turn.PlayerIndex;
                List<LogLine> expected = [.. newRound ? [LogLine.RoundHeader(after.Turn.RoundCounter)] : turnPassed ? [LogLine.Separator] : Array.Empty<LogLine>(),
                    .. after.HasEnded ? [LogLine.Separator] : Array.Empty<LogLine>()];
                Assert.Equal(expected, dividers);
            }
            // The winner is the last line
            (_, _, GameState end, List<LogLine> last) = moves[^1];
            Assert.True(end.HasEnded);
            Assert.Equal($"{GameLog.PlayerName(end.Turn.PlayerIndex)} won the game", Text(last[^1].Pieces));
        }
    }
}
