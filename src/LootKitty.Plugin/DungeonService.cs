using LootKitty.Core.Diagnostics;
using LootKitty.Core.Dungeon;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using Dalamud.Game.Chat;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace LootKitty.Plugin;

/// <summary>
/// Treasure dungeon progress from the game's own messages, plus Door Democracy notices. It only records what happened;
/// it never opens a door, enters a portal or picks anything.
///
/// Verified 2026-12-06 in the installed game data (Lumina, English sheets):
/// - Treasure dungeons: <c>ContentFinderCondition</c> rows whose <c>ContentType</c> is "Treasure Hunt" (row 9): the
///   Aquapolis, the Lost/Hidden Canals of Uznair, Shifting Altars, Dungeons of Lyhe Ghiah, Shifting Oubliettes,
///   Excitatron 6000, Shifting Gymnasion Agonon, Cenote Ja Ja Gural, Vault Oneiron (territories read at load).
/// - <c>LogMessage</c> 3770 "A portal has appeared."; 6997 "[player] places a hand on the gate."; 6974 "The gate
///   [on the left|on the right|in the middle] will not open!"; 6975/6976 "The gate [left|right|middle] begins to glow.";
///   6998 "The gate to the [2nd..6th|final] chamber opens."
/// - Dalamud <c>IChatGui.LogMessage</c> gives the row id, <c>SourceEntity</c> (name, home world) and the parameters
///   (checked in Dalamud.xml). Matching by id works in every client language.
/// Which parameter index carries the gate/chamber number is not verified in game yet; every message seen in a treasure
/// dungeon is written to the debug log (Dungeon) with Dalamud's own dump, so the in-game check can confirm it.
/// Only the host records (one copy for the session); everyone gets the local notices.
/// </summary>
internal sealed class DungeonService : IDisposable
{
    public const uint PortalAppeared = 3770;
    public const uint HandOnGate = 6997;
    public const uint GateWontOpen = 6974;
    public const uint GateGlows = 6975;
    public const uint TwoGateGlows = 6976;
    public const uint ChamberOpens = 6998;

    private readonly SessionController sessions;
    private readonly LootKittySettings settings;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IChatGui chat;
    private readonly Notifier notices;
    private readonly DebugLog log;
    private readonly HashSet<uint> dungeonTerritories = [];
    private (string Key, DateTime Utc)? lastSelector;
    private (int Index, DateTime Utc)? lastGlow;
    private Guid announcedOpen;
    private Guid announcedResult;
    private SessionEngine? noticesFor;
    private DateTime nextTick;
    private uint lastTerritory;
    private bool checkAfterLogin = true;
    private DateTime checkAt = DateTime.MaxValue;

    public DungeonService(SessionController sessions, LootKittySettings settings, IFramework framework, IClientState clientState, IChatGui chat, Notifier notices, IDataManager data, DebugLog log)
    {
        this.sessions = sessions;
        this.settings = settings;
        this.framework = framework;
        this.clientState = clientState;
        this.chat = chat;
        this.notices = notices;
        this.log = log;
        LoadTerritories(data);
        lastTerritory = clientState.TerritoryType;
        chat.LogMessage += OnLogMessage;
        clientState.TerritoryChanged += OnTerritoryChanged;
        framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        chat.LogMessage -= OnLogMessage;
        clientState.TerritoryChanged -= OnTerritoryChanged;
        framework.Update -= OnUpdate;
    }

    public bool InTreasureDungeon => dungeonTerritories.Contains(clientState.TerritoryType);
    public int DungeonCount => dungeonTerritories.Count;

    /// <summary>Who touched the gate last (for the outcome form's default), if recent.</summary>
    public string? RecentSelector => lastSelector is { } s && Steady.Now - s.Utc < TimeSpan.FromMinutes(2) ? s.Key : null;

