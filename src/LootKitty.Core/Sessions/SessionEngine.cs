using LootKitty.Core.Diagnostics;
using LootKitty.Core.Queue;

namespace LootKitty.Core.Sessions;

public sealed record OperationResult(bool Ok, string Message)
{
    public static OperationResult Success(string message = "") => new(true, message);
    public static OperationResult Fail(string message) => new(false, message);
}

/// <summary>
/// The single authority over a session: every change goes through here, is checked against the state rules, recorded as
/// a deduplicated event and logged for the debug window. Not thread-safe: call from the framework/UI thread only.
/// </summary>
public sealed class SessionEngine
{
    private const int MaxStoredEvents = 2000;

    private readonly TimeProvider clock;
    private readonly DebugLog log;
    private readonly string origin;
    private readonly EventLedger ledger = new();

    public SessionEngine(SessionData data, string origin, TimeProvider clock, DebugLog log)
    {
        Data = data;
        this.origin = origin;
        this.clock = clock;
        this.log = log;
        ledger.Restore(data.Events);
    }

    public SessionData Data { get; }
    public SessionState State => Data.State;
    public bool IsActive => Data.State is not (SessionState.Idle or SessionState.SessionCompleted);

    /// <summary>Raised after any accepted change; the plugin saves on this.</summary>
    public event Action? Changed;

    public static SessionEngine StartNew(string name, Participant localPlayer, bool simulated, string origin, TimeProvider clock, DebugLog log)
    {
        var data = new SessionData { Name = name, IsSimulated = simulated, StartedUtc = clock.GetUtcNow() };
        localPlayer.IsLocalPlayer = true;
        localPlayer.HasPlugin = true;
        localPlayer.JoinedUtc = data.StartedUtc;
        data.Participants.Add(localPlayer);
        var engine = new SessionEngine(data, origin, clock, log);
        engine.Record(SessionEventKind.SessionStarted, localPlayer.Key, simulated ? $"{name} (simulated)" : name);
        engine.TransitionTo(SessionState.Preparing, "Session started", localPlayer.Key);
        return engine;
    }

    // ---- State ---------------------------------------------------------------------------------------------------

    public OperationResult TransitionTo(SessionState to, string reason, string actor)
    {
        if (to == Data.State) return OperationResult.Success("Already in that state");
        if (!SessionStateRules.IsAllowed(Data.State, to))
        {
            log.Add(DebugCategory.StateTransition, $"Rejected {Data.State} → {to} ({reason}) by {actor}");
            return OperationResult.Fail($"Can't go from {SessionStateRules.Label(Data.State)} to {SessionStateRules.Label(to)}");
        }
        ApplyTransition(to, reason, actor, isOverride: false);
        return OperationResult.Success();
    }

    /// <summary>Host correction: any state, recorded as an override.</summary>
    public OperationResult ForceState(SessionState to, string reason, string actor)
    {
        if (to == Data.State) return OperationResult.Success("Already in that state");
        ApplyTransition(to, reason, actor, isOverride: true);
        return OperationResult.Success();
    }

    private void ApplyTransition(SessionState to, string reason, string actor, bool isOverride)
    {
        var t = new StateTransition(Data.State, to, reason, actor, clock.GetUtcNow(), isOverride);
        Data.Transitions.Add(t);
        Data.State = to;
        if (to == SessionState.SessionCompleted) Data.EndedUtc = t.Utc;
        log.Add(DebugCategory.StateTransition, $"{t.From} → {t.To}{(isOverride ? " [override]" : "")}: {reason} ({actor})");
        Record(SessionEventKind.StateChanged, actor, $"{t.From}->{t.To}");
    }

    public OperationResult End(string actor)
    {
        if (Data.State == SessionState.SessionCompleted) return OperationResult.Success("Already ended");
        var r = SessionStateRules.IsAllowed(Data.State, SessionState.SessionCompleted)
            ? TransitionTo(SessionState.SessionCompleted, "Session ended", actor)
            : ForceState(SessionState.SessionCompleted, "Session ended mid-map", actor);
        Record(SessionEventKind.SessionEnded, actor, "");
        return r;
    }

    // ---- Queue ---------------------------------------------------------------------------------------------------

