using Client.UI;
using ImGuiNET;
using SFML.Graphics;
using Simulation;
using System.Numerics;
using Color = SFML.Graphics.Color;

namespace Client
{
    /// <summary>
    /// The room's chat in the client, as the page has it (chat.js): a section of the room's lobby, and during the game the log
    /// window's second tab, the tab not shown marked for what came meanwhile. Enter opens it, Enter sends. The server's
    /// announcements also show over the screen for a while. The lines live only in the client and in the server's memory of
    /// the room.
    /// </summary>
    public partial class GameScreen
    {
        private string _chatText = "";
        // Enter asked for the field, the field has the keys, the chat lines seen and those not yet seen (for the chat tab's mark)
        private bool _chatFocus, _chatActive;
        private int _chatSeen = -1, _chatUnread;
        private RoomSimulation? _chatRoom;
        private const float ChatInputHeight = 36;
        private static readonly Color ChatGold = new(255, 226, 122);

        // The log window's tabs in a room: which shows, and whether log lines came while the chat showed
        private enum LogTab { Log, Chat }
        private LogTab _logTab = LogTab.Log;
        private bool _logUnread;
        private int _logEntriesSeen = -1;

        /// <summary>
        /// The log window's header in a room: the game's log and the chat as tabs (as the page's), the one shown in white
        /// and underlined, the other muted with a mark for what came there meanwhile (a count of chat lines, a dot for the
        /// log). A click shows one
        /// </summary>
        private void DrawLogTabs(ImDrawListPtr dl, Vector2 at, float baseline, RoomSimulation room)
        {
            CountUnread(room, shown: _logTab == LogTab.Chat);
            int entries = _eventLog.Count;
            if (_logEntriesSeen >= 0 && entries > _logEntriesSeen && _logTab == LogTab.Chat) _logUnread = true;
            _logEntriesSeen = entries;

            float x = at.X;
            foreach ((LogTab tab, string label) in new[] { (LogTab.Log, "Game log"), (LogTab.Chat, "Chat") })
            {
                float width = Theme.TextSize(Theme.Bold17, label).X;
                bool active = _logTab == tab;
                if (Theme.HitArea($"logtab{tab}", new Vector2(x - 6, at.Y - 6), new Vector2(width + 12, baseline - at.Y + 10), out _)) ShowLogTab(tab);
                Theme.DrawText(dl, Theme.Bold17, new Vector2(x, at.Y), active ? Theme.Text : Theme.TextMuted, label);
                if (active) dl.AddLine(new Vector2(x, baseline - 1.5f), new Vector2(x + width, baseline - 1.5f), Theme.U32(Theme.AccentBorder), 3);
                int count = tab == LogTab.Chat ? _chatUnread : 0;
                bool dot = tab == LogTab.Log && _logUnread;
                if (!active && (count > 0 || dot))
                {
                    Vector2 badge = new(x + width + 6, at.Y + 2);
                    if (count > 0)
                    {
                        string text = count > 99 ? "99+" : count.ToString();
                        float w = MathF.Max(18, Theme.TextSize(Theme.Bold13, text).X + 10);
                        dl.RoundRectFilled(badge, badge + new Vector2(w, 18), Theme.U32(new Color(214, 74, 74)), 9);
                        Theme.TextCentered(dl, Theme.Bold13, badge + new Vector2(w / 2, 9), Theme.Text, text);
                        x += w + 6;
                    }
                    else
                    {
                        dl.AddCircleFilled(badge + new Vector2(4, 5), 4, Theme.U32(new Color(214, 74, 74)), 12);
                        x += 12;
                    }
                }
                x += width + 22;
            }
        }

        /// <summary>
        /// The log window's tab a room's game opens with (log or chat), for screenshots of either
        /// </summary>
        public void ShowLogTabFromCommandLine(string tab) => ShowLogTab(tab == "chat" ? LogTab.Chat : LogTab.Log);

        private void ShowLogTab(LogTab tab)
        {
            _logTab = tab;
            if (tab == LogTab.Chat) _chatUnread = 0;
            else _logUnread = false;
        }

        // Lines that came while the chat wasn't shown count as unread, for its tab's mark
        private void CountUnread(RoomSimulation room, bool shown)
        {
            // A new room starts the count over, from the lines it brought already
            if (_chatRoom != room)
            {
                _chatRoom = room;
                _chatSeen = room.ChatReceived;
                _chatUnread = 0;
            }
            if (shown) _chatUnread = 0;
            else _chatUnread += room.ChatReceived - _chatSeen;
            _chatSeen = room.ChatReceived;
        }