    private void LoadTerritories(IDataManager data)
    {
        try
        {
            var types = data.GetExcelSheet<ContentType>(Dalamud.Game.ClientLanguage.English);
            var treasure = types.Where(t => t.Name.ExtractText() == "Treasure Hunt").Select(t => t.RowId).ToHashSet();
            foreach (var c in data.GetExcelSheet<ContentFinderCondition>())
                if (treasure.Contains(c.ContentType.RowId) && c.TerritoryType.RowId != 0) dungeonTerritories.Add(c.TerritoryType.RowId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            log.Add(DebugCategory.Capability, "Treasure dungeon list unreadable: " + ex.Message);
        }
        log.Add(DebugCategory.Capability, $"Treasure dungeons: {dungeonTerritories.Count} ({string.Join(", ", dungeonTerritories.Order())})");
    }

    private bool CanRecord => settings.AutoDetectDungeon && sessions.IsMine && sessions.Actions is { CanHost: true } && sessions.Expected is { IsActive: true };

    // ---- Game messages ---------------------------------------------------------------------------------------------

    private void OnLogMessage(ILogMessage message) => Guard.Run(log, "DungeonService log message", () => OnLogMessageCore(message));

    private void OnLogMessageCore(ILogMessage message)
    {
        var id = message.LogMessageId;
        if (id is not (PortalAppeared or HandOnGate or GateWontOpen or GateGlows or TwoGateGlows or ChamberOpens) && !InTreasureDungeon) return;
        if (sessions.Expected is not { IsActive: true } engine) return;
        try
        {
            log.Add(DebugCategory.Dungeon, $"LogMessage {id}: {message.FormatLogMessageForDebugging()}");
            switch (id)
            {
                case PortalAppeared:
                    OnPortal(engine);
                    break;
                case HandOnGate:
                    if (message.SourceEntity is { IsPlayer: true } who)
                    {
                        var key = $"{who.Name.ExtractText()}@{who.HomeWorld.ValueNullable?.Name.ExtractText() ?? ""}";
                        lastSelector = (MatchParticipant(engine.Data, key) ?? key, Steady.Now);
                    }
                    break;
                case GateGlows or TwoGateGlows:
                    if (message.TryGetIntParameter(0, out var glow)) lastGlow = (glow, Steady.Now);
                    break;
                case GateWontOpen:
                    OnDoor(engine, success: false, message.TryGetIntParameter(0, out var gate) ? gate : null, finalChamber: false);
                    break;
                case ChamberOpens:
                    var final = message.TryGetIntParameter(0, out var chamber) && chamber == 5;
                    OnDoor(engine, success: true, lastGlow is { } g && Steady.Now - g.Utc < TimeSpan.FromSeconds(30) ? g.Index : null, final);
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            log.Add(DebugCategory.Dungeon, $"LogMessage {id} not read: {ex.Message}");
        }
    }

    /// <summary>Party list names come without the world; match a participant by name (and world when known).</summary>
    private static string? MatchParticipant(SessionData d, string key)
    {
        var name = key.Split('@')[0];
        var world = key.Split('@').ElementAtOrDefault(1) ?? "";
        return d.Participants.FirstOrDefault(p => p.Name == name && (world.Length == 0 || p.World.Length == 0 || p.World == world))?.Key;
    }

    private void OnPortal(SessionEngine engine)
    {
        if (!CanRecord || engine.CurrentEntry is not { IsFinished: false } current) return;
        var actions = sessions.Actions!;
        if (current.Status != MapStatus.PortalOpened) actions.SetMapStatus(current.Id, MapStatus.PortalOpened);
        if (engine.State is SessionState.TreasureCombat or SessionState.GatheringAtTreasure)
            actions.SetState(SessionState.PortalDecision, force: engine.State != SessionState.TreasureCombat, "A portal appeared");
        log.Add(DebugCategory.Dungeon, "Portal recorded for " + current.Owner);
    }

    private void OnTerritoryChanged(uint territory) => Guard.Run(log, "DungeonService zone change", () => OnTerritoryChangedCore(territory));

    private void OnTerritoryChangedCore(uint territory)
    {
        var left = dungeonTerritories.Contains(lastTerritory) && !dungeonTerritories.Contains(territory);
        lastTerritory = territory;
        if (!CanRecord) return;
        var engine = sessions.Expected!;
        if (left && engine.State is SessionState.InsideTreasureDungeon or SessionState.DungeonDecision)
        {
            // Without this the next map would be refused ("the party is still in the current map").
            sessions.Actions!.SetState(SessionState.RecordingRewards, false, "Left the treasure dungeon");
            log.Add(DebugCategory.Dungeon, "Left the treasure dungeon");
            return;
        }
        if (dungeonTerritories.Contains(territory)) RecordEntry(engine, territory);
    }

    private void RecordEntry(SessionEngine engine, uint territory)
    {
        if (engine.CurrentEntry is not { IsFinished: false } current) return;
        // A vote left open on an earlier map would take this dungeon's first door.
        if (engine.ActiveDecision is { } stale && stale.MapId != current.Id) sessions.Actions!.CancelDecision(stale.Id);
        if (!SessionStateRules.DungeonEntryApplies(engine.State)) return;
        var actions = sessions.Actions!;
        actions.SetState(SessionState.InsideTreasureDungeon, force: engine.State != SessionState.PortalDecision, "Entered the treasure dungeon");
        if (current.Portal != PortalOutcome.PortalOpened) actions.SetMapStatus(current.Id, MapStatus.PortalOpened); // its message was missed; there was one
        actions.SetMapStatus(current.Id, MapStatus.InsideDungeon);
        log.Add(DebugCategory.Dungeon, $"Entered treasure dungeon {territory}");
    }

    /// <summary>
    /// Leaving the dungeon is normally seen as it happens. After a crash or a restart inside it nobody saw it, and the
    /// session would stay "inside" for good: looked at once after logging in or becoming the host, when nobody in the session is still inside.
    /// </summary>
    private void CheckAfterLogin(SessionEngine engine, DateTime now)
    {
        if (!sessions.Settled)
        {
            (checkAfterLogin, checkAt) = (true, DateTime.MaxValue);
            return;
        }
        if (!CanRecord)
        {
            (checkAfterLogin, checkAt) = (true, DateTime.MaxValue); // also looked at on becoming the host: the old one may have crashed in there
            return;
        }
        if (!checkAfterLogin) return;
        if (sessions.Sync is { } sync && (sync.Status != Core.Sync.SyncStatus.Online || !sync.Data.Imported)) return; // the party may have moved on
        if (checkAt == DateTime.MaxValue) checkAt = now + TimeSpan.FromSeconds(10); // everyone's zone arrives after connecting
        if (now < checkAt) return;
        if (InTreasureDungeon)
        {
            checkAfterLogin = false;
            // The host was lost before the party went in, so nobody recorded it. Somebody outside: maybe the next map already.
            if (!MemberZones().Any(z => !dungeonTerritories.Contains(z))) RecordEntry(engine, clientState.TerritoryType);
            return;
        }
        if (dungeonTerritories.Count == 0 || engine.State is not (SessionState.InsideTreasureDungeon or SessionState.DungeonDecision))
        {
            checkAfterLogin = false;
            return;
        }
        if (MemberZones().Any(dungeonTerritories.Contains)) return;
        checkAfterLogin = false;
        sessions.Actions!.SetState(SessionState.RecordingRewards, false, "No longer in the treasure dungeon");
        log.Add(DebugCategory.Dungeon, "Back after leaving the treasure dungeon unseen");
    }

    /// <summary>Where the connected members who share it are (empty in a local session).</summary>
    private IEnumerable<uint> MemberZones() => sessions.Sync is not { } s ? [] : s.Members.Where(m => m.Connected)
        .Select(m => s.Statuses.TryGetValue(m.MemberId, out var st) ? st.Report.Territory : null).OfType<uint>();

    /// <summary>Records the door on the open vote, or on a vote-less decision created for it.</summary>
    private void OnDoor(SessionEngine engine, bool success, int? gate, bool finalChamber)
    {
        if (!CanRecord) return;
        var actions = sessions.Actions!;
        var decision = engine.ActiveDecision;
        if (decision is not null && decision.MapId != engine.Data.CurrentEntryId)
        {
            actions.CancelDecision(decision.Id);
            decision = null;
        }
        Guid id;
        if (decision is null)
        {
            id = Guid.NewGuid();
            var choices = gate is 2 ? Voting.ThreeDoors : Voting.TwoDoors;
            var r = actions.OpenDecision(id, NextFloor(engine.Data), choices, VotingMode.Majority, 0);
            if (!r.Ok)
            {
                log.Add(DebugCategory.Dungeon, "Door not recorded: " + r.Message);
                return;
            }
        }
        else
        {
            id = decision.Id;
        }
        var choiceCount = decision?.Choices.Count ?? (gate is 2 ? 3 : 2);
        int? actual = gate is { } g && g >= 0 && g < choiceCount ? g : null;
        var selector = RecentSelector;
        if (selector is not null && engine.Data.Participants.All(p => p.Key != selector)) selector = null;
        var result = actions.RecordOutcome(id, actual, success ? DecisionResult.Success : DecisionResult.Failure, selector, finalChamber);
        log.Add(DebugCategory.Dungeon, $"Door {(success ? "opened" : "didn't open")} (gate {gate?.ToString() ?? "?"}, by {selector ?? "unattributed"}){(result.Ok ? "" : ": " + result.Message)}");
        lastSelector = null;
        lastGlow = null;
    }

    /// <summary>Chamber of the next door: one more than the doors that opened for the current map.</summary>
    public static int NextFloor(SessionData d) =>
        1 + d.Decisions.Count(x => !x.Cancelled && x.MapId == d.CurrentEntryId && x.Result == DecisionResult.Success);

    // ---- Notices ---------------------------------------------------------------------------------------------------

    private void OnUpdate(IFramework f) => Guard.Run(log, "DungeonService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        var now = Steady.Now;
        if (now < nextTick) return;
        nextTick = now + TimeSpan.FromSeconds(1);
        if (sessions.Engine is not { IsActive: true } engine) return;
        CheckAfterLogin(sessions.Expected!, now);
        if (!settings.VoteNotices || !settings.ChatNotifications) return;
        var latest = engine.Data.Decisions.LastOrDefault(d => !d.Cancelled);
        var utc = sessions.Now;
        if (!ReferenceEquals(engine, noticesFor))
        {
            // After a reload or a late join: a vote that was over by then is old news.
            noticesFor = engine;
            if (latest?.IsClosed(utc) == true) announcedOpen = announcedResult = latest.Id;
        }
        if (latest is null) return;
        if (latest.Id != announcedOpen && !latest.IsClosed(utc))
        {
            announcedOpen = latest.Id;
            var decider = latest.DeciderKey is { } k && Voting.HasDecider(latest.Mode) ? $" {Voting.NameOf(k)} decides." : "";
            notices.Post("vote-open:" + latest.Id, $"{(settings.PlayfulMessages ? "Door Democracy! The kitties must choose" : "Door vote")}: chamber {latest.Floor}, {(int)(latest.ClosesUtc - utc).TotalSeconds} s.{decider} (/lk vote)");
        }
        if (latest.Id != announcedResult && latest.IsClosed(utc) && latest.Votes.Count > 0 && latest.OpenedUtc != latest.ClosesUtc)
        {
            announcedResult = latest.Id;
            var t = Voting.Tally(latest, utc);
            notices.Post("vote-result:" + latest.Id, (t.Winner is { } w
                ? (settings.PlayfulMessages ? $"The kitties have spoken: {latest.Choices[w]}! Open it yourself, toebeans crossed." : $"Vote result: {latest.Choices[w]} ({t.Reason}). Open the door yourself.")
                : $"No winner ({t.Reason})."));
        }
    }
}
