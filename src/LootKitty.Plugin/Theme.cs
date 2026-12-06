using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace LootKitty.Plugin;

/// <summary>Charcoal, warm gold, soft pink. Status colours always come with a text label (never colour alone).</summary>
internal static class Theme
{
    public static readonly Vector4 Charcoal = new(0.11f, 0.11f, 0.12f, 1f);
    public static readonly Vector4 Panel = new(0.15f, 0.15f, 0.17f, 1f);
    public static readonly Vector4 PanelHover = new(0.20f, 0.20f, 0.23f, 1f);
    public static readonly Vector4 Gold = new(0.89f, 0.71f, 0.36f, 1f);
    public static readonly Vector4 GoldDim = new(0.55f, 0.44f, 0.24f, 1f);
    public static readonly Vector4 Pink = new(0.95f, 0.58f, 0.72f, 1f);
    public static readonly Vector4 Text = new(0.92f, 0.91f, 0.89f, 1f);
    public static readonly Vector4 Dim = new(0.62f, 0.62f, 0.65f, 1f);

    // Lost Kitty status scale (Phase 4 uses the same colours).
    public static readonly Vector4 Green = new(0.45f, 0.82f, 0.55f, 1f);
    public static readonly Vector4 Blue = new(0.48f, 0.70f, 0.98f, 1f);
    public static readonly Vector4 Yellow = new(0.95f, 0.80f, 0.35f, 1f);
    public static readonly Vector4 Orange = new(0.98f, 0.60f, 0.30f, 1f);
    public static readonly Vector4 Red = new(0.95f, 0.40f, 0.40f, 1f);
    public static readonly Vector4 Gray = new(0.55f, 0.55f, 0.58f, 1f);

    private const int ColorCount = 13;
    private const int VarCount = 4;

    public static void Push()
    {
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Charcoal);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Panel);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, Panel);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, PanelHover);
        ImGui.PushStyleColor(ImGuiCol.Button, Panel);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, PanelHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, GoldDim);
        ImGui.PushStyleColor(ImGuiCol.Tab, Panel);
        ImGui.PushStyleColor(ImGuiCol.TabHovered, GoldDim);
        ImGui.PushStyleColor(ImGuiCol.TabActive, GoldDim);
        ImGui.PushStyleColor(ImGuiCol.Header, Panel);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, PanelHover);
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Gold);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f));
    }

    public static void Pop()
    {
        ImGui.PopStyleVar(VarCount);
        ImGui.PopStyleColor(ColorCount);
    }

    public static void Heading(string text)
    {
        ImGui.TextColored(Gold, text);
    }

    public static void Hint(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, Dim);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// <summary>Clearly labelled not-yet-built notice: no fake controls.</summary>
    public static void NotBuilt(string phase, string what)
    {
        ImGui.Spacing();
        ImGui.TextColored(Pink, $"Not built yet · {phase}");
        Hint(what);
    }
}
