using System.Text.Json;
using System.Text.Json.Nodes;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Sync;

public enum SyncStatus
{
    /// <summary>Not connected; the connection retries on its own.</summary>
    Offline,
    /// <summary>Connected, waiting for the relay's welcome.</summary>
    Joining,
    Online,
    /// <summary>Left, removed, or the session is gone. No more reconnects.</summary>
    Closed,
}

public sealed record SyncMember(string MemberId, string Name, string World, bool Connected, DateTimeOffset JoinedUtc)
{
    public string Key => $"{Name}@{World}";
}

/// <summary>
/// The client side of the sync protocol (docs/protocol.md), without I/O: frames come in through <see cref="OnMessage"/>
/// and go out through <see cref="Outgoing"/>. Applies relay events strictly in <c>seq</c> order (gaps are buffered and
/// re-requested, duplicates ignored), keeps unconfirmed commands and sends them again after a reconnect.
/// Not thread-safe: call from one thread (the plugin's framework thread).
/// </summary>
public sealed class SyncSession
{
    private const int MaxBufferedEvents = 2000;

    private readonly TimeProvider time;
    private readonly DebugLog log;
    /// <summary>The relay accepts 20 commands per 10 s and connection; stay a little below it (network delays bunch frames up).</summary>
    public const int MaxCommandsPerWindow = 18;
    public static readonly TimeSpan CommandWindow = TimeSpan.FromSeconds(11);

    /// <summary>The relay takes 64 KiB for the whole frame.</summary>
    private const int MaxImportBytes = 60 * 1024;

    private sealed class PendingCommand(string commandId, string op, string frame, DateTimeOffset? utc)
    {
        public DateTimeOffset? Utc { get; } = utc;
        public string CommandId { get; } = commandId;
        public string Op { get; } = op;
        public string Frame { get; } = frame;
        public bool Sent { get; set; }
    }

    private readonly List<PendingCommand> pending = [];
    private readonly Queue<DateTimeOffset> sentTimes = new();
    private DateTimeOffset holdUntil = DateTimeOffset.MinValue;
    private readonly SortedDictionary<long, ProtocolEvent> buffered = [];
    private long resyncRequestedAt = -1;
    private bool leaving;
    private List<SyncMember> members = [];
    private readonly Dictionary<string, (StatusReport Report, DateTimeOffset ReceivedUtc)> statuses = new(StringComparer.Ordinal);

    /// <param name="data">The session to continue (with <see cref="SessionData.Sync"/> set), e.g. restored from disk.</param>
    /// <param name="importOnWelcome">Host only: the local session to share once the relay accepted us.</param>
    public SyncSession(SessionData data, string name, string world, TimeProvider time, DebugLog log, SessionSnapshot? importOnWelcome = null)
    {
        if (data.Sync is null) throw new ArgumentException("Session has no sync info", nameof(data));
        Name = name;
        World = world;
        this.time = time;
        this.log = log;
        data.Sync.Import = importOnWelcome ?? data.Sync.Import;
        Clock = new SyncClock(time);
        Engine = new SessionEngine(data, "relay-client", Clock, log);
        Engine.Changed += OnEngineChanged;
        // Changes that were still waiting when the plugin was last unloaded.
        foreach (var c in data.Sync.Pending) pending.Add(new PendingCommand(c.CommandId, c.Op, c.Frame, c.Utc));
        leaving = pending.Any(c => c.Op == Ops.MemberLeave);
    }

    /// <summary>Also for what never goes through the relay (loot kept on this PC), so that is saved too.</summary>
    private void OnEngineChanged() => Changed?.Invoke();

    private void PendingChanged() => Info.Pending = pending.Select(c => new SavedCommand(c.CommandId, c.Op, c.Frame, c.Utc)).ToList();

    /// <summary>Host: the session hasn't reached the relay yet, so this PC has the only copy.</summary>
    public bool HasUnsharedSession => !Data.Imported && (Info.Import is not null || pending.Any(p => p.Op == Ops.SessionImport));

    // ---- The session with what is still on its way -----------------------------------------------------------------

