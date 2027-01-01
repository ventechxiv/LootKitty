using System.Numerics;
using LootKitty.Core.Dungeon;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Notifications;
using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using LootKitty.Core.Treasure;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

internal enum MainTab
{
    Dashboard,
    MapQueue,
    KittyExpress,
    Party,
    DoorDemocracy,
    Profit,
    Leaderboards,
    History,
    Settings,
}

internal sealed class MainWindow : Window
{
    private readonly SessionController sessions;
    private readonly TreasureCatalog catalog;
    private readonly SessionRepository repository;
    private readonly LootKittySettings settings;
    private readonly Action saveSettings;
    private readonly IPartyList party;
    private readonly MapDetectionService detection;
    private readonly KittyExpressPanel express;
    private readonly PartySessionService partySessions;
    private readonly LostKittyService lostKitty;
    private readonly DoorDemocracyPanel doors;
    private readonly EconomyService economy;
    private readonly ProfitPanel profit;
    private readonly LeaderboardsPanel ranks;
    private readonly Action<bool> showOverlay;
    private Guid? recapShown;
    private string recapText = "";
    private SessionData? recapData;
    private DateTime recapBuilt;
    private string lostKittyMessage = "";
    private Guid? dragged;
    private bool typeCoordinates;
    private float typedX = 20f;
    private float typedY = 20f;

    private MainTab? requestedTab;
    private string newSessionName = "Map night";

    // Add-map form
    private int ownerIndex;
    private uint selectedRank;
    private uint selectedTerritory;
    private int selectedSpot = -1;

    private string manualName = "";
    private string manualWorld = "";
    private IReadOnlyList<SessionSummary>? history;
    private int historyVersion = -1;

    public MainWindow(SessionController sessions, TreasureCatalog catalog, SessionRepository repository, LootKittySettings settings, Action saveSettings, IPartyList party, MapDetectionService detection, KittyExpressService expressService, PartySessionService partySessions, LostKittyService lostKitty, DungeonService dungeon, EconomyService economy, Action<bool> showOverlay)
        : base("LootKitty###LootKittyMain")
    {
        this.sessions = sessions;
        this.catalog = catalog;
        this.repository = repository;
        this.settings = settings;
        this.saveSettings = saveSettings;
        this.party = party;
        this.detection = detection;
        this.partySessions = partySessions;
        this.lostKitty = lostKitty;
        doors = new DoorDemocracyPanel(sessions, dungeon, settings, saveSettings);
        this.economy = economy;
        this.showOverlay = showOverlay;
        profit = new ProfitPanel(sessions, economy, settings, saveSettings);
        ranks = new LeaderboardsPanel(sessions, repository, economy, settings);
        express = new KittyExpressPanel(sessions, expressService, lostKitty, () => Open(MainTab.Party));
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(520, 420), MaximumSize = new Vector2(1600, 1400) };
        Size = new Vector2(640, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Open(MainTab tab)
    {
        IsOpen = true;
        requestedTab = tab;
    }

    public override void PreDraw() => Theme.Push();

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        DrawHeader();
        if (sessions.LastMessage is { } msg)
        {
            if (ImGui.SmallButton("OK##dismiss")) sessions.LastMessage = null;
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Pink);
            ImGui.TextWrapped(msg);
            ImGui.PopStyleColor();
        }
        ImGui.Separator();

