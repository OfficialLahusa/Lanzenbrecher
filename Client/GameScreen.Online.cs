using Client.Logging;
using Client.UI;
using ImGuiNET;
using SFML.Graphics;
using Simulation;
using System.Net.WebSockets;
using System.Numerics;
using Color = SFML.Graphics.Color;

namespace Client
{
    /// <summary>
    /// Playing online in the public rooms (play.lanzenbrecher.de) with friends in the browser, in Discord or in their own
    /// client: the menu's page that opens a game or joins one by its code or invite link, the room's lobby (the link to share,
    /// the seats, the bots, the lock and the start, as the page has them), and the way back to the lobby after a game. The game
    /// itself is played as any other, as the player of the member's seat or as a watcher.
    /// </summary>
    public partial class GameScreen
    {
        private Task<RoomSimulation>? _roomConnecting;
        // Where the last room connection went and what it said, so a reconnect comes back to the same room and seat
        private Uri? _roomUri;
        private RoomHello? _roomHello;
        private string _onlineCode = "";
        // The code of the game this client hosts already, when the server refused a new one for it: the online page then
        // asks whether to close that game and open a new one, or go back to it
        private string? _hostingCode;
        // When the invite link was last copied, for the button's "Copied"
        private DateTime _linkCopiedAt = DateTime.MinValue;
        // The room's refusals the lobby has shown, and the last one with when it came (shown a few seconds in place of the status)
        private int _lobbyErrorsSeen;
        private (string Text, DateTime At)? _lobbyError;

        private const float LobbyWidth = 560, LobbyRow = 46;
        // The lobby's chat: its lines and field, and what its section adds to the lobby's height
        private const float LobbyChatBody = 150, LobbyChat = 50 + 24 + LobbyChatBody + 16 - 62;
        // The decision time, the map's and the public line in the game's section
        private const float LobbyGameExtra = 3 * 46;

        // The public games of the online page's server: asked for when the page shows and every few seconds after, shown only
        // while there are some
        private Task<List<OpenGame>>? _openGamesLoading;
        private string? _openGamesLoadingFor;
        private List<OpenGame> _openGames = [];
        private (string Server, DateTime At) _openGamesAsked = ("", DateTime.MinValue);
        // The server field as last seen and since when, so a name being typed isn't asked letter by letter
        private (string Server, DateTime Since) _openGamesTyped = ("", DateTime.MinValue);
        private static readonly TimeSpan OpenGamesTypingPause = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan OpenGamesEvery = TimeSpan.FromSeconds(15);
        private const int MaxOpenGamesShown = 5;
        private const float OpenGameRow = 52;
        private static readonly (int seconds, string label)[] DecisionLabels = [(0, "No limit"), (15, "15 s"), (30, "30 s"), (60, "1 min"), (120, "2 min")];

        /// <summary>
        /// Whether the game runs on a server: a match joined with a token, or a public room's
        /// </summary>
        private bool Online => _sim is RemoteSimulation or RoomSimulation;

        /// <summary>
        /// The room's lobby is up: the room says so, or its game hasn't come yet
        /// </summary>
        private bool InRoomLobby => _sim is RoomSimulation room && room.IsConnected && (room.Room is not RoomInfo info || !info.Playing || room.Game.Version == 0);

        /// <summary>
        /// Whether the room's code shows as stars: by the setting, never in a public game (RoomCodes.Hidden)
        /// </summary>
        private bool CodeHidden(RoomSimulation room) => CodeHidden(room.Room);

        // The same for a room known by its view, or none (a refusal's game this client hosts: hidden by the setting alone, as
        // nothing says whether it is public)
        private bool CodeHidden(RoomInfo? room) => RoomCodes.Hidden(_settings.HideCode, room);