    private static bool IsRecord(string op) => op is Ops.LootAdd or Ops.LootUpdate or Ops.ExpenseAdd or Ops.ExpenseUpdate;

    private OperationResult ApplyWaiting(SessionEngine engine, SyncClock clock, PendingCommand c) =>
        SessionOps.Apply(engine, clock, new ProtocolEvent(Info.LastSeq, c.CommandId, MemberId ?? OwnerKey ?? Name, c.Op, Args(c), c.Utc ?? Info.LastEventUtc ?? time.GetUtcNow()), MemberId);

    private (SessionEngine From, long Seq, string Waiting, SessionEngine Engine)? expected;

    /// <summary>
    /// The session as it will be once our waiting changes arrive; the same as <see cref="Engine"/> when nothing waits.
    /// What happens in the game goes on while the relay can't be reached, so whoever records it has to know that Next map
    /// was pressed already, or that this door has its result. For reading only, without the history of events and loot.
    /// </summary>
    public SessionEngine Expected()
    {
        var waiting = pending.Where(c => !IsRecord(c.Op) && c.Op != Ops.MemberLeave).ToList();
        if (waiting.Count == 0 || !Data.Imported)
        {
            expected = null;
            return Engine;
        }
        var ids = string.Join(',', waiting.Select(c => c.CommandId));
        if (expected is { } known && ReferenceEquals(known.From, Engine) && known.Seq == Info.LastSeq && known.Waiting == ids) return known.Engine;
        var copy = Copy(Data);
        var clock = new SyncClock(time);
        var engine = new SessionEngine(copy, "expected", clock, new DebugLog(time, 10));
        foreach (var c in waiting) ApplyWaiting(engine, clock, c);
        expected = (Engine, Info.LastSeq, ids, engine);
        return engine;
    }