    public QueueEntry? CurrentEntry => Data.CurrentEntryId is { } id ? Data.Queue.FirstOrDefault(e => e.Id == id) : null;
    public int CompletedCount => Data.Queue.Count(e => e.Status == MapStatus.Completed);
    public int RemainingCount => Data.Queue.Count(e => !e.IsFinished);

    /// <param name="id">Map id; given by the sender in multiplayer so every client uses the same one. An id already in the queue changes nothing.</param>
    public QueueEntry AddMap(string owner, uint rankId, string mapType, TreasureLocation? location, string actor, Guid? id = null)
    {
        if (id is { } given && Data.Queue.FirstOrDefault(e => e.Id == given) is { } existing) return existing;
        var entry = new QueueEntry { Id = id ?? Guid.NewGuid(), Owner = owner, RankId = rankId, MapType = mapType, Location = location, AddedUtc = clock.GetUtcNow() };
        Data.Queue.Add(entry);
        Record(SessionEventKind.MapAdded, actor, $"{entry.Id}: {owner} {mapType}");
        RefreshUpNext();
        return entry;
    }

    public OperationResult RemoveMap(Guid id, string actor)
    {
        var entry = Data.Queue.FirstOrDefault(e => e.Id == id);
        if (entry is null) return OperationResult.Fail("No such map");
        if (entry.Id == Data.CurrentEntryId && SessionStateRules.IsInsideTreasureContent(Data.State))
            return OperationResult.Fail("That map is being run right now");
        Data.Queue.Remove(entry);
        Data.RemovedMapIds.Add(id);
        if (Data.CurrentEntryId == id) SetCurrent(null, "Current map removed", actor);
        Record(SessionEventKind.MapRemoved, actor, id.ToString());
        RefreshUpNext();
        return OperationResult.Success();
    }

    public OperationResult MoveMap(int from, int to, string actor)
    {
        if (from < 0 || from >= Data.Queue.Count || to < 0 || to >= Data.Queue.Count) return OperationResult.Fail("Position out of range");
        if (from == to) return OperationResult.Success();
        var e = Data.Queue[from];
        Data.Queue.RemoveAt(from);
        Data.Queue.Insert(to, e);
        Record(SessionEventKind.MapMoved, actor, $"{e.Id}: {from}->{to}");
        RefreshUpNext();
        return OperationResult.Success();
    }

    public OperationResult SetLocation(Guid id, TreasureLocation location, string actor)
    {
        var entry = Data.Queue.FirstOrDefault(e => e.Id == id);
        if (entry is null) return OperationResult.Fail("No such map");
        if (entry.Location == location) return OperationResult.Success();
        entry.Location = location;
        Record(SessionEventKind.MapLocationSet, actor, $"{id}: {location.ZoneName} {location.CoordinateText} ({location.Confidence})");
        if (id == Data.CurrentEntryId) BumpDestination($"Location of current map changed", actor);
        return OperationResult.Success();
    }

    /// <summary>Manual status correction (every important state can be fixed by hand).</summary>
    public OperationResult SetMapStatus(Guid id, MapStatus status, string actor)
    {
        var entry = Data.Queue.FirstOrDefault(e => e.Id == id);
        if (entry is null) return OperationResult.Fail("No such map");
        if (entry.Status == status) return OperationResult.Success();
        var now = clock.GetUtcNow();
        if (status is MapStatus.Traveling or MapStatus.AtLocation or MapStatus.InCombat) entry.StartedUtc ??= now;
        if (status is MapStatus.Completed or MapStatus.Skipped) entry.CompletedUtc = now;
        if (status == MapStatus.PortalOpened) entry.Portal = PortalOutcome.PortalOpened;
        else if (status < MapStatus.PortalOpened && entry.Status >= MapStatus.PortalOpened) entry.Portal = PortalOutcome.Unknown; // set back: that portal was a mistake
        Record(SessionEventKind.MapStatusChanged, actor, $"{id}: {entry.Status}->{status}");
        entry.Status = status;
        RefreshUpNext();
        return OperationResult.Success();
    }

    /// <summary>The map the queue would advance to, chosen by the session's <see cref="QueueMode"/>.</summary>
    public QueueEntry? NextEligible() => QueuePicker.Pick(Data);