        #region Connecting
        /// <summary>
        /// Opens a new game in the rooms, or joins the game of the code or invite link typed in. The server, the name and the
        /// secrets are kept in the settings, except for a join from the command line (a scripted run leaves them as they were)
        /// </summary>
        private void ConnectOnline(bool create, bool save = true, string? replace = null)
        {
            if (_roomConnecting != null) return;
            _hostingCode = null;
            string name = _settings.OnlineName.Trim();
            if (name.Length == 0)
            {
                _networkError = "Your name, please: the others see it at your seat.";
                return;
            }
            (Uri? uri, string? code, string? error) = RoomSimulation.Target(_settings.OnlineServer, create ? null : _onlineCode);
            if (error != null)
            {
                _networkError = error;
                return;
            }
            if (!create && code == null)
            {
                _networkError = "The game's code or its invite link, please.";
                return;
            }
            // The secret for the server it connects to (an invite link may name another): none of another server's goes there
            string secret = RoomSimulation.SecretFor(_settings.OnlineSecrets, uri!);
            if (save) _settingsError = _settings.Save();
            _roomUri = uri;
            _roomHello = new RoomHello(name, secret, create ? null : code, create ? replace : null);
            _networkError = null;
            _roomConnecting = RoomSimulation.ConnectAsync(uri!, _roomHello);
        }

        /// <summary>
        /// Back into the room after the connection dropped: the same member, so the same seat
        /// </summary>
        private void ReconnectRoom()
        {
            if (_roomUri == null || _roomHello == null || _roomConnecting != null) return;
            _roomConnecting = RoomSimulation.ConnectAsync(_roomUri, _roomHello);
        }

        /// <summary>
        /// Finishes a pending room connection: the room's game replaces the one here
        /// </summary>
        private void UpdateRoomConnection()
        {
            if (_roomConnecting is not { IsCompleted: true } joining) return;
            _roomConnecting = null;
            if (!joining.IsCompletedSuccessfully)
            {
                _networkError = DescribeRoomFailure(joining.Exception);
                // A game this client hosts already: the page offers to close it or to go back to it
                if (joining.Exception?.GetBaseException() is RoomRefusedException { Hosting: string hosting })
                {
                    _hostingCode = hosting;
                    _networkError = $"You already host {RoomCodes.Mask($"game #{hosting}", hosting, CodeHidden((RoomInfo?)null))}. Closing it ends it for everyone in it.";
                }
                return;
            }
            RoomSimulation room = joining.Result;
            _lobbyErrorsSeen = 0;
            _lobbyError = null;
            // A reconnect joins this room, also when this connection opened it (and closes no other)
            _roomHello = _roomHello! with { Code = room.Code, Replace = null };
            _hostingCode = null;
            StopHosting();
            ReplaceSimulation(room);
            if (_menuOpen) CloseMenu();
            _networkError = null;
            _disconnectReason = null;
            _eventLog.WriteLine(new ColoredStrEntry(RoomCodes.Mask($"Joined game #{room.Code}", room.Code, CodeHidden(room)), Color.Green));
        }

        /// <summary>
        /// Why joining failed, in words that say what to do about it
        /// </summary>
        private static string DescribeRoomFailure(Exception? failure)
        {
            Exception? cause = failure?.GetBaseException();
            return cause switch
            {
                // The server's own refusal: a wrong code, a locked game, another protocol version
                InvalidOperationException refused => refused.Message,
                WebSocketException { WebSocketErrorCode: WebSocketError.NotAWebSocket } => "That server didn't let this client in: it may be busy, or not a Lanzenbrecher server.",
                OperationCanceledException => "The server didn't answer in time.",
                null => "The connection failed.",
                _ => $"Could not connect: {cause.Message}",
            };
        }

        /// <summary>
        /// The online page's server for this run only (--online-server SERVER), the settings' left as they are unless the
        /// page is used
        /// </summary>
        public void UseOnlineServer(string server) => _settings.OnlineServer = server;

        /// <summary>
        /// Opens a game or joins one from the command line (--online SERVER [--code CODE or LINK] [--name NAME])
        /// </summary>
        public void OnlineFromCommandLine(string server, string? code, string? name)
        {
            _settings.OnlineServer = server;
            if (name != null) _settings.OnlineName = name;
            else if (_settings.OnlineName.Length == 0) _settings.OnlineName = "Guest";
            _onlineCode = code ?? "";
            ConnectOnline(create: code == null, save: false);
        }
        #endregion

