using Client.UI;
using ImGuiNET;
using SFML.Graphics;
using Simulation;
using System.Numerics;
using Color = SFML.Graphics.Color;

namespace Client
{
    /// <summary>
    /// The room's chat in the client, as the page has it (chat.js): a section of the room's lobby, and during the game a panel
    /// in the left column between the seat panels and the hand, or a button that opens it where that column is too short.
    /// Enter opens it, Enter sends. The server's announcements also show over the screen for a while. The lines live only in
    /// the client and in the server's memory of the room.
    /// </summary>
    public partial class GameScreen
    {
        private string _chatText = "";
        // Enter asked for the field; the compact chat is open; the chat lines seen (for the unread count and the scroll)
        private bool _chatFocus, _chatOpen, _chatActive;
        private int _chatSeen = -1, _chatUnread;
        private RoomSimulation? _chatRoom;
        private const float ChatMinHeight = 120, ChatInputHeight = 36;
        private static readonly Color ChatGold = new(255, 226, 122);

        // The column's rect between the seat panels and the hand panel, in the client's layout
        private (Vector2 min, Vector2 size) ChatColumn()
        {
            float top = SeatTop + PLAYER_COUNT * (SeatHeight + SeatGap) + 12;
            float bottom = Display.Y - Margin - 194 - 12;
            return (new Vector2(Margin, top), new Vector2(ColumnWidth, bottom - top));
        }

        /// <summary>
        /// The chat over the game: the panel in the left column, or its button with the panel it opens
        /// </summary>
        private void DrawChatPanel(RoomSimulation room)
        {
            (Vector2 min, Vector2 size) = ChatColumn();
            CountUnread(room, shown: size.Y >= ChatMinHeight || _chatOpen);
            if (size.Y < ChatMinHeight)
            {
                // Too short: a button at the column's top, and the panel above the hand while open
                Vector2 buttonMin = new(Margin, MathF.Min(min.Y, Display.Y - Margin - 194 - 44));
                ImDrawListPtr bl = Theme.BeginHUD("##chatbutton", buttonMin, new Vector2(140, 36));
                string label = _chatOpen ? "Close chat" : _chatUnread > 0 ? $"Chat ({_chatUnread})" : "Chat";
                if (DrawButton(bl, "chattoggle", buttonMin, new Vector2(140, 36), label, true, Theme.Panel, Theme.BorderLight, Theme.Bold15))
                {
                    _chatOpen = !_chatOpen;
                    if (_chatOpen) _chatFocus = true;
                }
                ImGui.End();
                if (!_chatOpen) return;
                float height = MathF.Min(320, buttonMin.Y - 8 - SeatTop);
                min = new Vector2(Margin, buttonMin.Y - 8 - height);
                size = new Vector2(ColumnWidth, height);
            }

            ImDrawListPtr dl = Theme.BeginHUD("##chat", min, size + new Vector2(0, 8));
            Theme.DrawPanel(dl, min, min + size);
            Theme.DrawText(dl, Theme.Bold17, min + new Vector2(20, 12), Theme.Text, "Chat");
            dl.AddLine(min + new Vector2(16, 42), min + new Vector2(size.X - 16, 42), Theme.U32(Theme.Border));
            DrawChatBody(room, min + new Vector2(16, 50), size - new Vector2(32, 62), "game");
            ImGui.End();
        }

        // Lines that came while the chat wasn't shown count as unread, for the compact button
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
                ImGui.TextWrapped(line.Text);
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