        /// <summary>
        /// The chat's lines and its field in a rect of the current HUD window: the newest lines at the bottom (scrolled to
        /// them when they come, unless scrolled up), each name in its seat's color, a watcher's muted, the server's in gold
        /// </summary>
        private void DrawChatBody(RoomSimulation room, Vector2 min, Vector2 size, string id)
        {
            Vector2 linesSize = new(size.X, size.Y - ChatInputHeight - 8);
            ImGui.SetCursorScreenPos(min);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 4));
            ImGui.BeginChild($"##chatlines{id}", linesSize, false, ImGuiWindowFlags.NavFlattened);
            bool atBottom = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 4;
            ImGui.PushFont(Theme.Regular15);
            ImGui.PushTextWrapPos(0);
            if (room.Chat.Count == 0)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, ColorPalette.ColorToVec4(Theme.TextFaint));
                ImGui.TextUnformatted("No messages yet.");
                ImGui.PopStyleColor();
            }
            foreach (ChatLine line in room.Chat)
            {
                bool announcement = line.Kind == ChatLine.Announcement;
                Color name = announcement ? ChatGold : line.Seat is int seat and >= 0 and < PLAYER_COUNT ? Theme.PlayerTextColor(seat) : Theme.TextMuted;
                ImGui.PushFont(Theme.SemiBold15);
                ImGui.PushStyleColor(ImGuiCol.Text, ColorPalette.ColorToVec4(name));
                ImGui.TextUnformatted($"{line.Name}:");
                ImGui.PopStyleColor();
                ImGui.PopFont();
                ImGui.SameLine();
                ImGui.PushStyleColor(ImGuiCol.Text, ColorPalette.ColorToVec4(announcement ? ChatGold : Theme.TextSoft));
                // Unformatted: ImGui.NET passes the text of Text and TextWrapped as a printf format, and a visitor's "%s" would
                // crash the client. The wrap position pushed above wraps it all the same
                ImGui.TextUnformatted(line.Text);
                ImGui.PopStyleColor();
            }
            ImGui.PopTextWrapPos();
            ImGui.PopFont();
            if (atBottom) ImGui.SetScrollHereY(1f);
            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            // The field and its button
            Vector2 field = min + new Vector2(0, size.Y - ChatInputHeight);
            ImDrawListPtr dl = ImGui.GetWindowDrawList();
            float fieldWidth = size.X - 88;
            dl.RoundRectFilled(field, field + new Vector2(fieldWidth, ChatInputHeight), Theme.U32(Theme.PanelRaised), 8);
            dl.RoundRect(field, field + new Vector2(fieldWidth, ChatInputHeight), Theme.U32(_chatFocus || _chatActive ? Theme.AccentBorder : Theme.BorderLight), 8);
            ImGui.SetCursorScreenPos(field + new Vector2(10, (ChatInputHeight - ImGui.GetFrameHeight()) / 2));
            ImGui.SetNextItemWidth(fieldWidth - 20);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, Vector4.Zero);
            if (_chatFocus)
            {
                ImGui.SetKeyboardFocusHere();
                _chatFocus = false;
            }
            Vector2 textAt = ImGui.GetCursorScreenPos() + ImGui.GetStyle().FramePadding;
            bool entered = ImGui.InputText($"##chatfield{id}", ref _chatText, RoomChat.MaxLength, ImGuiInputTextFlags.EnterReturnsTrue);
            _chatActive = ImGui.IsItemActive();
            // The hint while the field is empty (this ImGui has no field with a hint of its own)
            if (_chatText.Length == 0 && !_chatActive) dl.AddText(textAt, Theme.U32(Theme.TextFaint), "Say something (Enter)");
            ImGui.PopStyleColor(3);
            bool clicked = DrawButton(dl, $"chatsend{id}", field + new Vector2(fieldWidth + 8, 0), new Vector2(80, ChatInputHeight), "Send", _chatText.Trim().Length > 0,
                Theme.Accent, Theme.AccentBorder, Theme.Bold15);
            if ((entered || clicked) && _chatText.Trim().Length > 0)
            {
                room.SendChat(_chatText);
                _chatText = "";
                // The field keeps the keys for the next line
                _chatFocus = entered;
            }
        }

        /// <summary>
        /// The server's last announcement over the screen, for 15 seconds after it came
        /// </summary>
        private void DrawAnnouncement(RoomSimulation room)
        {
            if (room.LastAnnouncement is not ChatLine line || DateTime.UtcNow - room.AnnouncementCameAt > TimeSpan.FromSeconds(15)) return;
            string text = $"{line.Name}: {line.Text}";
            float width = MathF.Min(640, Theme.TextSize(Theme.SemiBold17, text).X + 40);
            Vector2 min = Vector2.Round(new Vector2((Display.X - width) / 2, 76));
            ImDrawListPtr dl = Theme.BeginHUD("##announcement", min, new Vector2(width, 48));
            Theme.DrawPanel(dl, min, min + new Vector2(width, 44), new Color(176, 150, 70), 14, new Color(40, 34, 10, 248), 2);
            dl.PushClipRect(min + new Vector2(20, 0), min + new Vector2(width - 20, 44), true);
            Theme.DrawText(dl, Theme.SemiBold17, min + new Vector2(20, 10), ChatGold, text);
            dl.PopClipRect();
            ImGui.End();
        }
    }
}