    public OperationResult SetMode(QueueMode mode, string actor)
    {
        if (Data.Mode == mode) return OperationResult.Success();
        Data.Mode = mode;
        Record(SessionEventKind.QueueModeChanged, actor, mode.ToString());
        RefreshUpNext();
        return OperationResult.Success();
    }

    /// <summary>Party order matters for Round robin and Owner priority.</summary>
    public OperationResult MoveParticipant(int from, int to, string actor)
    {
        if (from < 0 || from >= Data.Participants.Count || to < 0 || to >= Data.Participants.Count) return OperationResult.Fail("Position out of range");
        if (from == to) return OperationResult.Success();
        var p = Data.Participants[from];
        Data.Participants.RemoveAt(from);
        Data.Participants.Insert(to, p);
        Record(SessionEventKind.ParticipantMoved, actor, $"{p.Key}: {from}->{to}");
        RefreshUpNext();
        return OperationResult.Success();
    }

    /// <summary>
    /// Finishes the current map (if any) and makes the next eligible map current. Refused while the party is inside the
    /// current map's combat or dungeon unless <paramref name="hostOverride"/>. Never called because someone changed zone.
    /// </summary>
    public OperationResult Advance(string actor, bool hostOverride = false)
    {
        if (SessionStateRules.IsInsideTreasureContent(Data.State) && !hostOverride)
            return OperationResult.Fail("The party is still in the current map. Finish it first, or use host override.");

        var current = CurrentEntry;
        if (current is { IsFinished: false })
            SetMapStatus(current.Id, current.Status == MapStatus.Waiting || current.Status == MapStatus.UpNext ? MapStatus.Skipped : MapStatus.Completed, actor);

        var next = NextEligible();
        SetCurrent(next, next is null ? "Queue finished" : $"Next map: {next.Owner}", actor);
        if (next is null)
        {
            if (Data.State is not (SessionState.Preparing or SessionState.Idle or SessionState.SessionCompleted)) MoveVia(SessionState.Preparing, "Queue empty", actor);
            return OperationResult.Success("No more maps in the queue");
        }

        var target = next.Location is null ? SessionState.WaitingForMapLocation : SessionState.Traveling;
        SetMapStatus(next.Id, next.Location is null ? MapStatus.UpNext : MapStatus.Traveling, actor);
        MoveVia(target, $"Next map: {next.Owner}", actor);
        return OperationResult.Success(next.Location is null ? $"{next.Owner}'s map needs a location" : $"Next stop: {next.Location.ZoneName}");
    }

    /// <summary>Goes to <paramref name="target"/> through AdvancingQueue when the rules allow; otherwise records an override.</summary>
    private void MoveVia(SessionState target, string reason, string actor)
    {
        if (Data.State == target) return;
        if (SessionStateRules.IsAllowed(Data.State, SessionState.AdvancingQueue) && Data.State != SessionState.AdvancingQueue)
            ApplyTransition(SessionState.AdvancingQueue, reason, actor, false);
        if (SessionStateRules.IsAllowed(Data.State, target)) ApplyTransition(target, reason, actor, false);
        else ApplyTransition(target, reason, actor, isOverride: true);
    }

    private void SetCurrent(QueueEntry? entry, string reason, string actor)
    {
        if (Data.CurrentEntryId == entry?.Id) return;
        Data.CurrentEntryId = entry?.Id;
        BumpDestination(reason, actor);
    }

    private void BumpDestination(string reason, string actor)
    {
        Data.DestinationRevision++;
        log.Add(DebugCategory.Destination, $"Destination revision {Data.DestinationRevision}: {reason}");
        Record(SessionEventKind.DestinationChanged, actor, $"rev {Data.DestinationRevision}: {reason}");
    }

    /// <summary>True only if a button drawn for <paramref name="revision"/> still targets the live destination.</summary>
    public bool IsDestinationCurrent(int revision) => revision == Data.DestinationRevision;

    private void RefreshUpNext()
    {
        var next = NextEligible();
        foreach (var e in Data.Queue)
        {
            if (e.Status == MapStatus.UpNext && e != next) e.Status = MapStatus.Waiting;
        }
        if (next is { Status: MapStatus.Waiting }) next.Status = MapStatus.UpNext;
    }

