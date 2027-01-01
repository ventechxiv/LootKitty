using LootKitty.Core.Diagnostics;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Notifications;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace LootKitty.Plugin;

/// <summary>
/// Lost Kitty: reads where the local player is, reports it to the session (as the privacy settings allow), and works
/// out everyone's travel status with <see cref="LostKittyTracker"/>. Only ever shows information and local notices; it
/// never moves, teleports or flags anything by itself.
///
/// Game data used (checked in the installed Dalamud.xml, 2026-12-06): <c>IClientState.TerritoryType/Instance</c>,
/// <c>IObjectTable.LocalPlayer</c> (<c>Position</c>, <c>IsCasting</c>, <c>CastActionId</c>, <c>CastActionType</c>),
/// <c>ICondition</c> flags, <c>IPartyList</c> members' <c>Territory</c> and <c>Position</c>. Party members' positions
/// are only meaningful in the local player's own zone, so a distance is only worked out there.
/// </summary>
internal sealed class LostKittyService : IDisposable
{
    private readonly SessionController sessions;
    private readonly LootKittySettings settings;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IPartyList party;
    private readonly Notifier notices;
    private ArrivalNotices arrivals = new();
    private Guid arrivalsFor;
    private readonly DebugLog log;
    private readonly LostKittyTracker tracker = new(Steady.Clock);
    private readonly StatusReporter reporter = new(Steady.Clock);
    private readonly HashSet<uint> travelActions;
    private DateTime nextTick;
    private SyncSession? subscribed;
    private SyncStatus lastSyncStatus;
    private bool wasLost;

    public LostKittyService(SessionController sessions, LootKittySettings settings, IFramework framework,
        IClientState clientState, IObjectTable objects, ICondition condition, IPartyList party, Notifier notices, IDataManager data, DebugLog log)
    {
        this.sessions = sessions;
        this.settings = settings;
        this.framework = framework;
        this.clientState = clientState;
        this.objects = objects;
        this.condition = condition;
        this.party = party;
        this.notices = notices;
        this.log = log;
        travelActions = FindTravelActions(data, log);
        framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        if (subscribed is not null) subscribed.Nudged -= OnNudged;
    }

    /// <summary>Everyone's travel status, refreshed every second.</summary>
    public TravelBoard Board { get; private set; } = TravelBoard.Empty;

    /// <summary>The local player's own row, if in a session.</summary>
    public MemberTravel? Me { get; private set; }

    /// <summary>The host's last reminder, as long as it is about the destination the party still has.</summary>
    public string LastNudge => nudge is { } n && sessions.Engine is { IsActive: true } e && e.Data.SessionId == n.Session && e.Data.DestinationRevision == n.Revision
        && Me?.Status != TravelStatus.AtTreasureLocation ? n.Text : "";
    private (Guid Session, int Revision, string Text)? nudge;

    /// <summary>
    /// Teleport and Return, found by their English names in the Action sheet (row ids are not hard-coded; every row with the
    /// name counts, since only the local player casting it matters). Logged so the
    /// debug window shows what was found.
    /// </summary>
    private static HashSet<uint> FindTravelActions(IDataManager data, DebugLog log)
    {
        var found = new HashSet<uint>();
        try
        {
            foreach (var a in data.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.English))
            {
                var name = a.Name.ExtractText();
                if (name is "Teleport" or "Return") found.Add(a.RowId);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            log.Add(DebugCategory.Capability, "Action sheet unreadable: " + ex.Message);
        }
        log.Add(DebugCategory.Capability, $"Travel actions (Teleport/Return): {string.Join(", ", found)}");
        return found;
    }

    private void OnUpdate(IFramework f) => Guard.Run(log, "LostKittyService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        var now = Steady.Now;
        if (now < nextTick) return;
        nextTick = now + TimeSpan.FromSeconds(1);

        Resubscribe();
        var engine = sessions.Expected; // Next map may have been pressed while the relay is out of reach: nobody is lost by following it
        if (engine is not { IsActive: true } || !clientState.IsLoggedIn || !sessions.IsMine)
        {
            Clear();
            return;
        }

        var destination = Destination;
        var mine = ReadSelf(destination);
        // Sent even with Lost Kitty off (then without a zone), so "leave me out of rankings" reaches everyone.
        Report(mine);
        if (!settings.LostKittyEnabled)
        {
            Clear();
            return;
        }

        var ctx = new TravelContext(engine.State, destination, engine.Data.DestinationRevision, HostKey(engine.Data), engine.Data.SessionId);
        if (arrivalsFor != engine.Data.SessionId)
        {
            arrivalsFor = engine.Data.SessionId;
            arrivals = new ArrivalNotices(); // destination numbers start over in every session
        }
        var inputs = engine.Data.Participants.Select(p => Input(p, mine)).ToList();
        Board = tracker.Evaluate(ctx, inputs);
        Me = Board.Members.FirstOrDefault(m => engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key == m.Key);

        foreach (var incident in Board.NewIncidents) OnIncident(incident, engine.Data);
        NoticeIfLost(destination);
        if (settings.ArrivalNotices && LostKittyTracker.LostDetectionApplies(engine.State)
            && arrivals.Check(engine.Data.DestinationRevision, Me?.Status == TravelStatus.AtTreasureLocation, Board.AtTreasure, Board.Total, settings.PlayfulMessages) is { } arrival)
            notices.Post("arrival:" + engine.Data.SessionId + ":" + engine.Data.DestinationRevision + ":" + Board.AtTreasure, arrival);
    }