        if (!ImGui.BeginTabBar("##lktabs")) return;
        Tab(MainTab.Dashboard, "Dashboard", DrawDashboard);
        Tab(MainTab.MapQueue, "Map Queue", DrawQueue);
        Tab(MainTab.KittyExpress, "Kitty Express", () => express.Draw(compact: false));
        Tab(MainTab.Party, "Party / Lost Kitty", DrawParty);
        Tab(MainTab.DoorDemocracy, "Door Democracy", doors.Draw);
        Tab(MainTab.Profit, "Profit Tracker", profit.Draw);
        Tab(MainTab.Leaderboards, "Leaderboards", ranks.Draw);
        Tab(MainTab.History, "Session History", DrawHistory);
        Tab(MainTab.Settings, "Settings", DrawSettings);
        ImGui.EndTabBar();
        requestedTab = null;
    }

    private void Tab(MainTab tab, string label, Action draw)
    {
        var flags = requestedTab == tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (!ImGui.BeginTabItem(label, flags)) return;
        ImGui.BeginChild($"##{tab}", Vector2.Zero, false);
        draw();
        ImGui.EndChild();
        ImGui.EndTabItem();
    }

    private static void Icon(FontAwesomeIcon icon, Vector4 color)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.TextColored(color, icon.ToIconString());
        ImGui.PopFont();
    }

    private void DrawHeader()
    {
        Icon(FontAwesomeIcon.Cat, Theme.Gold);
        ImGui.SameLine();
        ImGui.TextColored(Theme.Gold, "LootKitty");
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, "Find treasure. Make gil. Blame the kitty.");
        if (sessions.Engine?.Data.IsSimulated == true)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Pink, "[SIMULATED SESSION]");
        }
    }

    // ---- Dashboard -----------------------------------------------------------------------------------------------

    private void DrawDashboard()
    {
        var engine = sessions.Engine;
        if (engine is null)
        {
            Theme.Heading("No session running");
            Theme.Hint("Start a session to build tonight's map queue on this PC, or create / join a multiplayer session below so the whole party shares one queue.");
            ImGui.SetNextItemWidth(240);
            ImGui.InputText("Session name", ref newSessionName, 64);
            if (ImGui.Button("Start session")) partySessions.StartSession(newSessionName);
            if (partySessions.Party is { IsParty: true } && settings.AutoPartySessions)
                Theme.Hint("You're in a party: starting joins your party's session, or shares a new one with them.");
            if (settings.DevelopmentMode)
            {
                ImGui.SameLine();
                if (ImGui.Button("Start simulated session")) sessions.Start(newSessionName + " (sim)", simulated: true);
            }
            ImGui.Separator();
            DrawMultiplayer();
            return;
        }

        var d = engine.Data;
        var now = sessions.Now;
        Theme.Heading(d.Name);
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, $"· {SessionStateRules.Label(d.State)}");
        ImGui.Separator();
        DrawMultiplayer();
        if (sessions.IsMultiplayer && !d.Imported) return;
        ImGui.Separator();

        ImGui.Columns(2, "##dash", false);
        Stat("Maps completed", $"{engine.CompletedCount}");
        Stat("Maps remaining", $"{engine.RemainingCount}");
        Stat("Portals opened", $"{d.Queue.Count(e => e.Portal == PortalOutcome.PortalOpened)}");
        ImGui.NextColumn();
        Stat("Duration", FormatDuration(d.Duration(now)));
        Stat("Players", $"{d.Participants.Count}/8");
        var report = economy.Report(engine);
        Stat("Estimated profit", report.Total.EstimatedNet == 0 && report.Total.Items == 0 && report.Total.DirectGil == 0 ? "–" : Core.Economy.ProfitCalculator.Gil(report.Total.EstimatedNet));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Gil and recorded sales, plus the estimated value of unsold loot ({economy.PriceNote}), minus costs. Details: Profit Tracker.");
        ImGui.Columns(1);
        var awards = Core.Economy.Recap.AllAwards(d, report, DoorDemocracyPanel.ExcludedKeys(sessions, settings), settings.TeasingTitles, settings.LostKittyEnabled && settings.TrackLostKittyStats);
        foreach (var a in awards.Take(4))
        {
            ImGui.TextColored(Theme.Pink, a.Title + ":");
            ImGui.SameLine();
            ImGui.TextUnformatted(a.Name);
            ImGui.SameLine();
        }
        if (awards.Count > 0) ImGui.NewLine();
        if (engine.ActiveDecision is not null && sessions.Actions is { } voteActions)
        {
            ImGui.Separator();
            doors.DrawDashboard(engine, voteActions);
        }
        ImGui.Separator();

        Theme.Heading("Kitty Express");
        express.Draw(compact: true);
        ImGui.Separator();
        Theme.Heading("Current map");
        if (engine.CurrentEntry is { } cur)
        {
            ImGui.TextUnformatted($"{cur.Owner} · {cur.MapType} · {cur.Status}");
            ImGui.TextUnformatted(cur.Location is { } loc ? $"{loc.ZoneName} · {loc.CoordinateText} ({ConfidenceLabel(loc.Confidence)})" : "Location not set yet");
        }
        else
        {
            Theme.Hint("None. Add maps on the Map Queue tab, then press Next map.");
        }
        if (engine.NextEligible() is { } next)
            ImGui.TextColored(Theme.Dim, $"Up next: {next.Owner} · {next.MapType}{(next.Location is { } nl ? $" · {nl.ZoneName}" : "")}");

        ImGui.Spacing();
        if (ImGui.Button("Next map")) sessions.Show(sessions.Actions!.Advance());
        ImGui.SameLine();
        if (ImGui.Button(settings.ShowOverlay ? "Hide overlay" : "Overlay")) showOverlay(!settings.ShowOverlay);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("The compact overlay: what matters right now, without this window.");
        ImGui.SameLine();
        var endLabel = sessions.Sync is { IsHost: false } ? "Leave session" : sessions.IsMultiplayer ? "End for everyone" : "End session";
        var lastMap = sessions.Actions is { CanHost: true } ? QueueFollowUp.LastMap(sessions.Expected!.Data) : null;
        if (ImGui.Button(endLabel))
        {
            lastMapDone = lastMap is not null && QueueFollowUp.LooksDone(sessions.Expected!.Data, lastMap, engine.AllLoot.Any(l => l.MapId == lastMap.Id && !l.Removed));
            ImGui.OpenPopup("##endsession");
        }
        if (ImGui.BeginPopup("##endsession"))
        {
            ImGui.TextUnformatted(sessions.Sync is { IsHost: false } ? "Leave this multiplayer session? It goes on without you." : sessions.IsMultiplayer ? "End the session for everyone and move it to history?" : "End this session and move it to history?");
            if (lastMap is not null) ImGui.Checkbox($"{lastMap.Owner}'s {lastMap.MapType} is done: count it", ref lastMapDone);
            if (ImGui.Button(endLabel + "##confirm"))
            {
                sessions.End(lastMapDone);
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        ImGui.Separator();
        Theme.Heading("Session state (manual)");
        Theme.Hint("The next map, the treasure dungeon and its doors are recorded by themselves (by the host's LootKitty). Set the rest here, or correct anything that's wrong.");
        foreach (var s in SessionStateRules.NextStates(d.State))
        {
            if (s == SessionState.SessionCompleted) continue;
            if (ImGui.SmallButton(SessionStateRules.Label(s))) sessions.Show(sessions.Actions!.SetState(s, false, "Set manually"));
            ImGui.SameLine();
        }
        ImGui.NewLine();

        if (lostKitty.Me is { IsLost: true } me)
        {
            ImGui.Spacing();
            ImGui.TextColored(Theme.Red, me.Status == TravelStatus.WrongInstance ? "You're in a different instance from the party." : "The party is in another zone.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Help me get there")) Open(MainTab.Party);
        }
    }

    // ---- Multiplayer ---------------------------------------------------------------------------------------------

    private string joinCode = "";

    private void DrawMultiplayer()
    {
        Theme.Heading("Multiplayer");
        if (sessions.Sync is not { } sync)
        {
            if (!settings.MultiplayerConsent)
            {
                Theme.Hint("Play together: everyone with LootKitty shares one queue, and each player's map is added by their own LootKitty.");
                Theme.Hint("This sends your character name and world, and what you do in the session (maps, queue, state), to the LootKitty relay while you're in a session; your zone and whether you're loading or busy too, unless you turn off \"Share my zone\" in Settings. In a party without a session it only asks, with hashed names, whether your party has one.");
                if (ImGui.Button("Allow multiplayer sessions"))
                {
                    settings.MultiplayerConsent = true;
                    saveSettings();
                    sessions.OnConsentChanged();
                }
                return;
            }
            var local = sessions.Engine is { IsActive: true };
            ImGui.BeginDisabled(sessions.Busy);
            if (ImGui.Button(local ? "Share this session (create multiplayer)" : "Create multiplayer session")) sessions.CreateMultiplayer(newSessionName);
            ImGui.EndDisabled();
            if (local && ImGui.IsItemHovered()) ImGui.SetTooltip("Your queue, its order and mode, and players you added by hand are shared. You become the host.");
            if (partySessions.Status.Length > 0 && partySessions.Party is not null) ImGui.TextColored(Theme.Dim, partySessions.Status);
            if (!local)
            {
                ImGui.SetNextItemWidth(120);
                ImGui.InputTextWithHint("##joincode", "K7QX-2MPA", ref joinCode, 16);
                ImGui.SameLine();
                ImGui.BeginDisabled(sessions.Busy || joinCode.Trim().Length == 0);
                if (ImGui.Button("Join")) sessions.JoinMultiplayer(joinCode);
                ImGui.EndDisabled();
            }
            return;
        }

        var code = SessionController.FormatCode(sync.Info.Code);
        ImGui.TextUnformatted("Code:");
        ImGui.SameLine();
        ImGui.TextColored(Theme.Gold, code);
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy##code")) ImGui.SetClipboardText(code);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Party members paste this in Join. Anyone with the code can join, so share it only with your party.");
        ImGui.SameLine();
        var (statusText, statusColor) = sync.Status switch
        {
            SyncStatus.Online => ("● online", Theme.Green),
            SyncStatus.Joining => ("● joining…", Theme.Orange),
            SyncStatus.Offline => ("● offline, reconnecting", Theme.Orange),
            _ => ("● closed", Theme.Dim),
        };
        ImGui.TextColored(statusColor, statusText);
        if (sync.PendingCount > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, $"({sync.PendingCount} waiting to send)");
        }

        var host = sync.Members.FirstOrDefault(m => m.MemberId == sync.Data.HostMemberId);
        ImGui.TextColored(Theme.Dim, sync.IsHost ? "You are the host." : $"Host: {host?.Name ?? "…"}. The host orders the queue and moves the party on; you can add and update your own maps.");
        foreach (var m in sync.Members)
        {
            ImGui.TextColored(m.Connected ? Theme.Green : Theme.Dim, m.Connected ? "●" : "○");
            ImGui.SameLine();
            ImGui.TextUnformatted($"{m.Name} @ {m.World}{(m.MemberId == sync.Data.HostMemberId ? " (host)" : "")}{(m.MemberId == sync.MemberId ? " (you)" : "")}");
            if (sync.IsHost && m.MemberId != sync.MemberId)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Make host##{m.MemberId}") && sessions.Actions is SyncedSessionActions sa) sessions.Show(sa.TransferHost(m.MemberId));
            }
        }
        if (!sync.Data.Imported) Theme.Hint(sync.IsHost ? "Sharing your session…" : "Waiting for the host to share the session…");
        if (!sync.Data.Imported && !sync.IsHost && ImGui.SmallButton("Stop joining"))
        {
            sessions.CancelJoin();
            return;
        }
        if (sync.IsHost)
        {
            if (ImGui.SmallButton("Leave, keep it going")) ImGui.OpenPopup("##leavehost");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("You leave; the player who joined earliest becomes host.");
            if (ImGui.BeginPopup("##leavehost"))
            {
                ImGui.TextUnformatted("Leave the session? It goes on without you.");
                if (ImGui.Button("Leave##confirmhost"))
                {
                    sessions.Leave();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##leavehost")) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
        }
    }

    private static void Stat(string label, string value)
    {
        ImGui.TextColored(Theme.Dim, label);
        ImGui.SameLine(150);
        ImGui.TextUnformatted(value);
    }

    private static string FormatDuration(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";

    private static string ConfidenceShort(LocationConfidence c) => c switch
    {
        LocationConfidence.Confirmed => "(confirmed)",
        LocationConfidence.Manual => "(by hand)",
        LocationConfidence.Candidate => "(likely)",
        _ => "",
    };

    private static string ConfidenceLabel(LocationConfidence c) => c switch
    {
        LocationConfidence.Confirmed => "confirmed from game",
        LocationConfidence.Manual => "set by player",
        LocationConfidence.Candidate => "likely, not confirmed",
        _ => "unknown",
    };

    // ---- Queue ---------------------------------------------------------------------------------------------------

    private void DrawQueue()
    {
        var engine = sessions.Engine;
        if (engine is null)
        {
            Theme.Hint("Start a session on the Dashboard first.");
            return;
        }
        var d = engine.Data;
        Theme.Heading("Your map");
        if (settings.AutoAddMyMaps)
        {
            ImGui.TextUnformatted(detection.Status.Length > 0 ? detection.Status : "Watching for your deciphered map…");
            Theme.Hint("Your own map is added automatically when you decipher it; open it from Key Items once and the exact spot is filled in. In a multiplayer session, party members with LootKitty add their own maps the same way; add maps for players without it below.");
        }
        else
        {
            Theme.Hint("Automatic map detection is off (Settings).");
        }
        ImGui.Separator();
        if (ImGui.CollapsingHeader("Add a map by hand"))
            DrawAddMap(engine);
        ImGui.Separator();
        Theme.Heading($"Queue ({d.Queue.Count})");
        DrawModePicker(engine);

        if (!ImGui.BeginTable("##queue", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp)) return;
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 24);
        ImGui.TableSetupColumn("Owner");
        ImGui.TableSetupColumn("Map");
        ImGui.TableSetupColumn("Location");
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableHeadersRow();
        Action? deferred = null;
        for (var i = 0; i < d.Queue.Count; i++)
        {
            var e = d.Queue[i];
            var index = i;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawDragHandle(engine, e, index, ref deferred);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.Owner);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(e.MapType);
            ImGui.TableNextColumn();
            if (e.Location is { } l)
            {
                ImGui.TextUnformatted($"{l.ZoneName} {l.MapX:0.0},{l.MapY:0.0}");
                ImGui.SameLine();
                ImGui.TextColored(l.Confidence == LocationConfidence.Confirmed ? Theme.Green : l.Confidence == LocationConfidence.Candidate ? Theme.Orange : Theme.Dim, ConfidenceShort(l.Confidence));
            }
            else ImGui.TextColored(Theme.Dim, "spot unknown");
            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            var status = (int)e.Status;
            var names = Enum.GetNames<MapStatus>();
            if (ImGui.Combo($"##st{e.Id}", ref status, names, names.Length))
                deferred = () =>
                {
                    // Inside the dungeon means there was a portal: it counts as one.
                    if ((MapStatus)status == MapStatus.InsideDungeon && e.Portal != PortalOutcome.PortalOpened) sessions.Actions!.SetMapStatus(e.Id, MapStatus.PortalOpened);
                    sessions.Show(sessions.Actions!.SetMapStatus(e.Id, (MapStatus)status));
                };
            ImGui.TableNextColumn();
            if (ImGui.SmallButton($"Up##{e.Id}") && index > 0) deferred = () => sessions.Show(sessions.Actions!.MoveMap(e.Id, index - 1));
            ImGui.SameLine();
            if (ImGui.SmallButton($"Dn##{e.Id}") && index < d.Queue.Count - 1) deferred = () => sessions.Show(sessions.Actions!.MoveMap(e.Id, index + 1));
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##{e.Id}")) deferred = () => sessions.Show(sessions.Actions!.RemoveMap(e.Id));
        }
        ImGui.EndTable();
        deferred?.Invoke();
    }

    private void DrawModePicker(SessionEngine engine)
    {
        var mode = engine.Data.Mode;
        ImGui.SetNextItemWidth(180);
        if (ImGui.BeginCombo("Queue mode", QueuePicker.Label(mode)))
        {
            foreach (var m in Enum.GetValues<QueueMode>())
            {
                if (ImGui.Selectable(QueuePicker.Label(m), m == mode)) sessions.Show(sessions.Actions!.SetMode(m));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(QueuePicker.Describe(m));
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.TextColored(Theme.Dim, QueuePicker.Describe(mode));
        Theme.Hint("Drag a row by its number to reorder. Party order (Party tab) decides turns for Round robin and Owner priority.");
    }

    private const string DragPayload = "LK_QUEUE_ROW";
    private static readonly byte[] DragData = [1];

    /// <summary>Row number that doubles as the drag handle. The current map is gold; the next pick is pink.</summary>
    private void DrawDragHandle(SessionEngine engine, QueueEntry e, int index, ref Action? deferred)
    {
        var color = e.Id == engine.Data.CurrentEntryId ? Theme.Gold : e.Status == MapStatus.UpNext ? Theme.Pink : Theme.Dim;
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.Selectable($"{index + 1}##drag{e.Id}", false);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(e.Id == engine.Data.CurrentEntryId ? "Current map" : e.Status == MapStatus.UpNext ? "Next pick" : "Drag to reorder");
        if (ImGui.BeginDragDropSource())
        {
            dragged = e.Id;
            ImGui.SetDragDropPayload(DragPayload, DragData);
            ImGui.TextUnformatted($"{e.Owner} · {e.MapType}");
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginDragDropTarget())
        {
            var payload = ImGui.AcceptDragDropPayload(DragPayload);
            if (!payload.IsNull && payload.IsDelivery() && dragged is { } id)
            {
                var to = index;
                deferred = () => sessions.Show(sessions.Actions!.MoveMap(id, to));
                dragged = null;
            }
            ImGui.EndDragDropTarget();
        }
    }

    private void DrawAddMap(SessionEngine engine)
    {
        Theme.Heading("Add a map");
        var owners = engine.Data.Participants.Select(p => p.Name).ToArray();
        if (owners.Length == 0) return;
        ownerIndex = Math.Clamp(ownerIndex, 0, owners.Length - 1);
        ImGui.SetNextItemWidth(160);
        ImGui.Combo("Owner", ref ownerIndex, owners, owners.Length);

        var rank = catalog.Rank(selectedRank);
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("Map type", rank?.ShortName ?? "Choose…"))
        {
            foreach (var r in catalog.PlayableRanks)
            {
                if (ImGui.Selectable($"{r.ShortName}{(r.MaxPartySize > 1 ? " (party)" : "")}##{r.RankId}", r.RankId == selectedRank))
                {
                    selectedRank = r.RankId;
                    selectedTerritory = 0;
                    selectedSpot = -1;
                }
            }
            ImGui.EndCombo();
        }
        if (catalog.SpotCount == 0) Theme.Hint("Game data for treasure spots could not be read. Check the debug window.");
        if (rank is null) return;

        var zones = catalog.Zones(rank.RankId).ToList();
        var zoneName = zones.FirstOrDefault(z => z.TerritoryId == selectedTerritory).ZoneName ?? "Unknown yet";
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("Zone", selectedTerritory == 0 ? "Unknown yet" : zoneName))
        {
            if (ImGui.Selectable("Unknown yet", selectedTerritory == 0)) selectedTerritory = 0;
            foreach (var z in zones)
                if (ImGui.Selectable($"{z.ZoneName}##{z.TerritoryId}", z.TerritoryId == selectedTerritory))
                {
                    selectedTerritory = z.TerritoryId;
                    selectedSpot = -1;
                }
            ImGui.EndCombo();
        }

        TreasureSpot? spot = null;
        if (selectedTerritory != 0)
        {
            ImGui.Checkbox("Type coordinates instead", ref typeCoordinates);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("For a map someone linked in chat. Coordinates within 1.0 of a known spot snap to it.");
        }
        if (selectedTerritory != 0 && typeCoordinates)
        {
            ImGui.SetNextItemWidth(90);
            ImGui.InputFloat("X##typed", ref typedX, 0.1f, 1f, "%.1f");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            ImGui.InputFloat("Y##typed", ref typedY, 0.1f, 1f, "%.1f");
            var typed = catalog.FromTypedCoordinates(rank.RankId, selectedTerritory, zoneName, typedX, typedY);
            if (typed is null) Theme.Hint("Map coordinates run from 1 to about 42.");
            else Theme.Hint(typed.SpotIndex is null ? "No known spot nearby: the typed point will be used as is." : $"Matches a known spot at {typed.MapX:0.0}, {typed.MapY:0.0}.");
            if (typed is not null && ImGui.Button("Add to queue##typed"))
                sessions.Show(sessions.Actions!.AddMap(Guid.NewGuid(), owners[ownerIndex], rank.RankId, rank.ShortName, typed));
            if (typed is not null) DrawSetSpot(engine, owners[ownerIndex], rank, typed);
            return;
        }
        if (selectedTerritory != 0)
        {
            var spots = catalog.Spots(rank.RankId, selectedTerritory);
            spot = spots.FirstOrDefault(s => s.SpotIndex == selectedSpot);
            ImGui.SetNextItemWidth(260);
            if (ImGui.BeginCombo("Spot", spot is null ? "Unknown yet" : $"X {spot.MapX:0.0} · Y {spot.MapY:0.0}"))
            {
                if (ImGui.Selectable("Unknown yet", spot is null)) selectedSpot = -1;
                foreach (var s in spots)
                    if (ImGui.Selectable($"X {s.MapX:0.0} · Y {s.MapY:0.0}##{s.SpotIndex}", s.SpotIndex == selectedSpot)) selectedSpot = s.SpotIndex;
                ImGui.EndCombo();
            }
            Theme.Hint($"{spots.Count} possible spots in this zone. Compare with the deciphered map. If it's your own map, just open it from Key Items instead.");
        }

        if (ImGui.Button("Add to queue"))
        {
            var location = spot?.ToLocation(LocationConfidence.Manual);
            sessions.Show(sessions.Actions!.AddMap(Guid.NewGuid(), owners[ownerIndex], rank.RankId, rank.ShortName, location));
            selectedSpot = -1;
        }
        if (spot is not null) DrawSetSpot(engine, owners[ownerIndex], rank, spot.ToLocation(LocationConfidence.Manual));
    }

    /// <summary>For a map already queued without its spot: fills it in instead of adding a second one.</summary>
    private void DrawSetSpot(SessionEngine engine, string owner, TreasureRank rank, TreasureLocation location)
    {
        if (sessions.Actions is not { } actions || (!actions.CanHost && owner != sessions.LocalName)) return;
        var waiting = engine.Data.Queue.Where(e => !e.IsFinished && e.Location is null && e.Owner == owner && e.RankId == rank.RankId)
            .OrderByDescending(e => e.Id == engine.Data.CurrentEntryId).FirstOrDefault();
        if (waiting is null) return;
        ImGui.SameLine();
        if (ImGui.Button("Set as the queued map's spot")) sessions.Show(actions.SetLocation(waiting.Id, location));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{owner}'s {rank.ShortName} is in the queue without a spot. This fills it in.");
    }

    // ---- Party ---------------------------------------------------------------------------------------------------

    private void DrawParty()
    {
        var engine = sessions.Engine;
        if (engine is null)
        {
            Theme.Hint("Start a session on the Dashboard first.");
            return;
        }
        DrawTravelBoard(engine);
        ImGui.Separator();
        Theme.Heading($"Players ({engine.Data.Participants.Count}/8)");
        string? remove = null;
        (int From, int To)? move = null;
        var players = engine.Data.Participants;
        for (var i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (ImGui.SmallButton($"Up##pu{p.Key}") && i > 0) move = (i, i - 1);
            ImGui.SameLine();
            if (ImGui.SmallButton($"Dn##pd{p.Key}") && i < players.Count - 1) move = (i, i + 1);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{p.Name}{(string.IsNullOrEmpty(p.World) ? "" : " @ " + p.World)}");
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, p.IsLocalPlayer ? "(you)" : p.MemberId is not null ? (sessions.Sync?.Members.FirstOrDefault(m => m.MemberId == p.MemberId)?.Connected == false ? "(LootKitty, offline)" : "(LootKitty)") : p.HasPlugin ? "(LootKitty)" : "(manual, no plugin)");
            if (!p.IsLocalPlayer && p.MemberId is null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Remove##{p.Key}")) remove = p.Key;
            }
        }
        if (remove is not null) sessions.Show(sessions.Actions!.RemoveParticipant(remove));
        if (move is { } mv) sessions.Show(sessions.Actions!.MoveParticipant(mv.From, mv.To));
        Theme.Hint("Party order decides turns in the Round robin and Owner priority queue modes.");

        ImGui.Spacing();
        // Same-world and cross-world parties alike (PartySessionService reads both).
        if (partySessions.Party is { } partyNow && ImGui.Button("Add everyone in my party"))
        {
            foreach (var (name, world) in partyNow.Members)
            {
                if (engine.Data.Participants.Any(p => p.Name == name && (p.World == world || p.IsLocalPlayer))) continue;
                sessions.Show(sessions.Actions!.AddParticipant(name, world));
            }
        }
        ImGui.SetNextItemWidth(150);
        ImGui.InputText("Name##manual", ref manualName, 32);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        ImGui.InputText("World##manual", ref manualWorld, 32);
        ImGui.SameLine();
        if (ImGui.Button("Add player"))
        {
            sessions.Show(sessions.Actions!.AddParticipant(manualName, manualWorld));
            manualName = "";
        }
        Theme.Hint("Players without LootKitty take part manually: you record their maps for them, and they are never shown as disconnected.");
    }

    private void DrawTravelBoard(SessionEngine engine)
    {
        Theme.Heading("Lost Kitty");
        if (!settings.LostKittyEnabled)
        {
            Theme.Hint("Lost Kitty is off (Settings → Fun).");
            return;
        }
        var board = lostKitty.Board;
        var dest = engine.CurrentEntry is { IsFinished: false } current ? current.Location : null;
        if (dest is null)
        {
            Theme.Hint("Travel status shows once the party has a destination with a known location.");
        }
        else
        {
            ImGui.TextUnformatted($"Kitties at the treasure: {board.AtTreasure}/{board.Total}");
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, $"· in {dest.ZoneName}: {board.InZone}/{board.Total}");
            ImGui.ProgressBar(board.Total == 0 ? 0 : (float)board.AtTreasure / board.Total, new Vector2(-1, 6), "");
        }

        if (lostKitty.Me is { IsLost: true } && dest is not null) DrawLostHelp(dest);

        if (board.Members.Count > 0 && ImGui.BeginTable("##travel", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Player");
            ImGui.TableSetupColumn("Status");
            ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed, 90);
            foreach (var m in board.Members)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(m.Name);
                ImGui.TableNextColumn();
                // Colour always comes with the label.
                ImGui.TextColored(Color(m.Color), LostKittyTracker.Label(m.Status) + (m.Instance is > 0 && m.Status != TravelStatus.WrongZone ? $" (instance {m.Instance})" : ""));
                if (m.WrongFor is { } wrong && m.Status is TravelStatus.WrongZone or TravelStatus.WrongInstance or TravelStatus.PreparingToTravel)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Theme.Dim, $"{(int)wrong.TotalMinutes}:{wrong.Seconds:00}");
                }
                ImGui.TableNextColumn();
                var canNudge = m.IsLost && sessions.Sync is { IsHost: true } && engine.Data.Participants.FirstOrDefault(p => p.Key == m.Key) is { MemberId: not null, IsLocalPlayer: false };
                if (canNudge && ImGui.SmallButton($"Remind##{m.Key}")) lostKittyMessage = lostKitty.Nudge(m);
            }
            ImGui.EndTable();
        }
        if (lostKittyMessage.Length > 0) ImGui.TextColored(Theme.Pink, lostKittyMessage);
        if (lostKitty.LastNudge.Length > 0) ImGui.TextColored(Theme.Gold, lostKitty.LastNudge);

        var excluded = DoorDemocracyPanel.ExcludedKeys(sessions, settings);
        var summary = LostKittyStats.Summarize(settings.TrackLostKittyStats ? engine.Data.LostKittyIncidents.Where(i => !excluded.Contains(i.Key)) : []);
        if (summary.LostKittyOfTheNight is { } top)
            ImGui.TextColored(Theme.Pink, settings.TeasingTitles ? KittyMessages.LostKittyOfTheNight(top.Name, top.WrongTurns) : $"Most wrong turns: {top.Name} ({top.WrongTurns})");
        Theme.Hint("Nobody counts as lost while loading, teleporting, fighting, in a cutscene or duty, or within 3 minutes of a new destination. " +
                   "Players without LootKitty: zone from the game's party list only. Distance needs \"Share my distance\" (Settings).");
    }

    /// <summary>For the local player when they're lost: where to go and the Kitty Express buttons (each one a click).</summary>
    private void DrawLostHelp(TreasureLocation dest)
    {
        ImGui.Spacing();
        ImGui.Separator();
        {
            if (lostKitty.Me!.Status == TravelStatus.WrongInstance && lostKitty.PartyInstance() is { } inst)
            {
                ImGui.TextColored(Theme.Orange, KittyMessages.YouSeemInWrongInstance(settings.PlayfulMessages, inst));
                Theme.Hint("Change instance at the aetheryte in this zone (the game's own instance menu).");
            }
            else
            {
                ImGui.TextColored(Theme.Orange, KittyMessages.YouSeemLost(settings.PlayfulMessages, dest.ZoneName));
            }
            express.Draw(compact: true);
        }
        ImGui.Separator();
    }

    private static Vector4 Color(StatusColor c) => c switch
    {
        StatusColor.Green => Theme.Green,
        StatusColor.Blue => Theme.Blue,
        StatusColor.Yellow => Theme.Yellow,
        StatusColor.Orange => Theme.Orange,
        StatusColor.Red => Theme.Red,
        _ => Theme.Gray,
    };

    // ---- History -------------------------------------------------------------------------------------------------

    private void DrawHistory()
    {
        if (historyVersion != sessions.HistoryVersion)
        {
            historyVersion = sessions.HistoryVersion;
            history = repository.ListHistory(Steady.Clock);
            // The session whose recap is open may have been deleted, or have got a newer part.
            recapData = history.FirstOrDefault(s => s.SessionId == recapShown) is { } shown ? repository.LoadHistory(shown.FilePath) : null;
            if (recapData is null) recapShown = null;
            recapText = "";
        }
        history ??= repository.ListHistory(Steady.Clock);
        if (ImGui.SmallButton("Refresh")) history = repository.ListHistory(Steady.Clock);
        if (history.Count == 0)
        {
            Theme.Hint("No finished sessions yet.");
            return;
        }
        if (!ImGui.BeginTable("##history", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) return;
        foreach (var h in new[] { "Date", "Name", "Duration", "Players", "Maps", "Portals", "" }) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        foreach (var s in history)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(s.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(s.Name + (s.IsSimulated ? " [sim]" : ""));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(FormatDuration(s.Duration));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{s.Players}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{s.MapsCompleted}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{s.PortalsOpened}");
            ImGui.TableNextColumn();
            if (ImGui.SmallButton((recapShown == s.SessionId ? "Hide" : "Recap") + "##recap" + s.SessionId))
            {
                recapShown = recapShown == s.SessionId ? null : s.SessionId;
                recapData = recapShown is null ? null : repository.LoadHistory(s.FilePath);
                recapText = "";
            }
        }
        ImGui.EndTable();
        if (recapData is { } open) economy.Want(Unsold(open));
        if (recapData is { } data && (recapText.Length == 0 || Steady.Now - recapBuilt > TimeSpan.FromSeconds(1)))
        {
            // Kept up to date with prices that arrive and settings that change.
            recapBuilt = Steady.Now;
            recapText = RecapOf(data);
        }
        if (recapShown is not null && recapText.Length > 0)
        {
            ImGui.Separator();
            if (ImGui.Button("Copy recap for Discord")) ImGui.SetClipboardText(recapText);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, "Values use today's prices.");
            ImGui.TextUnformatted(recapText);
        }
    }

    private static IEnumerable<uint> Unsold(SessionData data) =>
        data.Loot.Concat(data.PrivateLoot).Where(r => r.Trade == Core.Economy.ItemTrade.Marketable && r.SoldFor is null).Select(r => r.ItemId);

    private string RecapOf(SessionData data)
    {
        var report = Core.Economy.ProfitCalculator.Build(data, data.Loot.Concat(data.PrivateLoot), data.Expenses.Concat(data.PrivateExpenses), economy.Price, Steady.Clock.GetUtcNow());
        var excluded = data.UnrankedKeys.ToHashSet();
        if (settings.ExcludeMeFromRankings) excluded.UnionWith(data.MyKeys().Append(sessions.LocalKey));
        return Core.Economy.Recap.Build(data, report, excluded,
            new Core.Economy.RecapOptions(settings.TeasingTitles, settings.RecapJokes && settings.PlayfulMessages, settings.LostKittyEnabled && settings.TrackLostKittyStats, economy.PriceNote),
            DateTimeOffset.Now);
    }

    // ---- Settings ------------------------------------------------------------------------------------------------

    private DateTime confirmDeleteUntil;
    private bool lastMapDone;
    private string privacyMessage = "";
    private bool stoppedSharing;

    /// <summary>What leaves this PC right now, in one place, with a one-click way to stop all of it.</summary>
    private void DrawPrivacySummary(ref bool changed)
    {
        var online = settings.MultiplayerConsent && sessions.Sync is not null;
        var shared = new List<string>();
        if (settings.MultiplayerConsent)
        {
            shared.Add("character name and world, session actions");
            if (settings.ShareZone) shared.Add("zone and activity");
            if (settings.SharePosition) shared.Add("rough distance to the treasure");
            if (settings.ShareLoot) shared.Add("your loot and costs");
        }
        if (shared.Count > 0) Theme.Hint($"Shared {(online ? "in this session" : "when you're in a session")}: {string.Join("; ", shared)}.");
        if (settings.UseUniversalis) Theme.Hint("Sent to Universalis whenever prices are needed, also without a session: item ids and your world or data center (no character data).");
        var sharing = shared.Count > 0 || settings.UseUniversalis;
        if (!sharing) Theme.Hint("Shared now: nothing. Everything stays on this PC.");
        if (sharing && ImGui.SmallButton("Stop sharing everything"))
        {
            settings.MultiplayerConsent = settings.ShareZone = settings.SharePosition = settings.ShareLoot = settings.UseUniversalis = false;
            sessions.OnConsentChanged();
            changed = true;
            stoppedSharing = true;
            privacyMessage = "";
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Turns off multiplayer, zone, distance and loot sharing, and Universalis prices. Nothing already sent can be called back, but nothing more is sent.");
        ImGui.SameLine();
        var confirming = Steady.Now < confirmDeleteUntil;
        if (ImGui.SmallButton(confirming ? "Click again to delete all history" : "Delete session history"))
        {
            if (!confirming) confirmDeleteUntil = Steady.Now + TimeSpan.FromSeconds(5);
            else
            {
                confirmDeleteUntil = DateTime.MinValue;
                try
                {
                    var n = repository.DeleteHistory(sessions.Engine?.Data.SessionId, sessions.Sync?.Info.Import?.SessionId);
                    privacyMessage = $"Deleted {n} finished session{(n == 1 ? "" : "s")} from this PC.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    privacyMessage = "Couldn't delete all history: " + ex.Message;
                }
                sessions.HistoryChanged();
            }
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Finished sessions saved on this PC (History tab). The running session is kept, with anything saved from earlier in it. This can't be undone.");
        // Gone as soon as anything is shared again, wherever that was turned on.
        if (settings.MultiplayerConsent || settings.ShareZone || settings.SharePosition || settings.ShareLoot || settings.UseUniversalis) stoppedSharing = false;
        if (stoppedSharing) Theme.Hint(sessions.Engine is { IsActive: true } ? "Sharing is off. Your session continues on this PC only." : "Sharing is off.");
        if (privacyMessage.Length > 0) Theme.Hint(privacyMessage);
    }

    private void DrawSettings()
    {
        var changed = false;
        Theme.Heading("Privacy");
        Theme.Hint("Nothing about your sessions leaves this PC unless you allow multiplayer (market prices have their own setting). Then, in a party, LootKitty asks the relay (with hashed names) whether your party has a session; the rest is only sent while you're in one.");
        if (Check("Allow joining multiplayer sessions", () => settings.MultiplayerConsent, v => settings.MultiplayerConsent = v,
            "Sends your character name and world, and your session actions (maps, queue, state), to the session relay while you're in a session."))
        {
            changed = true;
            sessions.OnConsentChanged();
        }
        var relay = settings.RelayUrl;
        ImGui.SetNextItemWidth(320);
        if (ImGui.InputTextWithHint("Relay address", RelayDefaults.Url.Length > 0 ? RelayDefaults.Url : "https://…", ref relay, 200))
        {
            settings.RelayUrl = relay.Trim();
            changed = true;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Leave empty to use the built-in relay. For self-hosting or testing (e.g. http://127.0.0.1:8787). Takes effect for the next session.");
        changed |= Check("Use multiplayer automatically in a party", () => settings.AutoPartySessions, v => settings.AutoPartySessions = v,
            "Starting a session in a party shares it with the party, and you join your party's session without a code.");
        changed |= Check("Share my zone with the session", () => settings.ShareZone, v => settings.ShareZone = v,
            "Zone, instance and what you're doing (loading, teleporting, in combat…) for party arrival and Lost Kitty. Off: you show as \"location unknown\" and are never counted as lost.");
        changed |= Check("Share my distance to the treasure", () => settings.SharePosition, v => settings.SharePosition = v,
            "Only a rough distance to the current treasure (at it, near, far), only during a session. Never your position; no movement history is kept.");
        changed |= Check("Leave me out of rankings", () => settings.ExcludeMeFromRankings, v => settings.ExcludeMeFromRankings = v, null);
        changed |= Check("Track Lost Kitty statistics about me", () => settings.TrackLostKittyStats, v => settings.TrackLostKittyStats = v,
            "Wrong turns and reunions in this session's statistics (Lost Kitty of the Night).");
        DrawPrivacySummary(ref changed);

        ImGui.Separator();
        Theme.Heading("Fun");
        changed |= Check("Playful messages", () => settings.PlayfulMessages, v => settings.PlayfulMessages = v, "Off = plain, neutral notifications.");
        changed |= Check("Teasing titles (Unlucky Kitty, Door Disaster…)", () => settings.TeasingTitles, v => settings.TeasingTitles = v, null);
        changed |= Check("Lost Kitty", () => settings.LostKittyEnabled, v => settings.LostKittyEnabled = v, null);
        changed |= Check("Jokes in the recap", () => settings.RecapJokes, v => settings.RecapJokes = v,
            "Each one is based on something that happened (wrong turns, stubborn doors, final chambers).");

        ImGui.Separator();
        Theme.Heading("Loot and profit");
        changed |= Check("Record my loot at treasure maps", () => settings.TrackLoot, v => settings.TrackLoot = v,
            "Items and gil that arrive in your own inventory at a treasure map or in its dungeon. Purchases and vendor sales are ignored.");
        changed |= Check("Share my loot with the party", () => settings.ShareLoot, v => settings.ShareLoot = v,
            "Multiplayer only: sends your loot, gil and costs to the session for party-wide profit. Off: they stay on this PC.");
        changed |= Check("Record what Kitty Express teleports cost", () => settings.TrackTeleportCosts, v => settings.TrackTeleportCosts = v,
            "The gil that actually left your inventory right after the teleport (tickets and discounts included), not the listed price.");
        changed |= Check("Get market prices from Universalis", () => settings.UseUniversalis, v => settings.UseUniversalis = v,
            "Asks universalis.app for prices of your loot. Sends item ids and your world or data center name; never your character name.");

        ImGui.Separator();
        Theme.Heading("Door Democracy");
        changed |= Check("Record treasure dungeon progress automatically", () => settings.AutoDetectDungeon, v => settings.AutoDetectDungeon = v,
            "Host: uses the game's messages (portal appeared, who touched the gate, whether it opened). Nothing is clicked.");
        changed |= Check("Announce door votes in my chat log", () => settings.VoteNotices, v => settings.VoteNotices = v, "Local only; never party chat.");

        ImGui.Separator();
        Theme.Heading("Maps");
        changed |= Check("Add my deciphered map to the queue automatically", () => settings.AutoAddMyMaps, v => settings.AutoAddMyMaps = v,
            "Reads your Key Items and, when you open the map, the treasure map window. Nothing is clicked. In a multiplayer session the map and its spot are shared with the party.");
        changed |= Check("Place the treasure flag after a Kitty Express teleport", () => settings.AutoFlagAfterTeleport, v => settings.AutoFlagAfterTeleport = v,
            "Only once the destination zone has loaded, and only if the destination hasn't changed meanwhile.");
        changed |= Check("Announce the next destination", () => settings.KittyExpressNotices, v => settings.KittyExpressNotices = v,
            "\"Next stop: …\" in your own chat log when the next map is set. Not while you're still inside a map.");
        changed |= Check("Show LootKitty notices in my chat log", () => settings.ChatNotifications, v => settings.ChatNotifications = v,
            "Only you see these. LootKitty never posts to party chat.");
        if (settings.ChatNotifications)
        {
            ImGui.Indent();
            changed |= Check("Arrivals: waiting for the other kitties, everyone's here", () => settings.ArrivalNotices, v => settings.ArrivalNotices = v,
                "Once per destination, when you reach the treasure first and when the last kitty arrives.");
            changed |= Check("Loot summary after each map", () => settings.LootNotices, v => settings.LootNotices = v,
                "\"Loot recorded: 3,430 gil, 4 items from …\", a little after the map is marked done. Needs loot tracking.");
            ImGui.Unindent();
            Theme.Hint("At most one notice every two seconds; repeats are dropped.");
        }

        ImGui.Separator();
        Theme.Heading("Overlay");
        if (Check("Show the compact overlay", () => settings.ShowOverlay, v => settings.ShowOverlay = v,
            "A small window with what matters right now: where to go and the teleport button, the treasure, the door vote, or the rewards. Also /lk overlay."))
            showOverlay(settings.ShowOverlay);
        changed |= Check("Lock its position and size", () => settings.OverlayLocked, v => settings.OverlayLocked = v, null);
        var opacity = settings.OverlayOpacity;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Background opacity", ref opacity, 0.2f, 1f, "%.2f"))
        {
            settings.OverlayOpacity = opacity;
            changed = true;
        }
        changed |= Check("Hide it without a session", () => settings.OverlayHideWithoutSession, v => settings.OverlayHideWithoutSession = v, null);
        changed |= Check("Hide it in cutscenes", () => settings.OverlayHideInCutscenes, v => settings.OverlayHideInCutscenes = v, null);
        changed |= Check("Hide it in combat", () => settings.OverlayHideInCombat, v => settings.OverlayHideInCombat = v, "Also at the treasure coffer fight.");
        changed |= Check("Hide it in other duties", () => settings.OverlayHideInOtherDuties, v => settings.OverlayHideInOtherDuties = v,
            "Duties that aren't treasure content, e.g. a roulette between maps.");

        ImGui.Separator();
        Theme.Heading("Interface");
        changed |= Check("Reduced animation", () => settings.ReducedAnimation, v => settings.ReducedAnimation = v, null);
        changed |= Check("Open LootKitty when I log in", () => settings.OpenOnLogin, v => settings.OpenOnLogin = v, null);
        changed |= Check("Development mode (simulated sessions)", () => settings.DevelopmentMode, v => settings.DevelopmentMode = v,
            "Simulated sessions are clearly labelled and never count towards lifetime stats.");
        if (changed) saveSettings();
    }

    private static bool Check(string label, Func<bool> get, Action<bool> set, string? help)
    {
        var v = get();
        var changed = ImGui.Checkbox(label, ref v);
        if (changed) set(v);
        if (help is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(help);
        return changed;
    }
}
