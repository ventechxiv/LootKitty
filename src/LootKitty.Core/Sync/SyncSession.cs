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

    private sealed class PendingCommand(string commandId, string op, string frame)
    {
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
    private SessionSnapshot? importOnWelcome;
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
        this.importOnWelcome = importOnWelcome;
        Clock = new SyncClock(time);
        Engine = new SessionEngine(data, "relay-client", Clock, log);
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

    public void OnMessage(string text)
    {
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
        var command = new PendingCommand(commandId, op, frame);
        // The relay refuses everything else until the host's session has been shared.
        if (op == Ops.SessionImport) pending.Insert(0, command);
        else pending.Add(command);
        if (op == Ops.MemberLeave) leaving = true;
        Flush();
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
        if (!Data.Imported && importOnWelcome is { } start) Engine.Import(start, me);
        foreach (var c in pending.ToList())
        {
            if (c.Op == Ops.MemberLeave) continue;
            var args = JsonNode.Parse(c.Frame)!["args"] as JsonObject ?? [];
            var r = SessionOps.Apply(Engine, Clock, new ProtocolEvent(Info.LastSeq, c.CommandId, MemberId ?? me, c.Op, args, time.GetUtcNow()), MemberId);
            if (!r.Ok) log.Add(DebugCategory.Sync, $"Waiting {c.Op} not applied: {r.Message}");
        }
        if (leaving && Data.Imported) Engine.End(me);
        pending.Clear();
        importOnWelcome = null;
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
            };
            info.LastSeq = 0;
            Engine = new SessionEngine(fresh, "relay-client", Clock, log);
            log.Add(DebugCategory.Sync, "Relay sent a full reset; rebuilding the session");
        }
        ReadMembers(o["members"] as JsonArray);
        Status = SyncStatus.Online;
        foreach (var e in (o["events"] as JsonArray ?? []).OfType<JsonObject>()) Accept(ProtocolEvent.Parse(e));
        Drain();
        log.Add(DebugCategory.Sync, $"Welcome as {Info.MemberId}, at seq {Info.LastSeq}, host {Data.HostMemberId}");

        // A new connection: nothing sent on the old one is certain to have arrived (the relay ignores repeats).
        foreach (var c in pending) c.Sent = false;
        sentTimes.Clear();
        holdUntil = DateTimeOffset.MinValue;
        if (!Data.Imported && IsHost && pending.All(p => p.Op != Ops.SessionImport))
        {
            var snapshot = importOnWelcome ?? SessionSnapshot.From(new SessionData { SessionId = Data.SessionId, Name = Data.Name, StartedUtc = Data.StartedUtc, State = SessionState.Preparing });
            // Players with LootKitty join as members; only the host's hand-added players come from the snapshot.
            Send(Ops.SessionImport, new JsonObject { ["snapshot"] = ProtocolJson.ToNode(snapshot) });
        }
        importOnWelcome = null;
        Flush();
        Changed?.Invoke();
    }

    private void OnEvent(ProtocolEvent e)
    {
        if (Status != SyncStatus.Online) return; // events before the welcome are covered by it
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
        var mine = e.CommandId is not null && pending.RemoveAll(p => p.CommandId == e.CommandId) > 0;
        var r = SessionOps.Apply(Engine, Clock, e, Info.MemberId);
        Info.LastSeq = e.Seq;
        log.Add(DebugCategory.Sync, $"#{e.Seq} {e.Op} by {SessionOps.ActorKey(Data, e.Actor)}{(r.Ok ? "" : " — not applied: " + r.Message)}");
        if (mine && !r.Ok) Notice?.Invoke(r.Message);
        if (e.Op == Ops.MemberLeave && e.Args["memberId"]?.GetValue<string>() == Info.MemberId) Close("You left the session");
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
        if (commandId is not null) pending.RemoveAll(p => p.CommandId == commandId);

        if (Status == SyncStatus.Joining && code is "not_found" or "full" or "taken" or "invalid" or "quota")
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
        Notice?.Invoke(code == "rate_limited" ? "Slow down a little: too many changes at once." : message);
    }

    private void Write(JsonObject frame) => Outgoing?.Invoke(ProtocolJson.Write(frame));
}
