using Common;
using Common.Actions;
using Action = Common.Actions.Action;

namespace Simulation
{
    /// <summary>
    /// How a piece of a log line is colored: plain or muted text, or a player's name in the player's color (each client
    /// picks the colors, the C# client in ActionLogger, the web client in its palette)
    /// </summary>
    public enum LogTone : byte
    {
        Plain,
        Muted,
        Player,
    }

    /// <summary>
    /// A piece of a log line: its text and how it is colored, with the player for a name
    /// </summary>
    public readonly record struct LogPiece(string Text, LogTone Tone, int Player = -1);

    public enum LogLineKind : byte
    {
        Sentence,
        Separator,
        Round,
    }

    /// <summary>
    /// A line of the game log: a sentence of pieces, a separator between turns, or the header of a round. A sentence with
    /// hidden information (a stolen card, a drawn development card) names it only for the players who know it and has a
    /// public version for everyone else.
    /// </summary>
    public sealed record LogLine(LogLineKind Kind, LogPiece[] Pieces, LogPiece[]? PublicPieces = null, int[]? KnownTo = null, int Round = 0)
    {
        public static readonly LogLine Separator = new(LogLineKind.Separator, []);

        public static LogLine RoundHeader(int round) => new(LogLineKind.Round, [], Round: round);

        /// <summary>
        /// The pieces a viewer may see: the full sentence for those who know its hidden part and for a viewer who sees
        /// everything (null), the public version for everyone else
        /// </summary>
        public LogPiece[] VisibleTo(int? viewer) => PublicPieces == null || viewer is not int seat || KnownTo!.Contains(seat) ? Pieces : PublicPieces;
    }

    /// <summary>
    /// Every played move as short sentences for the game log ("Blue rolled 8 (5+3)"), with a separator when the turn passes,
    /// a header when a round starts and a line for the winner. Keeps track of the round and the player on turn between moves.
    /// Shared by the C# client (ActionLogger) and the web client's view (WebView).
    /// </summary>
    public sealed class GameLog
    {
        private int _prevRound, _prevPlayer;

        public static string PlayerName(int player) => player switch
        {
            0 => "Blue",
            1 => "Red",
            2 => "Green",
            3 => "Orange",
            _ => $"Player {player}"
        };

        /// <summary>
        /// The lines a game starts with (the header of round 0), and the tracking set back to its start
        /// </summary>
        public List<LogLine> Start()
        {
            _prevRound = 0;
            _prevPlayer = 0;
            return [LogLine.RoundHeader(0)];
        }

        private static LogPiece Name(int player) => new(PlayerName(player), LogTone.Player, player);

        private static LogPiece Plain(string text) => new(text, LogTone.Plain);

        private static LogPiece Muted(string text) => new(text, LogTone.Muted);

        private static string Card(ResourceCardType type) => type.GetName().ToLower();

        private static string Article(string noun) => ("aeiou".Contains(noun[0]) ? "an " : "a ") + noun;

        private static string Cards(uint amount, ResourceCardType type) => amount == 1 ? $"1 {Card(type)}" : $"{amount} {Card(type)}";

        /// <summary>
        /// A set of cards as words: "2 lumber, 1 ore"
        /// </summary>
        public static string CardList(CardSet<ResourceCardType> cards) =>
            string.Join(", ", CardTypeExtensions.ResourceTypes.Where(t => cards.Get(t) > 0).Select(t => Cards(cards.Get(t), t)));

