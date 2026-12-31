using System.Numerics;
using LootKitty.Core.About;
using LootKitty.Core.Settings;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LootKitty.Plugin;

/// <summary>
/// "What's new in LootKitty": the changelog shipped with the plugin (Wardrobe's design). Opens by itself once
/// after an update (only the versions the player has not seen yet) and on demand with <c>/lk changelog</c>,
/// which shows every version.
/// </summary>
internal sealed class WhatsNewWindow : Window
{
    private readonly LootKittySettings config;
    private readonly Action save;
    private readonly Lazy<IReadOnlyList<ReleaseNotesEntry>> all = new(ReleaseNotes.LoadEmbedded);
    private IReadOnlyList<ReleaseNotesEntry> shown = [];
    private bool onlyNew;

    public WhatsNewWindow(LootKittySettings config, Action save)
        : base("What's new in LootKitty###LootKittyWhatsNew")
    {
        this.config = config;
        this.save = save;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 300), MaximumSize = new Vector2(2000, 3000) };
        Size = new Vector2(620, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        IsOpen = false;
    }

    /// <summary>Every version's notes, newest first.</summary>
    public void ShowAll()
    {
        shown = all.Value;
        onlyNew = false;
        IsOpen = true;
    }

    /// <summary>
    /// Opens the window when this version's notes have not been shown on this install yet, then records the
    /// version so it opens only once per update.
    /// </summary>
    public void ShowIfUpdated(Version current)
    {
        var lastSeen = Version.TryParse(config.LastSeenChangelog, out var v) ? v : null;
        var fresh = ReleaseNotes.NewSince(all.Value, lastSeen, current);
        if (fresh.Count > 0)
        {
            shown = fresh;
            onlyNew = true;
            IsOpen = true;
        }

        if (lastSeen is null || ReleaseNotes.Normalize(lastSeen) < ReleaseNotes.Normalize(current))
        {
            config.LastSeenChangelog = current.ToString();
            save();
        }
    }

    public override void PreDraw() => Theme.Push();

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        if (onlyNew)
            ImGui.TextColored(Theme.Dim, "LootKitty was updated. Here is what changed since you last used it.");
        if (shown.Count == 0)
        {
            ImGui.TextColored(Theme.Dim, "No release notes were found in this build.");
            return;
        }

        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        if (ImGui.BeginChild("##notes", new Vector2(0, -footer), true))
        {
            foreach (var entry in shown)
            {
                ImGui.TextColored(Theme.Gold, entry.Date is null ? $"Version {entry.Version}" : $"Version {entry.Version} — {entry.Date}");
                ImGui.Separator();
                foreach (var line in entry.Lines)
                    DrawLine(line);
                ImGui.Spacing();
                ImGui.Spacing();
            }
        }

        ImGui.EndChild();

        var more = onlyNew && shown.Count < all.Value.Count;
        if (more && ImGui.Button("Show all versions"))
            ShowAll();
        if (more)
            ImGui.SameLine();
        if (ImGui.Button("Close"))
            IsOpen = false;
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, "Open this again any time with /lk changelog");
    }

    private static void DrawLine(string line)
    {
        if (line.Trim().Length == 0)
        {
            ImGui.Spacing();
            return;
        }

        var (bullet, depthLevel, text) = ReleaseNotes.Format(line);
        var depth = depthLevel * 16f;
        if (depth > 0)
            ImGui.Indent(depth);
        if (bullet)
            ImGui.Bullet();
        ImGui.TextWrapped(text);
        if (depth > 0)
            ImGui.Unindent(depth);
    }
}
