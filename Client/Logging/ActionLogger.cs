using Client.UI;
using Common;
using SFML.Graphics;
using Simulation;
using Action = Common.Actions.Action;

namespace Client.Logging
{
    /// <summary>
    /// Writes every played move to the event log as the shared game log's sentences (Simulation.GameLog), one section per
    /// move so undo can take it back, colored by their tones. Hidden information (stolen cards, drawn development cards) is
    /// only named for the players who know it.
    /// </summary>
    public class ActionLogger
    {
        private readonly EventLog _log;
        private readonly GameLog _game = new();

        public ActionLogger(EventLog log)
        {
            _log = log;
        }

        public void Init()
        {
            foreach (LogLine line in _game.Start()) _log.WriteLine(Entry(line));
            _log.PushSection();
        }

        public void Log(Action action, GameState state)
        {
            foreach (LogLine line in _game.Lines(action, state)) _log.WriteLine(Entry(line));
            _log.PushSection();
        }

        public void UpdateTracking(GameState state) => _game.UpdateTracking(state);

        private static ILogEntry Entry(LogLine line) => line.Kind switch
        {
            LogLineKind.Separator => new SeparatorEntry(),
            LogLineKind.Round => new RoundEntry(line.Round),
            _ => new SentenceEntry(Colored(line.Pieces), line.PublicPieces is LogPiece[] pieces ? Colored(pieces) : null, line.KnownTo ?? []),
        };

        public static Color ToneColor(LogPiece piece) => piece.Tone switch
        {
            LogTone.Muted => Theme.TextMuted,
            LogTone.Player => Theme.PlayerTextColor(piece.Player),
            _ => Theme.TextSoft,
        };

        private static (string, Color)[] Colored(LogPiece[] pieces) => pieces.Select(piece => (piece.Text, ToneColor(piece))).ToArray();
    }
}
