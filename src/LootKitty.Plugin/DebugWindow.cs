using System.Numerics;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Sessions;
using LootKitty.Core.Treasure;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LootKitty.Plugin;

/// <summary>Developer view: session transitions, events, debug log by category, capability probe and catalog browser.</summary>
internal sealed class DebugWindow : Window
{
    private readonly SessionController sessions;
    private readonly DebugLog log;
    private readonly CapabilityProbe probe;
    private readonly TreasureCatalog catalog;
    private int categoryFilter = -1;
    private uint catalogRank;

    public DebugWindow(SessionController sessions, DebugLog log, CapabilityProbe probe, TreasureCatalog catalog)
        : base("LootKitty Debug###LootKittyDebug")
    {
        this.sessions = sessions;
        this.log = log;
        this.probe = probe;
        this.catalog = catalog;
        Size = new Vector2(760, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PreDraw() => Theme.Push();

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("##dbg")) return;
        if (ImGui.BeginTabItem("Capability probe"))
        {
            DrawProbe();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("Session state"))
        {
            DrawSession();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("Log"))
        {
            DrawLog();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("Treasure catalog"))
        {
            DrawCatalog();
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }

    private void DrawProbe()
    {
        if (ImGui.Button("Run probe")) probe.Run();
        ImGui.SameLine();
        if (ImGui.Button("Copy results") && probe.Last.Count > 0) ImGui.SetClipboardText(probe.AsText());
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, probe.LastRunUtc is { } t ? $"last run {t.ToLocalTime():HH:mm:ss}" : "not run yet");
        Theme.Hint("Read-only checks. For the treasure-location test: decipher a map, open it from the Key Items window, then run again; also run while standing at a revealed coffer.");
        ImGui.BeginChild("##probe", Vector2.Zero, false);
        foreach (var l in probe.Last)
        {
            ImGui.TextColored(l.IsGood ? Theme.Green : Theme.Gray, l.IsGood ? "[ok]  " : "[--]  ");
            ImGui.SameLine();
            ImGui.TextColored(Theme.Gold, l.Area);
            ImGui.SameLine(150);
            ImGui.TextWrapped(l.Finding);
        }
        ImGui.EndChild();
    }

    private void DrawSession()
    {
        var engine = sessions.Engine;
        if (engine is null)
        {
            Theme.Hint("No session.");
            return;
        }
        var d = engine.Data;
        ImGui.TextUnformatted($"Session {d.SessionId} · schema {d.SchemaVersion} · {SessionStateRules.Label(d.State)} · dest rev {d.DestinationRevision} · local seq {d.LastLocalSequence}{(d.IsSimulated ? " · SIMULATED" : "")}");
        ImGui.TextUnformatted($"Allowed next: {string.Join(", ", SessionStateRules.NextStates(d.State))}");
        ImGui.Separator();
        Theme.Heading("Transitions");
        ImGui.BeginChild("##tr", new Vector2(0, 180), true);
        foreach (var t in d.Transitions.AsEnumerable().Reverse())
            ImGui.TextUnformatted($"{t.Utc.ToLocalTime():HH:mm:ss} {t.From} → {t.To}{(t.IsOverride ? " [override]" : "")} · {t.Reason} · {t.Actor}");
        ImGui.EndChild();
        Theme.Heading("Events");
        ImGui.BeginChild("##ev", Vector2.Zero, true);
        foreach (var e in d.Events.AsEnumerable().Reverse().Take(300))
            ImGui.TextUnformatted($"#{e.Sequence} {e.Utc.ToLocalTime():HH:mm:ss} {e.Kind} · {e.Detail} · {e.Actor}");
        ImGui.EndChild();
    }

    private void DrawLog()
    {
        var names = new[] { "All" }.Concat(Enum.GetNames<DebugCategory>()).ToArray();
        var idx = categoryFilter + 1;
        ImGui.SetNextItemWidth(180);
        if (ImGui.Combo("Category", ref idx, names, names.Length)) categoryFilter = idx - 1;
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear")) log.Clear();
        ImGui.BeginChild("##log", Vector2.Zero, true);
        foreach (var e in log.Snapshot(categoryFilter < 0 ? null : (DebugCategory)categoryFilter).AsEnumerable().Reverse())
            ImGui.TextUnformatted($"{e.Utc.ToLocalTime():HH:mm:ss} [{e.Category}] {e.Message}");
        ImGui.EndChild();
    }

    private void DrawCatalog()
    {
        ImGui.TextUnformatted($"{catalog.RankCount} map types · {catalog.SpotCount} spots · {catalog.Problems.Count} problems");
        foreach (var p in catalog.Problems.Take(20)) ImGui.TextColored(Theme.Orange, p);
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("Map type", catalog.Rank(catalogRank)?.ItemName ?? "Choose…"))
        {
            foreach (var r in catalog.PlayableRanks)
                if (ImGui.Selectable($"{r.RankId}: {r.ItemName}", r.RankId == catalogRank)) catalogRank = r.RankId;
            ImGui.EndCombo();
        }
        if (catalog.Rank(catalogRank) is not { } rank) return;
        ImGui.TextUnformatted($"Key item {rank.KeyItemId} \"{rank.KeyItemName}\" · party {rank.MaxPartySize} · portal {(rank.CanOpenPortal ? "yes" : "no")}");
        ImGui.BeginChild("##spots", Vector2.Zero, true);
        foreach (var s in catalog.Spots(rank.RankId))
            ImGui.TextUnformatted($"#{s.SpotIndex,-3} {s.ZoneName,-28} X {s.MapX,5:0.0}  Y {s.MapY,5:0.0}   world {s.WorldX:0.0},{s.WorldY:0.0},{s.WorldZ:0.0}  terr {s.TerritoryId} map {s.MapId}");
        ImGui.EndChild();
    }
}