        #region Menu page
        /// <summary>
        /// Keeps the online page's list of open games: the last answer taken in, a new question once the server changed or a
        /// while has passed (one at a time)
        /// </summary>
        private void FollowOpenGames()
        {
            string server = _settings.OnlineServer.Trim();
            if (_openGamesLoading is { IsCompleted: true } done)
            {
                // An answer for the server still typed in, nothing for one typed over meanwhile
                _openGames = done.IsCompletedSuccessfully && _openGamesLoadingFor == server ? done.Result : [];
                _openGamesLoading = null;
            }
            // Another server typed in: the last one's games go (a Join would go to the new server)
            if (_openGamesTyped.Server != server)
            {
                _openGamesTyped = (server, DateTime.UtcNow);
                _openGames = [];
            }
            if (_openGamesLoading != null || DateTime.UtcNow - _openGamesTyped.Since < OpenGamesTypingPause && _openGamesAsked.At != DateTime.MinValue
                || _openGamesAsked.Server == server && DateTime.UtcNow - _openGamesAsked.At < OpenGamesEvery) return;
            _openGamesAsked = (server, DateTime.UtcNow);
            if (RoomSimulation.Target(server, null) is not (Uri uri, _, null))
            {
                _openGames = [];
                return;
            }
            _openGamesLoadingFor = server;
            _openGamesLoading = RoomSimulation.PublicGamesAsync(uri);
        }

        // What the open games add to the online page: nothing while there are none
        private float OpenGamesHeight()
        {
            FollowOpenGames();
            int shown = Math.Min(_openGames.Count, MaxOpenGamesShown);
            return shown == 0 ? 0 : 30 + shown * OpenGameRow;
        }

