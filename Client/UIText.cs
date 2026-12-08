using ImGuiNET;
using System.Numerics;

namespace Client
{
    /// <summary>
    /// ImGui's text calls without a format. ImGui.NET hands the text of Text, TextWrapped, TextColored, TextDisabled and the
    /// like to ImGui as a printf format, so a % in it (a name, a server's message, a file name, a chat line) reads arguments
    /// that aren't there, and "%s%s%s" crashes the client. These draw any text as it is, through TextUnformatted, with the
    /// wrap or the color pushed around it. The client calls no ImGui format function anywhere else (a test checks).
    /// </summary>
    public static class UIText
    {
        /// <summary>
        /// The text as it is (ImGui.Text without the format)
        /// </summary>
        public static void Text(string text) => ImGui.TextUnformatted(text);

        /// <summary>
        /// The text wrapped at the window's edge (ImGui.TextWrapped without the format)
        /// </summary>
        public static void Wrapped(string text)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
        }

        /// <summary>
        /// The text in a color (ImGui.TextColored without the format)
        /// </summary>
        public static void Colored(Vector4 color, string text)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.TextUnformatted(text);
            ImGui.PopStyleColor();
        }

        /// <summary>
        /// The text in the style's disabled color (ImGui.TextDisabled without the format)
        /// </summary>
        public static void Disabled(string text) => Colored(ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled], text);
    }
}