    private static SessionData Copy(SessionData d)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(d, Persistence.JsonFileStore.Options)!.AsObject();
        foreach (var unused in (string[])[nameof(d.Events), nameof(d.Loot), nameof(d.Expenses), nameof(d.PrivateLoot), nameof(d.PrivateExpenses), nameof(d.LostKittyIncidents), nameof(d.Sync)])
            json.Remove(unused);
        return System.Text.Json.JsonSerializer.Deserialize<SessionData>(json, Persistence.JsonFileStore.Options)!;
    }

    // ---- Loot and costs that weren't sent yet --------------------------------------------------------------------

    private static JsonObject Args(PendingCommand c) => JsonNode.Parse(c.Frame)!["args"] as JsonObject ?? [];

    private static Guid IdOf(PendingCommand c) => Guid.TryParse(Args(c)["id"]?.GetValue<string>(), out var id) ? id : Guid.Empty;

    /// <summary>What commands of this kind that are still on their way are about.</summary>
    public HashSet<Guid> PendingIds(string op) => pending.Where(c => c.Op == op).Select(IdOf).ToHashSet();

    public bool IsPending(string op, Guid id) => pending.Any(c => c.Op == op && IdOf(c) == id);

    /// <summary>Loot and costs the relay has answered about. One that is still private after that was refused: no use sending it again.</summary>
    private readonly HashSet<Guid> answered = [];
    public bool IsAnswered(Guid id) => answered.Contains(id);

    /// <summary>The relay accepted or refused this command.</summary>
    private bool Answered(string commandId)
    {
        if (pending.FirstOrDefault(p => p.CommandId == commandId) is not { } c) return false;
        if (c.Op is Ops.LootAdd or Ops.ExpenseAdd) answered.Add(IdOf(c));
        pending.Remove(c);
        PendingChanged();
        return true;
    }

    /// <summary>The last thing done on this PC that the relay may never have seen.</summary>
    private DateTimeOffset lastOwnUtc;

    /// <summary>"Share my loot" is off: loot and costs that weren't sent yet stay on this PC instead.</summary>
    public void KeepUnsentPrivate()
    {
        // While connected, a sent one is out already. Without a connection nobody knows; if it did arrive, its event replaces the private copy.
        // Only the player's own: what the host enters for someone without LootKitty is always shared.
        var held = pending.Where(c => c.Op is Ops.LootAdd or Ops.ExpenseAdd && !(c.Sent && Status == SyncStatus.Online)
            && Args(c)["player"]?.GetValue<string>() == OwnerKey).ToList();
        if (held.Count == 0) return;
        foreach (var c in held)
        {
            // The private copy is there already, with any correction (SyncedSessionActions.RecordLoot).
            pending.Remove(c);
            var id = IdOf(c);
            pending.RemoveAll(u => u.Op is Ops.LootUpdate or Ops.ExpenseUpdate && IdOf(u) == id);
        }
        PendingChanged();
        Changed?.Invoke();
    }

    /// <summary>
    /// The session is over: corrections that never reached the relay go into this PC's copy, so history has them. (Loot and
    /// costs themselves have a private copy until the shared one arrives.) Also after leaving, when the player isn't in it.
    /// </summary>
    public void KeepUnsentRecords()
    {
        lastOwnUtc = pending.Where(c => c.Op != Ops.MemberLeave).Select(c => c.Utc ?? default)
            .Concat(Data.PrivateLoot.Select(r => r.Utc)).Concat(Data.PrivateExpenses.Select(r => r.Utc)).DefaultIfEmpty().Max();
        // Left while the relay was out of reach, or it deleted the session meanwhile: nobody else will ever have these, so they count here.
        if (Engine.IsActive)
            foreach (var c in pending.Where(c => !IsRecord(c.Op) && c.Op is not (Ops.SessionEnd or Ops.SessionImport or Ops.MemberLeave)).ToList())
            {
                var r = ApplyWaiting(Engine, Clock, c);
                if (!r.Ok) log.Add(DebugCategory.Sync, $"Waiting {c.Op} not applied: {r.Message}");
            }
        foreach (var c in pending.Where(c => c.Op is Ops.LootUpdate or Ops.ExpenseUpdate).ToList())
        {
            var (id, a) = (IdOf(c), Args(c));
            if (c.Op == Ops.LootUpdate && Data.Loot.FirstOrDefault(r => r.Id == id) is { } loot)
                Engine.CorrectLoot(id, a["quantity"]!.GetValue<long>(), a["soldFor"]?.GetValue<long>(), a["removed"]?.GetValue<bool>() ?? false,
                    Guid.TryParse(a["mapId"]?.GetValue<string>(), out var map) ? map : null, loot.PlayerKey);
            else if (c.Op == Ops.ExpenseUpdate && Data.Expenses.FirstOrDefault(r => r.Id == id) is { } cost)
                Engine.CorrectExpense(id, a["amount"]!.GetValue<long>(), a["note"]?.GetValue<string>() ?? "", a["removed"]?.GetValue<bool>() ?? false, cost.PlayerKey);
        }
        pending.Clear();
        PendingChanged();
    }

    /// <summary>
    /// Ends this PC's copy. If the relay no longer has the session, it was over some time ago, maybe since yesterday: it
    /// then ended when something last happened in it (or was done here offline), not now.
    /// </summary>
    public void EndCopy(string actor)
    {
        try
        {
            if (Gone) Clock.Override = lastOwnUtc > (Info.LastEventUtc ?? default) ? lastOwnUtc : Info.LastEventUtc;
            // Left before the host marked the map just played as done: it counts here too. Theirs wins after rejoining.
            if (Engine.IsActive && Queue.QueueFollowUp.LastMap(Data) is { } last
                && Queue.QueueFollowUp.LooksDone(Data, last, Engine.AllLoot.Any(r => r.MapId == last.Id && !r.Removed)))
                Engine.SetMapStatus(last.Id, Queue.MapStatus.Completed, actor);
            Engine.End(actor);
        }
        finally
        {
            Clock.Override = null;
        }
    }

    /// <summary>
    /// A record of ours arrived as it was first sent, but the private copy was corrected since and that correction isn't on
    /// its way (sharing was turned off in between): send it, or the old version would win.
    /// </summary>
    private void SendCorrection(Economy.LootRecord? loot, Economy.ExpenseRecord? cost)
    {
        if (loot is not null && Data.Loot.FirstOrDefault(r => r.Id == loot.Id) is { } l && !IsPending(Ops.LootUpdate, loot.Id)
            && (l.Quantity, l.SoldFor, l.Removed, l.MapId) != (loot.Quantity, loot.SoldFor, loot.Removed, loot.MapId))
            Send(Ops.LootUpdate, SyncedSessionActions.LootUpdate(loot.Id, loot.Quantity, loot.SoldFor, loot.Removed, loot.MapId));
        if (cost is not null && Data.Expenses.FirstOrDefault(r => r.Id == cost.Id) is { } x && !IsPending(Ops.ExpenseUpdate, cost.Id)
            && (x.Amount, x.Note, x.Removed) != (cost.Amount, cost.Note, cost.Removed))
            Send(Ops.ExpenseUpdate, SyncedSessionActions.ExpenseUpdate(cost.Id, cost.Amount, cost.Note, cost.Removed));
    }

    // ---- Time ----------------------------------------------------------------------------------------------------

    private TimeSpan? relayOffset;
    /// <summary>The relay sends presence right after the welcome and the log behind it: from then on events are fresh.</summary>
    private bool caughtUp;

    /// <summary>
    /// The relay's time, for countdowns: a PC clock that is off would close a vote too early or too late. Worked out from
    /// event times; the least delayed event is the best guess. Differences under 2 s are just network delay.
    /// </summary>
    public DateTimeOffset ServerNow => time.GetUtcNow() + (relayOffset is { } o && o.Duration() >= TimeSpan.FromSeconds(2) ? o : TimeSpan.Zero);

    /// <param name="live">False for the events in a welcome, which may be old: they only prove that the relay's clock is at least that far.</param>
    private void LearnTime(DateTimeOffset eventUtc, bool live)
    {
        var offset = eventUtc - (time.GetUtcNow() - waited);
        if (!live && offset <= TimeSpan.Zero) return;
        if (relayOffset is null || offset > relayOffset) relayOffset = offset;
    }

    /// <summary>New, empty multiplayer session to join (or create) <paramref name="code"/>.</summary>
    public static SessionData NewData(string relayUrl, string code) => new()
    {
        Name = "Multiplayer session",
        State = SessionState.Idle,
        Sync = new SyncInfo { RelayUrl = relayUrl, Code = code },
    };

    /// <summary>Replaced when the relay sends a full reset, so always read it from here.</summary>
    public SessionEngine Engine { get; private set; }
    /// <summary>Character sent in <c>hello</c>. Set before connecting (the character may not be known at load).</summary>
    public string Name { get; set; }
    public string World { get; set; }
    public SyncClock Clock { get; }
    public SessionData Data => Engine.Data;
    public SyncInfo Info => Data.Sync!;
    public SyncStatus Status { get; private set; } = SyncStatus.Offline;
    public string? MemberId => Info.MemberId;
    public bool IsHost => MemberId is not null && Data.HostMemberId == MemberId;
    public IReadOnlyList<SyncMember> Members => members;
    public int PendingCount => pending.Count;
    /// <summary>Why the session closed, if it did.</summary>
    public string? CloseReason { get; private set; }
    /// <summary>The relay says this session is over or never existed (its code is no use any more).</summary>
    public bool Gone { get; private set; }
    /// <summary>"Name@World" of the character this PC joined as; null before the first welcome. Its saved token is only for that character.</summary>
    public string? OwnerKey => MemberId is { } id ? Data.Participants.FirstOrDefault(p => p.MemberId == id)?.Key : null;

    /// <summary>Frames to send. Set by the connection.</summary>
    public Action<string>? Outgoing { get; set; }

    /// <summary>Raised after applied events or a presence change. Save the session on this.</summary>
    public event Action? Changed;

    /// <summary>The host sent this player a reminder (Lost Kitty). Argument: the host's member id.</summary>
    public event Action<string>? Nudged;

    /// <summary>Other members' latest travel status, with when it arrived (local clock, so no clock skew).</summary>
    public IReadOnlyDictionary<string, (StatusReport Report, DateTimeOffset ReceivedUtc)> Statuses => statuses;

    /// <summary>Errors and refusals worth telling the player about.</summary>
    public event Action<string>? Notice;

    // ---- Connection ----------------------------------------------------------------------------------------------

    public void OnConnected()
    {
        if (Status == SyncStatus.Closed) return;
        Status = SyncStatus.Joining;
        buffered.Clear();
        resyncRequestedAt = -1;
        relayOffset = null;
        caughtUp = false;
        Write(new JsonObject
        {
            ["v"] = ProtocolJson.Version,
            ["type"] = "hello",
            ["name"] = Name,
            ["world"] = World,
            ["token"] = Info.Token,
            ["lastSeq"] = Info.LastSeq,
        });
    }

    public void OnDisconnected(string reason)
    {
        if (Status == SyncStatus.Closed) return;
        if (leaving)
        {
            Close("You left the session");
            return;
        }
        Status = SyncStatus.Offline;
        foreach (var m in members.Where(m => m.MemberId == MemberId).ToList()) members[members.IndexOf(m)] = m with { Connected = false };
        log.Add(DebugCategory.Sync, "Disconnected: " + reason);
        Changed?.Invoke();
    }

    /// <summary>Stops syncing for good (left, kicked, or the session is gone).</summary>
    public void Close(string reason)
    {
        if (Status == SyncStatus.Closed) return;
        Status = SyncStatus.Closed;
        CloseReason = reason;
        log.Add(DebugCategory.Sync, "Closed: " + reason);
        Changed?.Invoke();
    }

    /// <summary>How long the frame being handled had waited for the game.</summary>
    private TimeSpan waited;

    /// <param name="delay">Time since the frame arrived.</param>
    public void OnMessage(string text, TimeSpan delay = default)
    {
        waited = delay;
        if (text == "pong") return;
        JsonObject? o;
        try
        {
            o = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException ex)
        {
            log.Add(DebugCategory.Sync, "Unreadable frame: " + ex.Message);
            return;
        }
        if (o is null) return;
        try
        {
            switch (o["type"]?.GetValue<string>())
            {
                case "welcome": OnWelcome(o); break;
                case "event": OnEvent(ProtocolEvent.Parse(o)); break;
                case "presence": OnPresence(o); break;
                case "error": OnError(o); break;
                case "status": OnStatus(o); break;
                case "nudge": Nudged?.Invoke(o["from"]?.GetValue<string>() ?? ""); break;
                default: log.Add(DebugCategory.Sync, "Unknown frame type"); break;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NullReferenceException or JsonException)
        {
            log.Add(DebugCategory.Sync, "Bad frame: " + ex.Message);
        }
    }

    // ---- Commands ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends a command. It takes effect when the relay's event comes back (to everyone at once); while offline it waits
    /// and is sent after reconnecting.
    /// </summary>
    public OperationResult Send(string op, JsonObject args)
    {
        if (Status == SyncStatus.Closed) return OperationResult.Fail("Not in a multiplayer session any more");
        var commandId = Guid.NewGuid().ToString();
        var frame = ProtocolJson.Write(new JsonObject
        {
            ["v"] = ProtocolJson.Version,
            ["type"] = "command",
            ["commandId"] = commandId,
            ["op"] = op,
            ["args"] = args,
        });
        var command = new PendingCommand(commandId, op, frame, ServerNow);
        // The relay refuses everything else until the host's session has been shared.
        if (op == Ops.SessionImport) pending.Insert(0, command);
        else pending.Add(command);
        if (op == Ops.MemberLeave) leaving = true;
        PendingChanged();
        Flush();
        Changed?.Invoke();
        return OperationResult.Success(Status == SyncStatus.Online ? "" : "Offline: will be sent when reconnected");
    }

    /// <summary>Call regularly (the connection's Pump does): sends commands that had to wait for the relay's rate limit.</summary>
    public void Tick() => Flush();

    /// <summary>Sends waiting commands in order, no faster than the relay accepts them.</summary>
    private void Flush()
    {
        if (Status != SyncStatus.Online) return;
        var now = time.GetUtcNow();
        if (now < holdUntil) return;
        while (sentTimes.Count > 0 && now - sentTimes.Peek() >= CommandWindow) sentTimes.Dequeue();
        foreach (var c in pending.Where(p => !p.Sent).ToList())
        {
            if (sentTimes.Count >= MaxCommandsPerWindow) return;
            sentTimes.Enqueue(now);
            c.Sent = true;
            Outgoing?.Invoke(c.Frame);
        }
    }

    /// <summary>
    /// The player stopped sharing: leaves the relay session (if connected) and returns the session as a local one that goes
    /// on on this PC, including changes that were still waiting to be sent. Null if there is nothing to go on with (the
    /// host hadn't shared the session yet). This object is closed afterwards.
    /// </summary>
    public SessionData? StopSharing()
    {
        if (Status == SyncStatus.Online)
            Write(new JsonObject
            {
                ["v"] = ProtocolJson.Version, ["type"] = "command", ["commandId"] = Guid.NewGuid().ToString(), ["op"] = Ops.MemberLeave,
                ["args"] = new JsonObject { ["memberId"] = MemberId },
            });

        var me = Data.Participants.FirstOrDefault(p => MemberId is not null && p.MemberId == MemberId)?.Key ?? $"{Name}@{World}";
        if (!Data.Imported && Info.Import is { } start) Engine.Import(start, me);
        foreach (var c in pending.ToList())
        {
            if (c.Op == Ops.MemberLeave) continue;
            var r = ApplyWaiting(Engine, Clock, c);
            if (!r.Ok) log.Add(DebugCategory.Sync, $"Waiting {c.Op} not applied: {r.Message}");
        }
        if (leaving && Data.Imported) Engine.End(me);
        pending.Clear();
        PendingChanged();
        Info.Import = null;
        Status = SyncStatus.Closed;
        CloseReason = "Sharing turned off";
        log.Add(DebugCategory.Sync, "Sharing turned off; the session goes on on this PC");
        if (!Data.Imported) return null;

        var d = Data;
        foreach (var p in d.Participants)
        {
            p.MemberId = null;
            p.IsLocalPlayer = p.Key == me;
        }
        d.Loot.AddRange(d.PrivateLoot.Where(x => d.Loot.All(y => y.Id != x.Id)).ToList());
        d.Expenses.AddRange(d.PrivateExpenses.Where(x => d.Expenses.All(y => y.Id != x.Id)).ToList());
        d.PrivateLoot = [];
        d.PrivateExpenses = [];
        d.HostMemberId = null;
        d.Imported = false;
        d.Sync = null;
        return d;
    }

    /// <summary>Sends the local player's travel status. Not queued: a status only matters now.</summary>
    public void SendStatus(StatusReport report)
    {
        if (Status != SyncStatus.Online) return;
        Write(new JsonObject { ["v"] = ProtocolJson.Version, ["type"] = "status", ["status"] = report.ToJson() });
    }

    /// <summary>Host: reminds one member where the party is.</summary>
    public OperationResult SendNudge(string memberId)
    {
        if (!IsHost) return OperationResult.Fail("Only the host can send reminders.");
        if (Status != SyncStatus.Online) return OperationResult.Fail("Offline");
        if (memberId == MemberId) return OperationResult.Fail("That's you.");
        Write(new JsonObject { ["v"] = ProtocolJson.Version, ["type"] = "nudge", ["to"] = memberId });
        return OperationResult.Success();
    }

    // ---- Incoming ------------------------------------------------------------------------------------------------

    private void OnWelcome(JsonObject o)
    {
        Info.MemberId = o["memberId"]!.GetValue<string>();
        Info.Token = o["token"]?.GetValue<string>() ?? Info.Token;
        var session = o["session"] as JsonObject;
        if (o["reset"]?.GetValue<bool>() == true)
        {
            var info = Info;
            var fresh = new SessionData
            {
                SessionId = Guid.TryParse(session?["sessionId"]?.GetValue<string>(), out var sid) ? sid : Guid.NewGuid(),
                Name = session?["name"]?.GetValue<string>() ?? "Multiplayer session",
                StartedUtc = DateTimeOffset.TryParse(session?["createdUtc"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var created) ? created : time.GetUtcNow(),
                State = SessionState.Idle,
                Sync = info,
                // This PC only, so the relay can't send it back: keep it.
                PrivateLoot = Data.PrivateLoot,
                PrivateExpenses = Data.PrivateExpenses,
                UnrankedKeys = Data.UnrankedKeys,
            };
            info.LastSeq = 0;
            Engine.Changed -= OnEngineChanged;
            Engine = new SessionEngine(fresh, "relay-client", Clock, log);
            Engine.Changed += OnEngineChanged;
            log.Add(DebugCategory.Sync, "Relay sent a full reset; rebuilding the session");
        }
        ReadMembers(o["members"] as JsonArray);
        Status = SyncStatus.Online;
        foreach (var e in (o["events"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var parsed = ProtocolEvent.Parse(e);
            LearnTime(parsed.Utc, live: false);
            Accept(parsed);
        }
        Drain();
        log.Add(DebugCategory.Sync, $"Welcome as {Info.MemberId}, at seq {Info.LastSeq}, host {Data.HostMemberId}");

        // A new connection: nothing sent on the old one is certain to have arrived (the relay ignores repeats).
        foreach (var c in pending) c.Sent = false;
        sentTimes.Clear();
        holdUntil = DateTimeOffset.MinValue;
        if (!Data.Imported && IsHost && pending.All(p => p.Op != Ops.SessionImport))
        {
            var snapshot = Info.Import ?? SessionSnapshot.From(new SessionData { SessionId = Data.SessionId, Name = Data.Name, StartedUtc = Data.StartedUtc, State = SessionState.Preparing });
            var all = snapshot.Queue.Count;
            snapshot = snapshot.Fit(MaxImportBytes);
            if (snapshot.Queue.Count < all) Notice?.Invoke($"The {all - snapshot.Queue.Count} oldest finished maps were too many to share; they are in this PC's history.");
            // Players with LootKitty join as members; only the host's hand-added players come from the snapshot.
            Send(Ops.SessionImport, new JsonObject { ["snapshot"] = ProtocolJson.ToNode(snapshot) });
        }
        Info.Import = null;
        Flush();
        Changed?.Invoke();
    }

    private void OnEvent(ProtocolEvent e)
    {
        if (Status != SyncStatus.Online) return; // events before the welcome are covered by it
        LearnTime(e.Utc, live: caughtUp && buffered.Count == 0 && e.Seq == Info.LastSeq + 1); // not for a resend either
        Accept(e);
        Drain();
        Changed?.Invoke();
    }

    private void Accept(ProtocolEvent e)
    {
        if (e.Seq <= Info.LastSeq) return; // already applied (duplicate or replayed)
        if (e.Seq > Info.LastSeq + 1)
        {
            if (buffered.Count < MaxBufferedEvents) buffered[e.Seq] = e;
            RequestResync();
            return;
        }
        Apply(e);
    }

    private void Drain()
    {
        while (buffered.Count > 0)
        {
            var first = buffered.First();
            if (first.Key <= Info.LastSeq)
            {
                buffered.Remove(first.Key);
                continue;
            }
            if (first.Key != Info.LastSeq + 1)
            {
                RequestResync();
                return;
            }
            buffered.Remove(first.Key);
            Apply(first.Value);
        }
    }

    private void RequestResync()
    {
        if (resyncRequestedAt == Info.LastSeq) return; // one request per gap
        resyncRequestedAt = Info.LastSeq;
        log.Add(DebugCategory.Sync, $"Gap after seq {Info.LastSeq}; asking the relay to resend");
        Write(new JsonObject { ["v"] = ProtocolJson.Version, ["type"] = "resync", ["lastSeq"] = Info.LastSeq });
    }

    private void Apply(ProtocolEvent e)
    {
        var mine = e.CommandId is not null && Answered(e.CommandId);
        var id = e.Op is Ops.LootAdd or Ops.ExpenseAdd && Guid.TryParse(e.Args["id"]?.GetValue<string>(), out var g) ? g : Guid.Empty;
        var (loot, cost) = (Data.PrivateLoot.FirstOrDefault(x => x.Id == id), Data.PrivateExpenses.FirstOrDefault(x => x.Id == id));
        var open = !mine && pending.Count > 0 && e.Op is Ops.QueueAdvance or Ops.MapStatus ? Data.Queue.Where(q => !q.IsFinished).Select(q => q.Id).ToHashSet() : [];
        var r = SessionOps.Apply(Engine, Clock, e, Info.MemberId);
        foreach (var done in Data.Queue.Where(q => q.IsFinished && open.Contains(q.Id))) DropStatusOf(done.Id);
        Info.LastSeq = e.Seq;
        Info.LastEventUtc = e.Utc;
        log.Add(DebugCategory.Sync, $"#{e.Seq} {e.Op} by {SessionOps.ActorKey(Data, e.Actor)}{(r.Ok ? "" : " — not applied: " + r.Message)}");
        if (mine && !r.Ok) Notice?.Invoke(r.Message);
        if (r.Ok) SendCorrection(loot, cost);
        if (e.Op == Ops.MemberLeave && e.Args["memberId"]?.GetValue<string>() == Info.MemberId) Close("You left the session");
    }

    /// <summary>
    /// Somebody else finished this map while our "portal opened" or "inside the dungeon" was still waiting (we dropped out
    /// of the session in there): sent now, it would put the map back in the queue.
    /// </summary>
    private void DropStatusOf(Guid map)
    {
        if (pending.RemoveAll(c => c.Op == Ops.MapStatus && IdOf(c) == map
            && Args(c)["status"]?.GetValue<string>() is not (nameof(Queue.MapStatus.Completed) or nameof(Queue.MapStatus.Skipped))) > 0) PendingChanged();
    }

    private void OnStatus(JsonObject o)
    {
        var id = o["memberId"]?.GetValue<string>();
        var report = StatusReport.Parse(o["status"] as JsonObject);
        if (id is null || report is null || id == MemberId) return;
        statuses[id] = (report, time.GetUtcNow());
        Changed?.Invoke();
    }

    private void OnPresence(JsonObject o)
    {
        ReadMembers(o["members"] as JsonArray);
        if (Status == SyncStatus.Online) caughtUp = true;
        foreach (var gone in statuses.Keys.Where(k => members.All(m => m.MemberId != k)).ToList()) statuses.Remove(gone);
        Changed?.Invoke();
    }

    private void ReadMembers(JsonArray? list)
    {
        if (list is null) return;
        members = list.OfType<JsonObject>().Select(m => new SyncMember(
            m["memberId"]!.GetValue<string>(),
            m["name"]?.GetValue<string>() ?? "",
            m["world"]?.GetValue<string>() ?? "",
            m["connected"]?.GetValue<bool>() ?? false,
            DateTimeOffset.TryParse(m["joinedUtc"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var j) ? j : default)).ToList();
    }

    private void OnError(JsonObject o)
    {
        var code = o["code"]?.GetValue<string>() ?? "";
        var message = o["message"]?.GetValue<string>() ?? code;
        var commandId = o["commandId"]?.GetValue<string>();
        log.Add(DebugCategory.Sync, $"Relay error {code}: {message}");
        if (commandId is not null && code == "rate_limited")
        {
            // Too fast, not refused: keep it and try again once the relay's window has passed.
            if (pending.FirstOrDefault(p => p.CommandId == commandId) is { } limited)
            {
                limited.Sent = false;
                holdUntil = time.GetUtcNow() + CommandWindow;
            }
            return;
        }
        if (commandId is not null) Answered(commandId);

        if (Status == SyncStatus.Joining && commandId is null && code is "not_found" or "full" or "taken" or "invalid" or "quota")
        {
            Gone = code == "not_found";
            Close(code switch
            {
                "not_found" => "That session doesn't exist any more (or the code is wrong).",
                "full" => "That session is full (8 players).",
                "taken" => $"{Name}@{World} is still connected to that session, or dropped out of it less than a minute ago. Try again in a minute.",
                "quota" => "That session's log is full. Start a new session.",
                _ => message,
            });
            return;
        }
        Notice?.Invoke(message);
    }

    private void Write(JsonObject frame) => Outgoing?.Invoke(ProtocolJson.Write(frame));
}