        private static IEnumerable<LogPiece> Names(IEnumerable<int> players)
        {
            List<int> list = players.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) yield return Plain(i == list.Count - 1 ? " and " : ", ");
                yield return Name(list[i]);
            }
        }

        /// <summary>
        /// The lines of a move played on a state (the state after it), then the tracking moved on to that state
        /// </summary>
        public List<LogLine> Lines(Action action, GameState state)
        {
            List<LogLine> lines = [];
            void Line(params LogPiece[] pieces) => lines.Add(new LogLine(LogLineKind.Sentence, pieces));
            int player = action.PlayerIndex;

            switch (action)
            {
                case EndTurnAction:
                    Line(Name(player), Muted(" ended the turn"));
                    break;

                case RollAction rollAction:
                    {
                        RollAction.RollActionHistory outcome = rollAction.History!;
                        Line(Name(player), Plain($" rolled {outcome.RollResult.Total}"), Muted($" ({outcome.RollResult.First}+{outcome.RollResult.Second})"));

                        if (outcome.TriggeredRobber || outcome.AwardedYields == null) break;

                        // Who received what
                        uint[,] yields = outcome.AwardedYields;
                        for (int playerIdx = 0; playerIdx < yields.GetLength(0); playerIdx++)
                        {
                            List<string> received = [];
                            for (int resourceIdx = 0; resourceIdx < yields.GetLength(1); resourceIdx++)
                            {
                                if (yields[playerIdx, resourceIdx] > 0)
                                    received.Add("+" + Cards(yields[playerIdx, resourceIdx], CardSet<ResourceCardType>.Values[resourceIdx]));
                            }
                            if (received.Count > 0)
                                Line(Plain("   "), Name(playerIdx), Plain(" " + string.Join(", ", received)));
                        }

                        if (outcome.RobbedYields > 0)
                            Line(Muted($"   The robber blocked {outcome.RobbedYields} yield" + (outcome.RobbedYields > 1 ? "s" : "")));
                        if (outcome.CappedYields > 0)
                            Line(Muted($"   The bank ran short by {outcome.CappedYields} card" + (outcome.CappedYields > 1 ? "s" : "")));
                        break;
                    }

                case DiscardAction discardAction:
                    {
                        List<string> cards = [];
                        foreach (ResourceCardType type in CardSet<ResourceCardType>.Values)
                        {
                            uint amount = discardAction.SelectedCards.Get(type);
                            if (amount > 0) cards.Add(Cards(amount, type));
                        }
                        Line(Name(player), Plain($" discarded {discardAction.SelectedCards.Count()} cards"), Muted($" ({string.Join(", ", cards)})"));
                        break;
                    }

                case RobberAction robberAction:
                    {
                        Tile tile = state.Board.Map.Values[robberAction.TargetTileIndex];
                        string where = tile.HasYield() ? $" to {tile.Number} ({tile.Type.ToString().ToLower()})" : $" to the {tile.Type.ToString().ToLower()}";
                        Line(Name(player), Plain(" moved the robber" + where));

                        RobberAction.RobberActionHistory outcome = robberAction.History!;
                        // A move the match redacted (see Action.RedactedFor) has only the public sentence
                        if (outcome.StolenCard == ResourceCardType.Unknown && robberAction.TargetPlayerIndex is sbyte unseenVictim)
                            Line(Name(player), Plain(" stole a card from "), Name(unseenVictim));
                        else if (outcome.StolenCard.HasValue && robberAction.TargetPlayerIndex is sbyte victim)
                        {
                            lines.Add(new LogLine(LogLineKind.Sentence,
                                [Name(player), Plain($" stole {Article(Card(outcome.StolenCard.Value))} from "), Name(victim)],
                                [Name(player), Plain(" stole a card from "), Name(victim)],
                                [player, victim]));
                        }
                        break;
                    }

                case FirstInitialSettlementAction:
                case SecondInitialSettlementAction:
                    {
                        Line(Name(player), Plain(" placed a settlement"));

                        if (action is SecondInitialSettlementAction second && second.History!.InitialYields.Count > 0)
                        {
                            IEnumerable<string> yields = second.History.InitialYields.CountBy(x => x)
                                .OrderByDescending(x => (x.Value, -CardSet<ResourceCardType>.ToInt(x.Key)))
                                .Select(x => "+" + Cards((uint)x.Value, x.Key));
                            Line(Plain("   "), Name(player), Plain(" " + string.Join(", ", yields)));
                        }
                        break;
                    }

                case FirstInitialRoadAction:
                case SecondInitialRoadAction:
                    Line(Name(player), Plain(" placed a road"));
                    break;

                case RoadAction:
                    Line(Name(player), Plain(" built a road"));
                    break;

                case SettlementAction:
                    Line(Name(player), Plain(" built a settlement"));
                    break;

                case CityAction:
                    Line(Name(player), Plain(" upgraded a settlement to a city"));
                    break;

                case BuyDevelopmentCardAction buyAction when buyAction.History!.DrawnType == DevelopmentCardType.Unknown:
                    Line(Name(player), Plain(" bought a development card"));
                    break;

                case BuyDevelopmentCardAction buyAction:
                    lines.Add(new LogLine(LogLineKind.Sentence,
                        [Name(player), Plain(" bought a development card"), Muted($" ({buyAction.History!.DrawnType.GetName()})")],
                        [Name(player), Plain(" bought a development card")],
                        [player]));
                    break;

                case KnightAction:
                    Line(Name(player), Plain(" played a knight"));
                    break;

                case MonopolyAction monopolyAction:
                    {
                        Line(Name(player), Plain($" played monopoly on {Card(monopolyAction.ChosenType)}"));
                        foreach ((int playerIdx, uint amount) in monopolyAction.History!.TransferredCards)
                            Line(Plain("   took "), Plain(Cards(amount, monopolyAction.ChosenType)), Plain(" from "), Name(playerIdx));
                        break;
                    }

                case RoadBuildingAction:
                    Line(Name(player), Plain(" played road building"));
                    break;

                case YearOfPlentyAction plentyAction:
                    {
                        string cards = plentyAction.SecondChoice.HasValue ? $"{Card(plentyAction.FirstChoice)}, {Card(plentyAction.SecondChoice.Value)}" : Card(plentyAction.FirstChoice);
                        Line(Name(player), Plain($" played year of plenty: {cards}"));
                        break;
                    }

                case FourToOneTradeAction t:
                    Line(Name(player), Plain($" traded 4 {Card(t.InputType)} for 1 {Card(t.OutputType)}"));
                    break;

                case ThreeToOneTradeAction t:
                    Line(Name(player), Plain($" traded 3 {Card(t.InputType)} for 1 {Card(t.OutputType)}"));
                    break;

                case TwoToOneTradeAction t:
                    Line(Name(player), Plain($" traded 2 {Card(t.InputType)} for 1 {Card(t.OutputType)}"));
                    break;

                case OfferTradeAction offer:
                    {
                        IEnumerable<int> to = Enumerable.Range(0, state.Players.Length).Where(p => (offer.Recipients & 1 << p) != 0);
                        Line([Name(player), Plain($" offered {CardList(offer.Give)} for {CardList(offer.Get)} to "), .. Names(to)]);
                        break;
                    }

                case RespondToTradeAction response:
                    Line(Plain("   "), Name(player), response.Accept ? Plain(" accepted") : Muted(" rejected"));
                    if (response.History != null) Line(Muted("   Nobody took the offer"));
                    break;

                case CounterTradeAction counter:
                    Line(Plain("   "), Name(player), Plain($" asked for {CardList(counter.Give)} and offered {CardList(counter.Get)} instead"));
                    break;

                case ConfirmTradeAction confirm when confirm.History?.TermsWith(confirm.Partner) is { } terms:
                    Line(Name(player), Plain($" traded {CardList(terms.give)} for {CardList(terms.get)} with "), Name(confirm.Partner));
                    break;

                case ConfirmTradeAction confirm:
                    Line(Name(player), Plain(" traded with "), Name(confirm.Partner));
                    break;

                case CancelTradeAction:
                    Line(Name(player), Muted(" withdrew the offer"));
                    break;

                // TODO: Changes in Longest Road/Largest Army Leader

                default:
                    throw new InvalidOperationException();
            }

            // Round divider & header
            if (state.Turn.RoundCounter > _prevRound)
            {
                lines.Add(LogLine.RoundHeader(state.Turn.RoundCounter));
            }
            // Player turn divider
            else if (state.Turn.PlayerIndex != _prevPlayer)
            {
                lines.Add(LogLine.Separator);
            }

            // Game conclusion
            if (state.HasEnded)
            {
                lines.Add(LogLine.Separator);
                Line(Name(state.Turn.PlayerIndex), Plain(" won the game"));
            }

            UpdateTracking(state);
            return lines;
        }

        /// <summary>
        /// The round and the player on turn to compare the next move with (after an undo, or a state set from outside)
        /// </summary>
        public void UpdateTracking(GameState state)
        {
            _prevRound = state.Turn.RoundCounter;
            _prevPlayer = state.Turn.PlayerIndex;
        }
    }
}