    // ---- Participants --------------------------------------------------------------------------------------------

    public OperationResult AddParticipant(string name, string world, bool hasPlugin, string actor)
    {
        if (string.IsNullOrWhiteSpace(name)) return OperationResult.Fail("Name required");
        if (Data.Participants.Count >= 8) return OperationResult.Fail("A session holds at most 8 players");
        var p = new Participant { Name = name.Trim(), World = world.Trim(), HasPlugin = hasPlugin, JoinedUtc = clock.GetUtcNow() };
        if (Data.Participants.Any(x => x.Key == p.Key)) return OperationResult.Fail("Already in the session");
        Data.Participants.Add(p);
        Record(SessionEventKind.ParticipantAdded, actor, p.Key);
        return OperationResult.Success();
    }

    public OperationResult RemoveParticipant(string key, string actor)
    {
        var p = Data.Participants.FirstOrDefault(x => x.Key == key);
        if (p is null) return OperationResult.Fail("Not in the session");
        if (p.IsLocalPlayer || p.MemberId is not null) return OperationResult.Fail("Players with LootKitty leave the session themselves");
        Data.Participants.Remove(p);
        Record(SessionEventKind.ParticipantRemoved, actor, key);
        return OperationResult.Success();
    }

    // ---- Multiplayer (applied from relay events, see SessionOps) -------------------------------------------------

    /// <summary>A player with LootKitty joined: links a player added by hand with the same name, or adds them.</summary>
    public OperationResult UpsertMember(string memberId, string name, string world, string actor)
    {
        var p = Data.Participants.FirstOrDefault(x => x.MemberId == memberId)
                ?? Data.Participants.FirstOrDefault(x => x.MemberId is null && x.Key == $"{name}@{world}");
        if (p is null)
        {
            if (Data.Participants.Count >= 8) return OperationResult.Fail("A session holds at most 8 players");
            p = new Participant { Name = name, World = world, JoinedUtc = clock.GetUtcNow() };
            Data.Participants.Add(p);
        }
        p.MemberId = memberId;
        p.HasPlugin = true;
        Record(SessionEventKind.MemberJoined, actor, $"{p.Key} ({memberId})");
        return OperationResult.Success();
    }

    public OperationResult RemoveMember(string memberId, string actor)
    {
        var p = Data.Participants.FirstOrDefault(x => x.MemberId == memberId);
        if (p is null) return OperationResult.Fail("Not in the session");
        Data.Participants.Remove(p);
        var former = new SnapshotParticipant(p.Name, p.World);
        if (!Data.FormerMembers.Contains(former)) Data.FormerMembers.Add(former);
        Record(SessionEventKind.MemberLeft, actor, p.Key);
        RefreshUpNext();
        return OperationResult.Success();
    }

    public OperationResult SetHost(string memberId, string actor)
    {
        if (Data.HostMemberId == memberId) return OperationResult.Success();
        Data.HostMemberId = memberId;
        Record(SessionEventKind.HostChanged, actor, memberId);
        return OperationResult.Success();
    }

    /// <summary>
    /// Takes over the host's shared session. Players already connected stay; players the host added by hand are added;
    /// the order is the host's party order, then anyone not in it.
    /// </summary>
    public OperationResult Import(SessionSnapshot s, string actor)
    {
        if (Data.Imported) return OperationResult.Fail("Session already shared");
        Data.SessionId = s.SessionId;
        Data.Name = s.Name;
        Data.StartedUtc = s.StartedUtc;
        Data.State = s.State;
        Data.Mode = s.Mode;
        Data.Queue = s.Queue.ToList();
        Data.CurrentEntryId = s.CurrentEntryId is { } c && Data.Queue.Any(e => e.Id == c) ? c : null;
        Data.DestinationRevision = s.DestinationRevision + 1;

        var members = Data.Participants.Where(p => p.MemberId is not null).ToList();
        var ordered = new List<Participant>();
        foreach (var sp in s.Participants)
        {
            var key = $"{sp.Name}@{sp.World}";
            if (ordered.Any(p => p.Key == key)) continue;
            var member = members.FirstOrDefault(m => m.Key == key);
            ordered.Add(member ?? new Participant { Name = sp.Name, World = sp.World, HasPlugin = false, JoinedUtc = clock.GetUtcNow() });
        }
        ordered.AddRange(members.Where(m => !ordered.Contains(m)));
        // Too many: players with LootKitty are really here, so hand-added ones give way (the relay counts the same way).
        var places = Math.Max(0, 8 - members.Count);
        Data.Participants = ordered.Where(p => p.MemberId is not null || places-- > 0).ToList();
        Data.Imported = true;
        Record(SessionEventKind.SessionImported, actor, $"{s.Name}: {s.Queue.Count} maps, {Data.Participants.Count} players");
        RefreshUpNext();
        return OperationResult.Success();
    }