    private Core.Queue.TreasureLocation? Destination => sessions.Expected?.CurrentEntry is { IsFinished: false } e ? e.Location : null;

    private void Clear()
    {
        Board = TravelBoard.Empty;
        Me = null;
        wasLost = false;
    }

    private void Resubscribe()
    {
        var sync = sessions.Sync;
        if (!ReferenceEquals(sync, subscribed))
        {
            if (subscribed is not null) subscribed.Nudged -= OnNudged;
            subscribed = sync;
            if (sync is not null) sync.Nudged += OnNudged;
            reporter.Reset();
        }
        // The relay forgets statuses on reconnect: send ours again at once.
        var status = sync?.Status ?? SyncStatus.Offline;
        if (status == SyncStatus.Online && lastSyncStatus != SyncStatus.Online) reporter.Reset();
        lastSyncStatus = status;
    }

    // ---- The local player --------------------------------------------------------------------------------------------

    private TravelObservation ReadSelf(Core.Queue.TreasureLocation? destination)
    {
        var flags = TravelFlags.None;
        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) flags |= TravelFlags.Loading;
        if (condition[ConditionFlag.InCombat]) flags |= TravelFlags.InCombat;
        if (condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78])
            flags |= TravelFlags.InCutscene;
        if (condition[ConditionFlag.Crafting] || condition[ConditionFlag.PreparingToCraft] || condition[ConditionFlag.Gathering]
            || condition[ConditionFlag.OccupiedSummoningBell] || condition[ConditionFlag.OccupiedInQuestEvent] || condition[ConditionFlag.OccupiedInEvent])
            flags |= TravelFlags.Occupied;

        var bound = condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
        // Inside a treasure dungeon the session itself says so; a duty while the party travels means a previous dungeon or other content.
        if (bound) flags |= SessionStateRules.IsInsideTreasureContent(sessions.Expected?.State ?? SessionState.Idle) ? TravelFlags.None : TravelFlags.BoundByDuty;

        float? distance = null;
        if (objects.LocalPlayer is IBattleChara me)
        {
            if (me.IsCasting)
                flags |= travelActions.Contains(me.CastActionId) && (int)me.CastActionType == 1 ? TravelFlags.Teleporting : TravelFlags.Casting;
            if (destination is { WorldX: { } x, WorldZ: { } z } && clientState.TerritoryType == destination.TerritoryId)
            {
                var dx = me.Position.X - x;
                var dz = me.Position.Z - z;
                distance = MathF.Sqrt(dx * dx + dz * dz);
            }
        }

        return new TravelObservation(ObservationSource.Self, Steady.Clock.GetUtcNow(), clientState.TerritoryType, (int)clientState.Instance,
            DistanceBuckets.From(distance), flags);
    }

    /// <summary>Sends our status when it changed (≤ every 5 s) or as a heartbeat (60 s), within the privacy settings.</summary>
    private void Report(TravelObservation mine)
    {
        var sync = sessions.Sync;
        if (sync is not { Status: SyncStatus.Online } || !settings.MultiplayerConsent) return;
        var share = settings.ShareZone && settings.LostKittyEnabled;
        var report = new StatusReport(
            share ? mine.TerritoryId : null,
            share ? mine.Instance : null,
            share && settings.SharePosition ? mine.Distance : DistanceBucket.Unknown,
            share ? mine.Flags : TravelFlags.None, // what the player is doing belongs to "Share my zone" too
            share,
            settings.TrackLostKittyStats,
            !settings.ExcludeMeFromRankings);
        if (reporter.ShouldSend(report)) sync.SendStatus(report);
    }

    // ---- Everyone ----------------------------------------------------------------------------------------------------

    private MemberInput Input(Participant p, TravelObservation mine)
    {
        if (p.IsLocalPlayer) return new MemberInput(p.Key, p.Name, true, true, true, mine);

        var sync = sessions.Sync;
        TravelObservation? report = null;
        var tracked = true;
        var online = true;
        if (p.MemberId is { } id && sync is not null)
        {
            online = sync.Members.FirstOrDefault(m => m.MemberId == id)?.Connected ?? false;
            if (sync.Statuses.TryGetValue(id, out var s))
            {
                report = s.Report.ToObservation(s.ReceivedUtc);
                tracked = s.Report.Tracked;
            }
        }
        var fromParty = PartyListObservation(p, mine);
        var best = TravelObservation.Best(report, fromParty, Steady.Clock.GetUtcNow(), tracker.Options.StaleAfter);
        // A player who stopped sharing isn't tracked from the party list either.
        return new MemberInput(p.Key, p.Name, p.MemberId is not null || p.HasPlugin, online, tracked, best);
    }

    /// <summary>
    /// What the game's party list shows: zone always, distance only in our own zone (positions elsewhere aren't
    /// current). No instance or activity, so wrong instance and deferrals only work with LootKitty reports.
    /// </summary>
    private TravelObservation? PartyListObservation(Participant p, TravelObservation mine)
    {
        for (var i = 0; i < party.Length; i++)
        {
            if (party[i] is not { } m || m.Name.TextValue != p.Name) continue;
            var world = m.World.ValueNullable?.Name.ExtractText() ?? "";
            if (p.World.Length > 0 && world.Length > 0 && world != p.World) continue;
            var territory = m.Territory.RowId;
            float? distance = null;
            if (Destination is { WorldX: { } x, WorldZ: { } z } dest && territory == dest.TerritoryId && territory == mine.TerritoryId)
            {
                var dx = m.Position.X - x;
                var dz = m.Position.Z - z;
                distance = MathF.Sqrt(dx * dx + dz * dz);
            }
            return new TravelObservation(ObservationSource.PartyList, Steady.Clock.GetUtcNow(), territory == 0 ? null : territory, null,
                DistanceBuckets.From(distance), TravelFlags.None);
        }
        return null;
    }

    private static string? HostKey(SessionData d) =>
        d.HostMemberId is { } h ? d.Participants.FirstOrDefault(p => p.MemberId == h)?.Key : d.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key;

    // ---- Incidents, reminders and notices ------------------------------------------------------------------------

    private void OnIncident(LostKittyIncident incident, SessionData data)
    {
        log.Add(DebugCategory.LostKitty, $"Lost Kitty: {incident.Name} {incident.Kind} after {incident.Delay.TotalSeconds:0} s (rev {incident.DestinationRevision})");
        if (incident.Kind == IncidentKind.Reunion && settings.PlayfulMessages)
            notices.Post("reunion:" + incident.MemberKey, KittyMessages.Reunion(true, incident.Name), TimeSpan.FromMinutes(2));

        // One copy of the statistics: the host records (in a local session, this client).
        var actions = sessions.Actions;
        if (actions is null || !actions.CanHost || !StatsAllowed(incident.MemberKey, data)) return;
        var r = actions.RecordLostKittyIncident(incident);
        if (!r.Ok) log.Add(DebugCategory.LostKitty, "Incident not recorded: " + r.Message);
    }

    private bool StatsAllowed(string key, SessionData data)
    {
        var p = data.Participants.FirstOrDefault(x => x.Key == key);
        if (p is null) return false;
        if (p.IsLocalPlayer) return settings.TrackLostKittyStats;
        if (p.MemberId is { } id && sessions.Sync?.Statuses.TryGetValue(id, out var s) == true) return s.Report.Stats;
        return true; // players without LootKitty: the host decides by turning statistics off for the session
    }

    private void NoticeIfLost(Core.Queue.TreasureLocation? destination)
    {
        var lost = Me?.IsLost == true;
        if (lost && !wasLost && destination is not null)
        {
            var text = Me!.Status == TravelStatus.WrongInstance && PartyInstance() is { } inst
                ? KittyMessages.YouSeemInWrongInstance(settings.PlayfulMessages, inst)
                : KittyMessages.YouSeemLost(settings.PlayfulMessages, destination.ZoneName);
            notices.Post("me-lost", text + " (/lk express)", TimeSpan.FromMinutes(2));
        }
        wasLost = lost;
    }

    /// <summary>The instance most kitties in the destination zone are in (for the wrong-instance hint).</summary>
    public int? PartyInstance() =>
        Board.Members.Where(m => m.Status is TravelStatus.InCorrectZone or TravelStatus.TravelingToTreasure or TravelStatus.AtTreasureLocation && m.Instance is > 0)
            .GroupBy(m => m.Instance!.Value).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();

    private void OnNudged(string fromMemberId)
    {
        var from = sessions.Sync?.Members.FirstOrDefault(m => m.MemberId == fromMemberId)?.Name ?? "The host";
        var zone = Destination?.ZoneName ?? "the next treasure zone";
        var text = KittyMessages.Nudge(settings.PlayfulMessages, from, zone);
        if (sessions.Engine is { } engine) nudge = (engine.Data.SessionId, engine.Data.DestinationRevision, text);
        log.Add(DebugCategory.LostKitty, "Reminder received from " + from);
        // A reminder was asked for by the host, so it shows even when other notices are off; it is never sent anywhere.
        notices.Post("nudge", text + " (/lk express)", TimeSpan.FromSeconds(20), always: true);
    }

    /// <summary>Host: reminds a member where the party is. Returns a message for the UI.</summary>
    public string Nudge(MemberTravel member)
    {
        var sync = sessions.Sync;
        var id = sessions.Engine?.Data.Participants.FirstOrDefault(p => p.Key == member.Key)?.MemberId;
        if (sync is null || id is null) return "Reminders only reach players with LootKitty in a multiplayer session.";
        var r = sync.SendNudge(id);
        return r.Ok ? $"Reminder sent to {member.Name}." : r.Message;
    }
}