        private void DrawMenuOnline(ImDrawListPtr dl, Vector2 min)
        {
            MenuHeader(dl, min, "Play online", "With friends in the browser, in Discord or in their client.");

            // A field with a hint while empty; whether Enter was pressed in it
            bool Field(string label, float y, string id, string hint, ref string value, uint length)
            {
                MenuLabel(dl, min, y + 4, label);
                ImGui.SetCursorScreenPos(min + new Vector2(MenuFieldX, y));
                ImGui.SetNextItemWidth(MenuFieldWidth);
                bool entered = ImGui.InputText(id, ref value, length, ImGuiInputTextFlags.EnterReturnsTrue);
                if (value.Length == 0 && !ImGui.IsItemActive())
                    dl.AddText(ImGui.GetItemRectMin() + ImGui.GetStyle().FramePadding, Theme.U32(Theme.TextFaint), hint);
                return entered;
            }
            string server = _settings.OnlineServer, name = _settings.OnlineName;
            Field("Server", 96, "##onlineserver", "play.lanzenbrecher.de", ref server, 120);
            Field("Your name", 136, "##onlinename", "The others see it at your seat", ref name, 24);
            bool enter = Field("Code or link", 176, "##onlinecode", "K7QX4, or the invite link", ref _onlineCode, 200);
            (_settings.OnlineServer, _settings.OnlineName) = (server, name);

            if (_networkError != null)
                WrapCentered(dl, Theme.Regular15, min + new Vector2(MenuWidth / 2, 226), MenuWidth - 56, new Color(255, 120, 120), _networkError);
            else
                WrapCentered(dl, Theme.Regular15, min + new Vector2(MenuWidth / 2, 226), MenuWidth - 56, Theme.TextMuted,
                    "A new game gives you a code to share. A code or an invite link joins that game.");

            bool idle = _roomConnecting == null;
            float y = 292;
            if (DrawButton(dl, "menuback", min + new Vector2(MenuLabelX, y), new Vector2(140, 46), "Back", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
                MenuBack();
            // The server lets a guest host one game: the one this client hosts already is closed for a new one, or joined
            if (_hostingCode is string hosting && _networkError != null)
            {
                if (DrawButton(dl, "onlinereplace", min + new Vector2(MenuWidth - MenuLabelX - 150 - 12 - 150, y), new Vector2(150, 46), "Close it, new game", idle,
                    Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
                    ConnectOnline(create: true, replace: hosting);
                if (DrawButton(dl, "onlinerejoin", min + new Vector2(MenuWidth - MenuLabelX - 150, y), new Vector2(150, 46), idle ? "Back to it" : "Joining...", idle,
                    Theme.Accent, Theme.AccentBorder, Theme.Bold17))
                {
                    _onlineCode = hosting;
                    ConnectOnline(create: false);
                }
            }
            else
            {
                if (DrawButton(dl, "onlinenew", min + new Vector2(MenuWidth - MenuLabelX - 150 - 12 - 150, y), new Vector2(150, 46), "New game", idle, Theme.PanelRaised, Theme.BorderLight, Theme.Bold17))
                    ConnectOnline(create: true);
                if (DrawButton(dl, "onlinejoin", min + new Vector2(MenuWidth - MenuLabelX - 150, y), new Vector2(150, 46), idle ? "Join" : "Joining...",
                    idle && _onlineCode.Trim().Length > 0, Theme.Accent, Theme.AccentBorder, Theme.Bold17) || enter && idle && _onlineCode.Trim().Length > 0)
                    ConnectOnline(create: false);
            }

            // The public games with a free seat, each joined with a click (only while there are some)
            if (_openGames.Count == 0) return;
            y += 66;
            SectionLabel(dl, min + new Vector2(MenuLabelX, y), "OPEN GAMES");
            y += 22;
            foreach (OpenGame game in _openGames.Take(MaxOpenGamesShown))
            {
                Vector2 row = min + new Vector2(MenuLabelX, y);
                dl.AddLine(row, row + new Vector2(MenuWidth - 2 * MenuLabelX, 0), Theme.U32(Theme.Border));
                Theme.DrawText(dl, Theme.Bold15, row + new Vector2(0, 7), Theme.Text, $"Game #{game.Code}");
                Theme.DrawText(dl, Theme.Regular13, row + new Vector2(0, 28), Theme.TextMuted, game.Text);
                if (DrawButton(dl, $"opengame{game.Code}", row + new Vector2(MenuWidth - 2 * MenuLabelX - 100, 9), new Vector2(100, 34), "Join", idle,
                    Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
                {
                    _onlineCode = game.Code;
                    ConnectOnline(create: false);
                }
                y += OpenGameRow;
            }
        }
        #endregion

        #region Lobby
        /// <summary>
        /// The room's lobby over the board, as the page shows it: the code and the link to share, the seats with their members
        /// and what may be done with them, the bots and the lock for the host, and the start
        /// </summary>
        private void DrawRoomLobby(RoomSimulation room)
        {
            ImDrawListPtr dl = Theme.BeginHUD("##roomlobby", Vector2.Zero, Display);
            dl.AddRectFilled(new Vector2(-8), Display + new Vector2(8), Theme.U32(Theme.WithAlpha(Theme.Background, 0.78f)));
            RoomInfo? info = room.Room;
            bool lobby = info is { Playing: false };
            int watchers = info?.Watchers.Length ?? 0;
            float height = !lobby ? 180 : 386 + LobbyChat + LobbyGameExtra + Room.SeatCount * LobbyRow + (watchers > 0 ? 36 + watchers * LobbyRow : 0);
            Vector2 min = Vector2.Round(new Vector2((Display.X - LobbyWidth) / 2, MathF.Max(Margin, (Display.Y - height) / 2 - 20)));
            Vector2 max = min + new Vector2(LobbyWidth, height);
            Theme.Glow(dl, min, max, Theme.BorderLight, 16, 0.8f);
            Theme.DrawPanel(dl, min, max, Theme.BorderLight, 16, new Color(15, 33, 86, 250), 2);

            // The code hidden or shown with a click (the setting's), as on the page. A public game's shows anyway: the start pages
            // list it, so there is nothing to hide
            string title = RoomCodes.Mask($"Game #{room.Code}", room.Code, CodeHidden(room));
            Theme.DrawText(dl, Theme.Bold22, min + new Vector2(28, 22), Theme.Text, title);
            if (info?.Public != true && DrawButton(dl, "lobbyhidecode", min + new Vector2(28 + Theme.TextSize(Theme.Bold22, title).X + 14, 22), new Vector2(110, 30),
                _settings.HideCode ? "Show code" : "Hide code", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold13))
            {
                _settings.HideCode = !_settings.HideCode;
                _settingsError = _settings.Save();
            }
            if (!lobby || info == null)
            {
                Theme.DrawText(dl, Theme.Regular15, min + new Vector2(28, 58), Theme.TextMuted, info == null ? "Coming into the room..." : "The game is starting...");
                if (DrawButton(dl, "lobbyleave", min + new Vector2(28, height - 66), new Vector2(140, 46), "Leave", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
                    LeaveRoom();
                ImGui.End();
                return;
            }
            // A refusal of the room (a seat taken meanwhile) shows a few seconds in place of the status
            if (room.Errors.Count > _lobbyErrorsSeen)
            {
                _lobbyErrorsSeen = room.Errors.Count;
                _lobbyError = (room.Errors[^1], DateTime.UtcNow);
            }
            if (_lobbyError is (string error, DateTime at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(5))
                Theme.DrawText(dl, Theme.Regular15, min + new Vector2(28, 58), new Color(255, 120, 120), error);
            // A quiet room about to close says so in place of the status, with the way to keep it open
            else if (info.StaleNotice(DateTime.UtcNow) is string closing)
            {
                dl.PushClipRect(min + new Vector2(28, 50), min + new Vector2(LobbyWidth - 28 - 150, 84), true);
                Theme.DrawText(dl, Theme.SemiBold15, min + new Vector2(28, 58), new Color(255, 226, 122), closing);
                dl.PopClipRect();
                if (DrawButton(dl, "lobbykeep", min + new Vector2(LobbyWidth - 28 - 140, 50), new Vector2(140, 32), "Keep it open", true, Theme.PanelRaised, new Color(176, 150, 70), Theme.Bold13))
                    room.SendRoom("keep");
            }
            else Theme.DrawText(dl, Theme.Regular15, min + new Vector2(28, 58), Theme.TextMuted, info.Status);

            // The invite: the link to share and its copy
            float y = 96;
            SectionLabel(dl, min + new Vector2(28, y), "INVITE");
            y += 24;
            Vector2 field = min + new Vector2(28, y);
            float fieldWidth = LobbyWidth - 56 - 132;
            dl.RoundRectFilled(field, field + new Vector2(fieldWidth, 40), Theme.U32(Theme.PanelRaised), 8);
            dl.RoundRect(field, field + new Vector2(fieldWidth, 40), Theme.U32(Theme.Border), 8);
            dl.PushClipRect(field + new Vector2(12, 0), field + new Vector2(fieldWidth - 12, 40), true);
            Theme.DrawText(dl, Theme.SemiBold15, new Vector2(field.X + 12, Theme.TopForBaseline(Theme.SemiBold15, Theme.OpticalBaseline(Theme.SemiBold15, field.Y + 20))), Theme.Text,
                RoomCodes.Mask(info.Link, info.Code, CodeHidden(room)));
            dl.PopClipRect();
            bool copied = DateTime.UtcNow - _linkCopiedAt < TimeSpan.FromSeconds(2);
            if (DrawButton(dl, "lobbycopy", min + new Vector2(LobbyWidth - 28 - 120, y), new Vector2(120, 40), copied ? "Copied" : "Copy link", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
            {
                ImGui.SetClipboardText(info.Link);
                _linkCopiedAt = DateTime.UtcNow;
            }
            y += 60;

            // The seats: who sits there, or a bot for an empty one, and what can be done
            SectionLabel(dl, min + new Vector2(28, y), "SEATS");
            y += 24;
            for (int seat = 0; seat < Room.SeatCount; seat++, y += LobbyRow)
            {
                Vector2 row = min + new Vector2(28, y);
                if (seat > 0) dl.AddLine(row + new Vector2(0, -3), row + new Vector2(LobbyWidth - 56, -3), Theme.U32(Theme.Border));
                dl.AddCircleFilled(row + new Vector2(14, 20), 13, Theme.U32(Theme.PlayerColor(seat)), 24);
                Theme.TextCentered(dl, Theme.Bold15, row + new Vector2(14, 20), Theme.TextOnPlayer(seat), (seat + 1).ToString());
                Theme.DrawText(dl, Theme.SemiBold15, row + new Vector2(38, 10), Theme.PlayerTextColor(seat), Theme.PlayerName(seat));
                RoomPerson? person = info.Seats[seat];
                if (person != null) DrawLobbyPerson(dl, row + new Vector2(118, 0), info, person);
                else Theme.DrawText(dl, Theme.Regular15, row + new Vector2(118, 10), Theme.TextMuted, "Open: a bot plays it");

                // The row's button on the right: sit or move here, watch instead, or remove the member
                Vector2 button = row + new Vector2(LobbyWidth - 56 - 130, 4);
                if (info.CanTake(seat))
                {
                    if (DrawButton(dl, $"lobbyseat{seat}", button, new Vector2(130, 32), info.MySeat == null ? "Sit here" : "Move here", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold13))
                        room.SendRoom("seat", seat: seat);
                }
                else if (person != null && person.Member == info.You && info.CanWatch)
                {
                    if (DrawButton(dl, $"lobbywatch", button, new Vector2(130, 32), "Watch instead", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold13))
                        room.SendRoom("watch");
                }
                else if (person != null && info.CanKick(person))
                {
                    if (DrawButton(dl, $"lobbykick{seat}", button, new Vector2(130, 32), "Remove", true, Theme.PanelRaised, new Color(200, 80, 80), Theme.Bold13))
                        room.SendRoom("kick", member: person.Member);
                }
            }

            // Who watches
            if (watchers > 0)
            {
                y += 12;
                SectionLabel(dl, min + new Vector2(28, y), "WATCHING");
                y += 24;
                for (int i = 0; i < watchers; i++, y += LobbyRow)
                {
                    RoomPerson watcher = info.Watchers[i];
                    Vector2 row = min + new Vector2(28, y);
                    DrawLobbyPerson(dl, row, info, watcher);
                    if (info.CanKick(watcher)
                        && DrawButton(dl, $"lobbykickw{i}", row + new Vector2(LobbyWidth - 56 - 130, 4), new Vector2(130, 32), "Remove", true, Theme.PanelRaised, new Color(200, 80, 80), Theme.Bold13))
                        room.SendRoom("kick", member: watcher.Member);
                }
            }

            // The game: the bots for the empty seats and the lock, which the host sets
            y += 12;
            SectionLabel(dl, min + new Vector2(28, y), "GAME");
            y += 26;
            Theme.DrawText(dl, Theme.SemiBold15, min + new Vector2(28, y + 9), Theme.TextSoft, "Bots");
            string[] levels = info.BotLevels;
            string[] labels = [.. levels.Select(l => l.Length > 0 ? char.ToUpperInvariant(l[0]) + l[1..] : l)];
            if (info.IsHost && levels.Length > 0)
            {
                int selected = Math.Max(0, Array.IndexOf(levels, info.Bots));
                if (DrawSegments(dl, "lobbybots", min + new Vector2(80, y), 80 * levels.Length, labels, ref selected)) room.SendRoom("bots", level: levels[selected]);
                // The lock at the right edge, as wide as its label
                const string lockLabel = "Nobody new can join";
                bool locked = info.Locked;
                DrawToggle(dl, "lobbylock", min + new Vector2(LobbyWidth - 28 - 54 - Theme.TextSize(Theme.Regular15, lockLabel).X, y + 3), lockLabel, ref locked);
                if (locked != info.Locked) room.SendRoom(locked ? "lock" : "unlock");
            }
            else
            {
                string level = info.Bots.Length > 0 ? char.ToUpperInvariant(info.Bots[0]) + info.Bots[1..] : "";
                Theme.DrawText(dl, Theme.Bold15, min + new Vector2(80, y + 9), Theme.Text, level);
                if (info.Locked) Theme.DrawText(dl, Theme.Regular15, min + new Vector2(LobbyWidth - 28 - Theme.TextSize(Theme.Regular15, "Nobody new can join").X, y + 9), Theme.TextMuted, "Nobody new can join");
            }

            // The players' decision time (the host's to pick, bots take their own time) and the map (its seed, chosen before the
            // room opened or by the host on the page)
            y += 46;
            Theme.DrawText(dl, Theme.SemiBold15, min + new Vector2(28, y + 1), Theme.TextSoft, "Decision time");
            Theme.DrawText(dl, Theme.Regular13, min + new Vector2(28, y + 21), Theme.TextMuted, "for players");
            int time = Math.Max(0, Array.FindIndex(DecisionLabels, d => d.seconds == info.DecisionTime));
            if (info.IsHost)
            {
                if (DrawSegments(dl, "lobbytime", min + new Vector2(150, y), LobbyWidth - 28 - 150, [.. DecisionLabels.Select(d => d.label)], ref time))
                    room.SendRoom("time", seconds: DecisionLabels[time].seconds);
            }
            else Theme.DrawText(dl, Theme.Bold15, min + new Vector2(150, y + 9), Theme.Text, DecisionLabels[time].label);
            y += 46;
            Theme.DrawText(dl, Theme.SemiBold15, min + new Vector2(28, y + 9), Theme.TextSoft, "Map");
            string map = info.MapSeed is uint seed ? $"Seed {seed}, desert {(info.CenterDesert ? "in the center" : "anywhere")}" : "Random";
            Theme.DrawText(dl, Theme.Regular15, min + new Vector2(150, y + 9), Theme.Text, map);
            // Public: listed on the start pages while a seat is free (the host's to switch)
            y += 46;
            Theme.DrawText(dl, Theme.SemiBold15, min + new Vector2(28, y + 9), Theme.TextSoft, "Public");
            if (info.IsHost)
            {
                bool listed = info.Public;
                DrawToggle(dl, "lobbypublic", min + new Vector2(150, y + 3), "Listed on the start pages while a seat is free", ref listed);
                if (listed != info.Public) room.SendRoom("public", on: listed);
            }
            else Theme.DrawText(dl, Theme.Regular15, min + new Vector2(150, y + 9), Theme.Text, info.Public ? "Yes, listed on the start pages" : "No");

            // The room's chat
            y += 50;
            SectionLabel(dl, min + new Vector2(28, y), "CHAT");
            y += 24;
            // The lobby's lines are seen here, so the next game's chat tab doesn't count them
            CountUnread(room, shown: true);
            DrawChatBody(room, min + new Vector2(28, y), new Vector2(LobbyWidth - 56, LobbyChatBody), "lobby");
            y += LobbyChatBody + 16;

            if (DrawButton(dl, "lobbyleave", min + new Vector2(28, y), new Vector2(140, 46), "Leave", true, Theme.PanelRaised, Theme.BorderLight, Theme.Bold15))
                LeaveRoom();
            if (info.IsHost && DrawButton(dl, "lobbystart", min + new Vector2(LobbyWidth - 28 - 220, y), new Vector2(220, 46), "Start the game", info.CanStart,
                Theme.Accent, Theme.AccentBorder, Theme.Bold17))
                room.SendRoom("start");
            ImGui.End();
        }

        private static void SectionLabel(ImDrawListPtr dl, Vector2 pos, string text) => Theme.DrawText(dl, Theme.Bold13, pos, Theme.TextFaint, text);

        /// <summary>
        /// A member in the lobby: whether they are here, their name, and who is the viewer and who the host
        /// </summary>
        private static void DrawLobbyPerson(ImDrawListPtr dl, Vector2 row, RoomInfo info, RoomPerson person)
        {
            dl.AddCircleFilled(row + new Vector2(5, 20), 4.5f, Theme.U32(person.Connected ? new Color(80, 220, 120) : Theme.TextFaint), 12);
            Theme.DrawText(dl, Theme.Bold15, row + new Vector2(16, 10), person.Connected ? Theme.Text : Theme.TextMuted, person.Name);
            float x = 16 + Theme.TextSize(Theme.Bold15, person.Name).X + 10;
            // A small tag after the name, as the page's
            void Chip(string text)
            {
                float width = Theme.TextSize(Theme.Regular13, text).X + 16;
                Vector2 a = row + new Vector2(x, 10), b = a + new Vector2(width, 20);
                dl.RoundRectFilled(a, b, Theme.U32(Theme.PanelRaised), 10);
                dl.RoundRect(a, b, Theme.U32(Theme.Border), 10);
                Theme.TextCentered(dl, Theme.Regular13, (a + b) / 2, Theme.TextSoft, text);
                x += width + 6;
            }
            if (person.Member == info.You) Chip("you");
            if (person.Member == info.Host) Chip("host");
            if (!person.Connected) Theme.DrawText(dl, Theme.Regular15, row + new Vector2(x + 4, 10), Theme.TextMuted, person.BotPlays ? "away, a bot plays" : "away");
        }

        /// <summary>
        /// Leaves the room: the game here starts over on this computer, and the menu opens
        /// </summary>
        private void LeaveRoom()
        {
            Disconnect();
            OpenMenu();
        }
        #endregion

        #region Network window and end screen
        private void DrawRoomSection(RoomSimulation room)
        {
            if (!room.IsConnected)
            {
                using (new ImGuiTextColor(new Color(255, 120, 120)))
                    UIText.Wrapped($"The connection ended: {_disconnectReason ?? room.ClosedReason ?? "closed"}.");
                if (_roomConnecting != null) ImGui.TextUnformatted("Reconnecting...");
                else
                {
                    if (ImGui.Button("Reconnect", new Vector2(160, 0))) ReconnectRoom();
                    ImGui.SameLine();
                    if (ImGui.Button("Leave", new Vector2(160, 0))) LeaveRoom();
                }
                return;
            }
            UIText.Disabled(room.Session?.Role == Role.Spectator ? "You are watching: hands stay hidden." : "A public game: you play your seat, the host starts the games.");
            ImGui.TextUnformatted(room.Link);
            ImGui.SameLine();
            if (ImGui.SmallButton("Copy")) ImGui.SetClipboardText(room.Link);
            ImGui.Spacing();
            if (ImGui.Button("Leave", new Vector2(160, 0))) LeaveRoom();
        }

        /// <summary>
        /// The end screen's way on in a room: the host takes everyone back to the lobby, the others wait for that
        /// </summary>
        private void DrawRoomEndButtons(ImDrawListPtr dl, Vector2 min, Vector2 size, RoomSimulation room)
        {
            bool host = room.Room?.IsHost == true;
            if (DrawButton(dl, "endlobby", min + new Vector2(size.X - 24 - 200, size.Y - 20 - 44), new Vector2(200, 44), "Back to the lobby", host, Theme.Accent, Theme.AccentBorder, Theme.Bold15))
                room.SendRoom("lobby");
            if (!host)
                WrapCentered(dl, Theme.Regular13, min + new Vector2(size.X / 2 + 2, size.Y - 20 - 44 + 4), 190, Theme.TextMuted, "The host takes everyone back to the lobby.");
        }

        /// <summary>
        /// After a game whose end screen was closed: under the board the host's way back to the lobby, or for the others the
        /// note that the host takes everyone there, as the page shows it
        /// </summary>
        private void DrawRoomEndBar(RoomSimulation room)
        {
            if (!State.HasEnded || !_endScreenDismissed || room.Room is not { Playing: true } info) return;
            const string note = "The host takes everyone back to the lobby for the next game.";
            Vector2 size = info.IsHost ? new Vector2(200, 44) : new Vector2(Theme.TextSize(Theme.Regular15, note).X + 40, 44);
            Vector2 min = Vector2.Round(new Vector2((Display.X - size.X) / 2, Display.Y - 18 - size.Y));
            ImDrawListPtr dl = Theme.BeginHUD("##roomendbar", min, size);
            if (info.IsHost)
            {
                if (DrawButton(dl, "endbarlobby", min, size, "Back to the lobby", true, Theme.Accent, Theme.AccentBorder, Theme.Bold15)) room.SendRoom("lobby");
            }
            else
            {
                Theme.DrawPanel(dl, min, min + size, Theme.BorderLight, 12, Theme.Panel);
                Theme.TextCentered(dl, Theme.Regular15, min + size / 2, Theme.TextSoft, note);
            }
            ImGui.End();
        }
        #endregion
    }
}