    // ---- Door Democracy --------------------------------------------------------------------------------------------

    /// <summary>"Name@World" of the host (multiplayer) or of the local player (local session).</summary>
    public string? HostKey => Data.HostMemberId is { } h
        ? Data.Participants.FirstOrDefault(p => p.MemberId == h)?.Key
        : Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key;

    public Dungeon.DoorDecision? ActiveDecision => Data.Decisions.LastOrDefault(d => d.IsActive);

    /// <summary>Opens a vote. One at a time; <paramref name="seconds"/> 0 records a door without a vote.</summary>
    public OperationResult OpenDecision(Guid id, int floor, IReadOnlyList<string> choices, Dungeon.VotingMode mode, int seconds, string actor)
    {
        if (Data.Decisions.Any(d => d.Id == id)) return OperationResult.Fail("That vote exists already");
        if (ActiveDecision is not null) return OperationResult.Fail("Finish or cancel the current vote first");
        if (choices.Count is < 2 or > Dungeon.Voting.MaxChoices || choices.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 24))
            return OperationResult.Fail("A vote needs 2 to 6 choices");
        if (seconds is < 0 or > Dungeon.Voting.MaxSeconds || floor is < 1 or > 20) return OperationResult.Fail("Invalid timer or chamber");
        var now = clock.GetUtcNow();
        var current = CurrentEntry;
        var d = new Dungeon.DoorDecision
        {
            Id = id, MapId = current?.Id, Floor = floor, Choices = choices.Select(c => c.Trim()).ToList(), Mode = mode,
            OpenedUtc = now, ClosesUtc = now + TimeSpan.FromSeconds(seconds),
            DeciderKey = mode switch
            {
                Dungeon.VotingMode.MapOwnerDecides => current is null ? null : Data.Participants.FirstOrDefault(p => p.Name == current.Owner)?.Key,
                Dungeon.VotingMode.HostDecides => HostKey,
                Dungeon.VotingMode.RotatingCaptain => NextCaptain(),
                _ => null,
            },
        };
        Data.Decisions.Add(d);
        if (Data.State == SessionState.InsideTreasureDungeon) ApplyTransition(SessionState.DungeonDecision, $"Door vote, chamber {floor}", actor, isOverride: false);
        Record(SessionEventKind.DecisionOpened, actor, $"{id}: chamber {floor}, {d.Choices.Count} choices, {mode}, {seconds} s");
        return OperationResult.Success();
    }

    /// <summary>The next player in party order after the last decision's captain.</summary>
    private string? NextCaptain()
    {
        if (Data.Participants.Count == 0) return null;
        var last = Data.Decisions.LastOrDefault(d => d.Mode == Dungeon.VotingMode.RotatingCaptain && d.DeciderKey is not null)?.DeciderKey;
        var i = last is null ? -1 : Data.Participants.FindIndex(p => p.Key == last);
        return Data.Participants[(i + 1) % Data.Participants.Count].Key;
    }

    /// <summary>A vote, or a changed vote. Refused once the vote is closed (by the event's time, so every client agrees).</summary>
    public OperationResult CastVote(Guid id, int choice, string voterKey)
    {
        var d = Data.Decisions.FirstOrDefault(x => x.Id == id);
        if (d is null || d.Cancelled) return OperationResult.Fail("No such vote");
        if (d.IsClosed(clock.GetUtcNow())) return OperationResult.Fail("Voting has closed");
        if (choice < 0 || choice >= d.Choices.Count) return OperationResult.Fail("No such choice");
        if (Data.Participants.All(p => p.Key != voterKey)) return OperationResult.Fail("Only players in the session can vote");
        if (d.Votes.TryGetValue(voterKey, out var old) && old == choice) return OperationResult.Success();
        d.Votes[voterKey] = choice;
        Record(SessionEventKind.VoteCast, voterKey, $"{id}");
        return OperationResult.Success();
    }

    public OperationResult CloseDecision(Guid id, string actor)
    {
        var d = Data.Decisions.FirstOrDefault(x => x.Id == id);
        if (d is null || d.Cancelled) return OperationResult.Fail("No such vote");
        var now = clock.GetUtcNow();
        if (d.IsClosed(now)) return OperationResult.Success("Already closed");
        d.ClosedUtc = now;
        Record(SessionEventKind.DecisionClosed, actor, $"{id}");
        return OperationResult.Success();
    }

    public OperationResult CancelDecision(Guid id, string actor)
    {
        var d = Data.Decisions.FirstOrDefault(x => x.Id == id);
        if (d is null) return OperationResult.Fail("No such vote");
        if (d.Cancelled) return OperationResult.Success();
        d.Cancelled = true;
        if (Data.State == SessionState.DungeonDecision) ApplyTransition(SessionState.InsideTreasureDungeon, "Door vote cancelled", actor, isOverride: false);
        Record(SessionEventKind.DecisionCancelled, actor, $"{id}");
        return OperationResult.Success();
    }

    /// <summary>
    /// What actually happened at the door, separate from the vote. Can be recorded again to correct it. A door that
    /// opened returns to the dungeon; one that didn't ends the run (Recording rewards).
    /// </summary>
    public OperationResult RecordOutcome(Guid id, int? actualChoice, Dungeon.DecisionResult result, string? selectorKey, bool finalChamber, string actor)
    {
        var d = Data.Decisions.FirstOrDefault(x => x.Id == id);
        if (d is null || d.Cancelled) return OperationResult.Fail("No such vote");
        if (result == Dungeon.DecisionResult.Pending) return OperationResult.Fail("Choose what happened");
        if (actualChoice is { } c && (c < 0 || c >= d.Choices.Count)) return OperationResult.Fail("No such choice");
        if (selectorKey is not null && Data.Participants.All(p => p.Key != selectorKey)) return OperationResult.Fail("The door opener isn't in the session");
        if (d.Result == result && d.ActualChoice == actualChoice && d.SelectorKey == selectorKey && d.FinalChamber == finalChamber) return OperationResult.Success();
        var now = clock.GetUtcNow();
        if (!d.IsClosed(now)) d.ClosedUtc = now;
        d.ActualChoice = actualChoice;
        d.Result = result;
        d.SelectorKey = selectorKey;
        d.FinalChamber = finalChamber && result == Dungeon.DecisionResult.Success;
        d.OutcomeUtc ??= now;
        if (Data.State == SessionState.DungeonDecision)
            ApplyTransition(result == Dungeon.DecisionResult.Success ? SessionState.InsideTreasureDungeon : SessionState.RecordingRewards,
                result == Dungeon.DecisionResult.Success ? "The door opened" : "The door didn't open", actor, isOverride: false);
        Record(SessionEventKind.DecisionOutcome, actor, $"{id}: {result}, choice {actualChoice?.ToString() ?? "?"}, by {selectorKey ?? "unattributed"}{(d.FinalChamber ? ", final chamber" : "")}");
        return OperationResult.Success();
    }

    // ---- Lost Kitty ----------------------------------------------------------------------------------------------

    /// <summary>Records a wrong turn or reunion. Ignored if the same (player, destination, kind) was recorded already.</summary>
    public OperationResult RecordLostKittyIncident(string key, string name, LostKitty.IncidentKind kind, int revision, double delaySeconds, string actor)
    {
        if (Data.LostKittyIncidents.Any(i => i.Key == key && i.Revision == revision && i.Kind == kind)) return OperationResult.Fail("Already recorded");
        if (Data.LostKittyIncidents.Count >= 500) return OperationResult.Fail("Too many incidents");
        Data.LostKittyIncidents.Add(new LostKittyRecord(key, name, kind, revision, clock.GetUtcNow(), Math.Round(delaySeconds)));
        Record(SessionEventKind.LostKittyIncident, actor, $"{key}: {kind} ({delaySeconds:0} s)");
        return OperationResult.Success();
    }

    // ---- Loot and costs ------------------------------------------------------------------------------------------

    /// <summary>Shared and this-PC-only loot together (profit uses both; only the shared part is the same everywhere).</summary>
    public IEnumerable<Economy.LootRecord> AllLoot => Data.Loot.Concat(Data.PrivateLoot);
    public IEnumerable<Economy.ExpenseRecord> AllExpenses => Data.Expenses.Concat(Data.PrivateExpenses);

    /// <summary>A player records their own loot; the host may record it for anyone (e.g. players without LootKitty).</summary>
    private bool MayRecordFor(string playerKey, string actor) => actor == playerKey || actor == HostKey;

    /// <param name="privateRecord">Kept on this PC only (multiplayer with "Share my loot" off). No permission check: it is the player's own copy.</param>
    public OperationResult AddLoot(Economy.LootRecord r, string actor, bool privateRecord = false)
    {
        if (Data.Loot.Any(x => x.Id == r.Id) || (privateRecord && Data.PrivateLoot.Any(x => x.Id == r.Id))) return OperationResult.Fail("Already recorded");
        if (r.Quantity is < 1 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Quantity must be 1 or more");
        if (r.SoldFor is < 0 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Invalid sale amount");
        if (r.ItemName.Length > Economy.EconomyLimits.MaxNameLength) return OperationResult.Fail("Item name too long");
        if (Data.Participants.All(p => p.Key != r.PlayerKey)) return OperationResult.Fail("That player isn't in the session");
        if (!privateRecord && !MayRecordFor(r.PlayerKey, actor)) return OperationResult.Fail("Only the player or the host can record their loot");
        var list = privateRecord ? Data.PrivateLoot : Data.Loot;
        if (list.Count >= Economy.EconomyLimits.MaxLoot) return OperationResult.Fail("Too many loot records");
        var copy = new Economy.LootRecord
        {
            Id = r.Id, PlayerKey = r.PlayerKey, MapId = r.MapId, ItemId = r.ItemId, ItemName = r.ItemName, Quantity = r.Quantity, Hq = r.Hq,
            Trade = r.Trade, InDungeon = r.InDungeon, SoldFor = r.SoldFor, Source = r.Source, Removed = r.Removed,
            Utc = r.Utc == default ? clock.GetUtcNow() : r.Utc,
        };
        list.Add(copy);
        // Published: the private copy is now the shared one.
        if (!privateRecord) Data.PrivateLoot.RemoveAll(x => x.Id == r.Id);
        Record(SessionEventKind.LootRecorded, actor, $"{r.Id}: {r.PlayerKey} {r.Quantity} × {r.ItemName}{(r.Hq ? " (HQ)" : "")}{(privateRecord ? " [private]" : "")}");
        return OperationResult.Success();
    }

    /// <summary>Corrects a loot record: quantity, a recorded sale, the map it came from, or removes it (and back).</summary>
    public OperationResult CorrectLoot(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId, string actor)
    {
        var shared = Data.Loot.FirstOrDefault(x => x.Id == id);
        var r = shared ?? Data.PrivateLoot.FirstOrDefault(x => x.Id == id);
        if (r is null) return OperationResult.Fail("No such loot record");
        if (shared is not null && !MayRecordFor(r.PlayerKey, actor)) return OperationResult.Fail("Only the player or the host can correct their loot");
        if (quantity is < 1 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Quantity must be 1 or more");
        if (soldFor is < 0 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Invalid sale amount");
        if (r.Quantity == quantity && r.SoldFor == soldFor && r.Removed == removed && r.MapId == mapId) return OperationResult.Success();
        r.Quantity = quantity;
        r.SoldFor = soldFor;
        r.Removed = removed;
        r.MapId = mapId;
        r.Source = Economy.EconomySource.Manual;
        Record(SessionEventKind.LootCorrected, actor, $"{id}: {quantity} × {r.ItemName}{(soldFor is { } s ? $", sold for {s:N0}" : "")}{(removed ? ", removed" : "")}");
        return OperationResult.Success();
    }

    public OperationResult AddExpense(Economy.ExpenseRecord r, string actor, bool privateRecord = false)
    {
        if (Data.Expenses.Any(x => x.Id == r.Id) || (privateRecord && Data.PrivateExpenses.Any(x => x.Id == r.Id))) return OperationResult.Fail("Already recorded");
        if (r.Amount is < 0 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Invalid amount");
        if (r.Note.Length > Economy.EconomyLimits.MaxNoteLength) return OperationResult.Fail("Note too long");
        if (Data.Participants.All(p => p.Key != r.PlayerKey)) return OperationResult.Fail("That player isn't in the session");
        if (!privateRecord && !MayRecordFor(r.PlayerKey, actor)) return OperationResult.Fail("Only the player or the host can record their costs");
        var list = privateRecord ? Data.PrivateExpenses : Data.Expenses;
        if (list.Count >= Economy.EconomyLimits.MaxExpenses) return OperationResult.Fail("Too many cost records");
        list.Add(new Economy.ExpenseRecord
        {
            Id = r.Id, PlayerKey = r.PlayerKey, MapId = r.MapId, Kind = r.Kind, Amount = r.Amount, Note = r.Note, Source = r.Source,
            Removed = r.Removed, Utc = r.Utc == default ? clock.GetUtcNow() : r.Utc,
        });
        if (!privateRecord) Data.PrivateExpenses.RemoveAll(x => x.Id == r.Id);
        Record(SessionEventKind.ExpenseRecorded, actor, $"{r.Id}: {r.PlayerKey} {r.Kind} {r.Amount:N0}{(privateRecord ? " [private]" : "")}");
        return OperationResult.Success();
    }

    public OperationResult CorrectExpense(Guid id, long amount, string note, bool removed, string actor)
    {
        var shared = Data.Expenses.FirstOrDefault(x => x.Id == id);
        var r = shared ?? Data.PrivateExpenses.FirstOrDefault(x => x.Id == id);
        if (r is null) return OperationResult.Fail("No such cost record");
        if (shared is not null && !MayRecordFor(r.PlayerKey, actor)) return OperationResult.Fail("Only the player or the host can correct their costs");
        if (amount is < 0 or > Economy.EconomyLimits.MaxAmount) return OperationResult.Fail("Invalid amount");
        if (note.Length > Economy.EconomyLimits.MaxNoteLength) return OperationResult.Fail("Note too long");
        if (r.Amount == amount && r.Note == note && r.Removed == removed) return OperationResult.Success();
        r.Amount = amount;
        r.Note = note;
        r.Removed = removed;
        r.Source = Economy.EconomySource.Manual;
        Record(SessionEventKind.ExpenseCorrected, actor, $"{id}: {r.Kind} {amount:N0}{(removed ? ", removed" : "")}");
        return OperationResult.Success();
    }

    /// <summary>This PC's note that a player left themselves out of rankings (or came back). Local only, not an event.</summary>
    public void SetUnranked(string key, bool unranked)
    {
        if (unranked == Data.UnrankedKeys.Contains(key)) return;
        if (unranked) Data.UnrankedKeys.Add(key);
        else Data.UnrankedKeys.Remove(key);
        Changed?.Invoke();
    }

    // ---- Events --------------------------------------------------------------------------------------------------

    /// <summary>Applies an event from elsewhere (Phase 3 relay). Returns whether it was new.</summary>
    public EventAcceptance AcceptRemote(SessionEvent e)
    {
        var r = ledger.TryAccept(e);
        log.Add(DebugCategory.Sync, $"{r}: {e.Kind} #{e.Sequence} from {e.Origin}");
        if (r == EventAcceptance.Accepted) Store(e);
        return r;
    }

    private void Record(SessionEventKind kind, string actor, string detail)
    {
        var e = new SessionEvent(Guid.NewGuid(), origin, ++Data.LastLocalSequence, kind, actor, clock.GetUtcNow(), detail);
        if (ledger.TryAccept(e) != EventAcceptance.Accepted) return;
        Store(e);
        Changed?.Invoke();
    }

    private void Store(SessionEvent e)
    {
        Data.Events.Add(e);
        if (Data.Events.Count > MaxStoredEvents) Data.Events.RemoveRange(0, Data.Events.Count - MaxStoredEvents);
    }
}
