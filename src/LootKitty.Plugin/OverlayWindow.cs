using System.Numerics;
using LootKitty.Core.Economy;
using LootKitty.Core.Overlay;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

/// <summary>
/// The compact overlay: one small window that shows what matters right now (travel, treasure, door vote, rewards), so
/// the main window can stay closed. Movable, resizable, lockable; hides in cutscenes, combat or other duties if chosen.
/// It never opens anything by itself.
/// </summary>
internal sealed class OverlayWindow : Window
{
    private readonly SessionController sessions;
    private readonly LootKittySettings settings;
    private readonly Action saveSettings;
    private readonly LostKittyService lostKitty;
    private readonly DungeonService dungeon;
    private readonly EconomyService economy;
    private readonly DoorDemocracyPanel doors;
    private readonly KittyExpressPanel express;
    private readonly ICondition condition;
    private readonly Action openMain;

    public OverlayWindow(SessionController sessions, LootKittySettings settings, Action saveSettings, KittyExpressService expressService,
        LostKittyService lostKitty, DungeonService dungeon, EconomyService economy, ICondition condition, Action<MainTab> openMain)
        : base("LootKitty overlay###LootKittyOverlay")
    {
        this.sessions = sessions;
        this.settings = settings;
        this.saveSettings = saveSettings;
        this.lostKitty = lostKitty;
        this.dungeon = dungeon;
        this.economy = economy;
        this.condition = condition;
        this.openMain = () => openMain(MainTab.Dashboard);
        doors = new DoorDemocracyPanel(sessions, dungeon, settings, saveSettings);
        express = new KittyExpressPanel(sessions, expressService, lostKitty, () => openMain(MainTab.Party));
        Size = new Vector2(330, 260);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(240, 120), MaximumSize = new Vector2(900, 900) };
        RespectCloseHotkey = false;
        IsOpen = settings.ShowOverlay;
    }

    public override void OnClose()
    {
        if (!settings.ShowOverlay) return;
        settings.ShowOverlay = false;
        saveSettings();
    }

    public override bool DrawConditions()
    {
        if (settings.OverlayHideWithoutSession && sessions.Engine is not { IsActive: true }) return false;
        if (settings.OverlayHideInCutscenes && (condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78]))
            return false;
        if (settings.OverlayHideInCombat && condition[ConditionFlag.InCombat]) return false;
        var bound = condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
        // Treasure content counts as a duty too (the coffer fight, the dungeon): the overlay is wanted there.
        var treasure = dungeon.InTreasureDungeon || SessionStateRules.IsInsideTreasureContent(sessions.Engine?.State ?? SessionState.Idle);
        if (settings.OverlayHideInOtherDuties && bound && !treasure) return false;
        return true;
    }

    public override void PreDraw()
    {
        Theme.Push();
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse
            | (settings.OverlayLocked ? ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize : ImGuiWindowFlags.None);
        BgAlpha = Math.Clamp(settings.OverlayOpacity, 0.2f, 1f);
    }

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        if (sessions.Engine is not { IsActive: true } engine || sessions.Actions is not { } actions)
        {
            Theme.Hint("No session running.");
            if (ImGui.SmallButton("Open LootKitty")) openMain();
            return;
        }
        var now = sessions.Now;
        var mode = OverlayModes.For(engine.Data, now);
        DrawHeader(engine, mode);
        ImGui.Separator();
        switch (mode)
        {
            case OverlayMode.Vote:
                doors.DrawDashboard(engine, actions, scale: 1.6f);
                break;
            case OverlayMode.Treasure:
                DrawTreasure(engine);
                break;
            case OverlayMode.AfterMap:
                DrawRewards(engine, now);
                ImGui.Separator();
                DrawTravel();
                break;
            default:
                DrawTravel();
                break;
        }
    }

    private void DrawHeader(SessionEngine engine, OverlayMode mode)
    {
        ImGui.TextColored(Theme.Gold, mode switch
        {
            OverlayMode.Vote => "Door vote",
            OverlayMode.Treasure => "Treasure!",
            OverlayMode.AfterMap => "Map done",
            _ => "Kitty Express",
        });
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, $"{engine.CompletedCount} done · {engine.RemainingCount} left");
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - 52));
        if (ImGui.SmallButton(settings.OverlayLocked ? "Unlock" : "Lock"))
        {
            settings.OverlayLocked = !settings.OverlayLocked;
            saveSettings();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Locked: the overlay can't be moved or resized. Right-click the title bar to close it; Settings → Overlay for more.");
        if (lostKitty.Me is { IsLost: true } me)
            ImGui.TextColored(Theme.Red, me.Status == Core.LostKitty.TravelStatus.WrongInstance ? "You're in another instance than the party." : "The party is in another zone!");
    }

    private void DrawTravel() => express.Draw(compact: true);

    private void DrawTreasure(SessionEngine engine)
    {
        if (engine.CurrentEntry is not { } cur)
        {
            Theme.Hint("No current map.");
            return;
        }
        ImGui.TextUnformatted($"{cur.Owner}'s {cur.MapType}");
        ImGui.TextColored(Theme.Dim, $"{Status(cur.Status)}{(dungeon.InTreasureDungeon ? " · in the dungeon" : "")}");
        var doorsOpened = engine.Data.Decisions.Count(d => !d.Cancelled && d.MapId == cur.Id && d.Result == Core.Dungeon.DecisionResult.Success);
        if (doorsOpened > 0) ImGui.TextUnformatted($"Doors opened on this map: {doorsOpened}");
        var total = engine.Data.Queue.Count;
        ImGui.TextUnformatted($"Session: map {Math.Min(engine.CompletedCount + 1, total)} of {total}");
        if (!settings.ReducedAnimation && total > 0) ImGui.ProgressBar((float)engine.CompletedCount / total, new Vector2(-1, 6), "");
        DrawMapLoot(engine, cur);
    }

    private void DrawRewards(SessionEngine engine, DateTimeOffset now)
    {
        if (OverlayModes.RewardsMap(engine.Data, now) is { } map)
        {
            ImGui.TextUnformatted($"{map.Owner}'s {map.MapType}");
            DrawMapLoot(engine, map);
        }
        var report = economy.Report(engine);
        ImGui.TextColored(Theme.Dim, "Tonight, estimated:");
        ImGui.SameLine();
        ImGui.TextColored(Theme.Gold, ProfitCalculator.Gil(report.Total.EstimatedNet));
    }

    /// <summary>This map's loot that this PC knows of (yours, and the party's if they share it).</summary>
    private void DrawMapLoot(SessionEngine engine, QueueEntry map)
    {
        var loot = engine.AllLoot.Where(r => r.MapId == map.Id && !r.Removed).ToList();
        if (loot.Count == 0) return;
        var line = ProfitCalculator.Line("map", "", loot, [], economy.Price);
        var items = loot.Count(r => !r.IsGil);
        ImGui.TextColored(Theme.Green, $"+{line.DirectGil:N0} gil");
        ImGui.SameLine();
        ImGui.TextUnformatted($"· {items} item{(items == 1 ? "" : "s")}{(line.EstimatedValue > 0 ? $" (~{line.EstimatedValue:N0} gil)" : "")}");
    }

    private static string Status(MapStatus s) => s switch
    {
        MapStatus.AtLocation => "At the treasure",
        MapStatus.InCombat => "Fighting the treasure guardians",
        MapStatus.PortalOpened => "A portal appeared!",
        MapStatus.InsideDungeon => "Inside the treasure dungeon",
        MapStatus.Traveling => "On the way",
        _ => s.ToString(),
    };
}
