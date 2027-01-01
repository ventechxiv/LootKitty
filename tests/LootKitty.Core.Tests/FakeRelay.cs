using System.Text.Json.Nodes;
using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

/// <summary>
/// In-memory relay implementing docs/protocol.md, for client tests. Its permission rules are checked against the shared
/// vectors (protocol/test-vectors.json), the same ones the TypeScript relay is tested with.
/// </summary>
internal sealed class FakeRelay
{
    internal sealed class Member
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string World { get; init; }
        public required string Token { get; set; }
        public DateTimeOffset JoinedUtc { get; init; }
        public FakeLink? Link { get; set; }
        public DateTimeOffset? DisconnectedUtc { get; set; }
        public bool Left { get; set; }
        public string Key => $"{Name}@{World}";
    }

    private static readonly HashSet<string> ClientOps =
    [
        Ops.SessionImport, Ops.SessionEnd, Ops.MapAdd, Ops.MapRemove, Ops.MapMove, Ops.MapStatus, Ops.MapLocation, Ops.QueueMode,
        Ops.QueueAdvance, Ops.StateSet, Ops.ParticipantAdd, Ops.ParticipantRemove, Ops.ParticipantMove, Ops.HostTransfer, Ops.MemberLeave, Ops.LostKittyIncident,
        Ops.DecisionOpen, Ops.VoteCast, Ops.DecisionClose, Ops.DecisionCancel, Ops.DecisionOutcome,
        Ops.LootAdd, Ops.LootUpdate, Ops.ExpenseAdd, Ops.ExpenseUpdate,
    ];

    private readonly List<JsonObject> log = [];
    private readonly HashSet<string> seenCommands = [];
    private int nextMember = 1;

    private readonly TimeProvider clock;

    public FakeRelay(TimeProvider clock) => this.clock = clock;

    public DateTimeOffset Now => clock.GetUtcNow();
    public Guid SessionId { get; } = Guid.NewGuid();
    public List<Member> Members { get; } = [];
    public string? HostId { get; set; }
    public Dictionary<string, string> MapOwners { get; } = [];
    public List<string> ManualPlayers { get; } = [];
    public bool Imported { get; set; }
    public bool Ended { get; set; }
    /// <summary>Like the relay's MAX_WELCOME_EVENTS, but counted in events.</summary>
    public int WelcomeEvents { get; set; } = int.MaxValue;
    /// <summary>On: 20 commands per 10 s and connection, like the real relay.</summary>
    public bool RateLimit { get; set; }
    public long Seq => log.Count;
    public IReadOnlyList<JsonObject> Log => log;

    private IEnumerable<Member> Active => Members.Where(m => !m.Left);

    // ---- Permission rules (vectors: permissions) ------------------------------------------------------------------

    /// <summary>Null if the relay accepts the command, else the error code.</summary>
    public string? Check(string actor, string op, JsonObject args)
    {
        var member = Active.FirstOrDefault(m => m.Id == actor);
        if (member is null) return "forbidden";
        if (!ClientOps.Contains(op)) return op is Ops.MemberJoin or Ops.HostChange ? "forbidden" : "invalid";
        var host = actor == HostId;
        if (Ended && op != Ops.MemberLeave) return "invalid";
        if (!Imported && op is not (Ops.SessionImport or Ops.MemberLeave)) return "invalid";

        switch (op)
        {
            case Ops.SessionImport:
                return !host ? "forbidden" : Imported || args["snapshot"] is not JsonObject ? "invalid" : null;
            case Ops.MapAdd:
            {
                if (args["id"]?.GetValue<string>() is not { } id || !Guid.TryParse(id, out _) || args["owner"]?.GetValue<string>() is not { } owner)
                    return "invalid";
                if (MapOwners.ContainsKey(id.ToLowerInvariant())) return "invalid";
                return owner != member.Name && !host ? "forbidden" : null;
            }
            case Ops.MapRemove or Ops.MapStatus or Ops.MapLocation:
            {
                var id = args["id"]?.GetValue<string>()?.ToLowerInvariant();
                if (id is null || !MapOwners.TryGetValue(id, out var owner)) return "invalid";
                return owner != member.Name && !host ? "forbidden" : null;
            }
            case Ops.MapMove or Ops.QueueMode or Ops.QueueAdvance or Ops.StateSet or Ops.ParticipantMove or Ops.SessionEnd:
                return host ? null : "forbidden";
            case Ops.ParticipantAdd:
            {
                if (!host) return "forbidden";
                var key = $"{args["name"]?.GetValue<string>().Trim()}@{args["world"]?.GetValue<string>().Trim()}";
                if (key.StartsWith('@') || ManualPlayers.Contains(key) || Active.Any(m => m.Key == key)) return "invalid";
                return Active.Count() + ManualPlayers.Count >= 8 ? "full" : null;
            }
            case Ops.ParticipantRemove:
                return !host ? "forbidden" : ManualPlayers.Contains(args["key"]?.GetValue<string>() ?? "") ? null : "invalid";
            case Ops.MemberLeave:
                return args["memberId"]?.GetValue<string>() == actor ? null : "forbidden";
            case Ops.HostTransfer:
                return !host ? "forbidden" : Active.Any(m => m.Id == args["memberId"]?.GetValue<string>()) ? null : "invalid";
            case Ops.DecisionOpen or Ops.DecisionClose or Ops.DecisionCancel or Ops.DecisionOutcome:
                // Simplified: host only (shapes are checked by relay/test and the shared vectors).
                return host ? null : "forbidden";
            case Ops.VoteCast:
                return args["choice"]?.GetValue<int>() is >= 0 and < 6 ? null : "invalid";
            case Ops.LootAdd or Ops.ExpenseAdd:
                // Simplified: the player is the sender unless the host sends it (shapes: relay/test and the vectors).
                return args["player"]?.GetValue<string>() == member.Key || host ? null : "forbidden";
            case Ops.LootUpdate or Ops.ExpenseUpdate:
                return args["id"] is not null ? null : "invalid";
            case Ops.LostKittyIncident:
                return !host ? "forbidden"
                    : args["kind"]?.GetValue<string>() is "WrongZone" or "WrongInstance" or "Reunion" && args["revision"]?.GetValue<int>() >= 0 ? null : "invalid";
        }
        return "invalid";
    }

    // ---- Connections ----------------------------------------------------------------------------------------------

    public FakeLink Connect(SimClient client)
    {
        var link = new FakeLink(this, client);
        client.Session.Outgoing = frame => link.ToRelay(frame);
        client.Session.OnConnected();
        return link;
    }

    internal void OnFrame(FakeLink link, string text)
    {
        if (!link.Open) return;
        if (text == "ping")
        {
            link.Send("pong");
            return;
        }
        var o = (JsonObject)JsonNode.Parse(text)!;
        switch (o["type"]!.GetValue<string>())
        {
            case "hello": Hello(link, o); break;
            case "resync":
                var after = o["lastSeq"]!.GetValue<long>();
                foreach (var e in log.Where(e => e["seq"]!.GetValue<long>() > after)) link.Send(e.ToJsonString());
                break;
            case "command": Command(link, o); break;
            case "status":
            {
                // Simplified: no cleaning or rate limit (relay/test covers those).
                var frame = new JsonObject { ["type"] = "status", ["memberId"] = link.MemberId, ["status"] = o["status"]!.DeepClone(), ["utc"] = Now.ToString("O") }.ToJsonString();
                foreach (var m in Active.ToList()) if (m.Link is { Open: true } l && l != link) l.Send(frame);
                break;
            }
            case "nudge":
            {
                var to = o["to"]?.GetValue<string>();
                if (link.MemberId != HostId) { link.Send(Error(null, "forbidden", "Only the host can send reminders")); break; }
                if (Active.FirstOrDefault(m => m.Id == to)?.Link is { Open: true } target)
                    target.Send(new JsonObject { ["type"] = "nudge", ["from"] = link.MemberId, ["utc"] = Now.ToString("O") }.ToJsonString());
                break;
            }
        }
    }

    private void Hello(FakeLink link, JsonObject o)
    {
        var name = o["name"]!.GetValue<string>();
        var world = o["world"]!.GetValue<string>();
        var token = o["token"]?.GetValue<string>();
        var lastSeq = o["lastSeq"]?.GetValue<long>() ?? 0;
        var newEvents = new List<JsonObject>();

        var member = token is null ? null : Active.FirstOrDefault(m => m.Token == token);
        var known = member is not null;
        if (member is null && Active.FirstOrDefault(m => m.Key == $"{name}@{world}") is { } same)
        {
            if (same.Link is { Open: true })
            {
                link.Send(Error(null, "taken", "Already connected"));
                return;
            }
            member = same;
            member.Token = Guid.NewGuid().ToString("N");
        }
        if (member is null)
        {
            if (Active.Count() + ManualPlayers.Count >= 8 && !ManualPlayers.Contains($"{name}@{world}"))
            {
                link.Send(Error(null, "full", "Session is full"));
                return;
            }
            member = new Member { Id = $"m{nextMember++}", Name = name, World = world, Token = Guid.NewGuid().ToString("N"), JoinedUtc = Now };
            Members.Add(member);
            ManualPlayers.Remove(member.Key);
            newEvents.Add(Append(null, "relay", Ops.MemberJoin, new JsonObject { ["memberId"] = member.Id, ["name"] = name, ["world"] = world }));
            if (HostId is null)
            {
                HostId = member.Id;
                newEvents.Add(Append(null, "relay", Ops.HostChange, new JsonObject { ["memberId"] = member.Id }));
            }
        }
        if (member.Link is { Open: true } old && old != link) old.Close();
        member.Link = link;
        member.DisconnectedUtc = null;
        link.MemberId = member.Id;

        var reset = !known || lastSeq <= 0 || lastSeq > Seq;
        var missed = log.Where(e => reset || e["seq"]!.GetValue<long>() > lastSeq).ToList();
        var events = new JsonArray(missed.Take(WelcomeEvents).Select(e => (JsonNode)e.DeepClone()).ToArray());
        link.Send(new JsonObject
        {
            ["type"] = "welcome",
            ["memberId"] = member.Id,
            ["token"] = member.Token,
            ["hostId"] = HostId,
            ["session"] = new JsonObject { ["sessionId"] = SessionId.ToString(), ["name"] = "Map night", ["createdUtc"] = "2026-12-06T19:00:00.000Z" },
            ["members"] = MembersJson(),
            ["reset"] = reset,
            ["events"] = events,
        }.ToJsonString());
        foreach (var e in missed.Skip(WelcomeEvents)) link.Send(e.ToJsonString());
        foreach (var e in newEvents) Broadcast(e, except: link);
        Presence();
    }

    private void Command(FakeLink link, JsonObject o)
    {
        if (link.MemberId is not { } actor) return;
        var commandId = o["commandId"]!.GetValue<string>();
        if (seenCommands.Contains(commandId)) return; // duplicate: already handled
        if (RateLimit)
        {
            link.CommandTimes.RemoveAll(t => Now - t >= TimeSpan.FromSeconds(10));
            if (link.CommandTimes.Count >= 20)
            {
                link.Send(Error(commandId, "rate_limited", "Too many commands; slow down"));
                return;
            }
            link.CommandTimes.Add(Now);
        }
        seenCommands.Add(commandId);
        var op = o["op"]!.GetValue<string>();
        var args = o["args"] as JsonObject ?? [];
        if (Check(actor, op, args) is { } code)
        {
            link.Send(Error(commandId, code, $"{op} refused: {code}"));
            return;
        }
        Accept(commandId, actor, op, args);
    }

    private void Accept(string commandId, string actor, string op, JsonObject args)
    {
        switch (op)
        {
            case Ops.SessionImport:
                Imported = true;
                var snapshot = (JsonObject)args["snapshot"]!;
                foreach (var e in (snapshot["queue"] as JsonArray ?? []).OfType<JsonObject>())
                    MapOwners[e["id"]!.GetValue<string>().ToLowerInvariant()] = e["owner"]!.GetValue<string>();
                foreach (var p in (snapshot["participants"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var key = $"{p["name"]}@{p["world"]}";
                    if (!Active.Any(m => m.Key == key) && !ManualPlayers.Contains(key)) ManualPlayers.Add(key);
                }
                break;
            case Ops.MapAdd:
                MapOwners[args["id"]!.GetValue<string>().ToLowerInvariant()] = args["owner"]!.GetValue<string>();
                break;
            case Ops.ParticipantAdd:
                ManualPlayers.Add($"{args["name"]!.GetValue<string>().Trim()}@{args["world"]?.GetValue<string>().Trim()}");
                break;
            case Ops.SessionEnd:
                Ended = true;
                break;
            case Ops.ParticipantRemove:
                ManualPlayers.Remove(args["key"]!.GetValue<string>());
                break;
            case Ops.HostTransfer:
                HostId = args["memberId"]!.GetValue<string>();
                Broadcast(Append(commandId, actor, Ops.HostChange, args.DeepClone().AsObject()));
                Presence();
                return;
        }
        Broadcast(Append(commandId, actor, op, args.DeepClone().AsObject()));
        if (op == Ops.MemberLeave)
        {
            var m = Members.First(x => x.Id == actor);
            m.Left = true;
            m.Link?.Close();
            if (HostId == actor) PickHost(requireConnected: false);
            Presence();
        }
    }

    internal void OnClosed(FakeLink link)
    {
        var m = Members.FirstOrDefault(x => x.Link == link);
        if (m is null) return;
        m.Link = null;
        m.DisconnectedUtc = Now;
        Presence();
    }

    /// <summary>Host migration: the host has been gone 60 s and someone else is connected.</summary>
    public void Tick()
    {
        var now = Now;
        var host = Active.FirstOrDefault(m => m.Id == HostId);
        if (host is { Link: null, DisconnectedUtc: { } since } && now - since >= TimeSpan.FromSeconds(60)) PickHost(requireConnected: true);
    }

    private void PickHost(bool requireConnected)
    {
        var next = Active.Where(m => m.Id != HostId && (!requireConnected || m.Link is { Open: true })).OrderBy(m => m.JoinedUtc).ThenBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
        if (next is null) return;
        HostId = next.Id;
        Broadcast(Append(null, "relay", Ops.HostChange, new JsonObject { ["memberId"] = next.Id }));
        Presence();
    }

    private JsonObject Append(string? commandId, string actor, string op, JsonObject args)
    {
        var e = new ProtocolEvent(log.Count + 1, commandId, actor, op, args, Now).ToJson();
        log.Add(e);
        return e;
    }

    private void Broadcast(JsonObject e, FakeLink? except = null)
    {
        var text = e.ToJsonString();
        foreach (var m in Active.ToList())
            if (m.Link is { Open: true } l && l != except) l.Send(text);
    }

    private void Presence()
    {
        var text = new JsonObject { ["type"] = "presence", ["hostId"] = HostId, ["members"] = MembersJson() }.ToJsonString();
        foreach (var m in Active.ToList()) m.Link?.Send(text);
    }

    private JsonArray MembersJson() => new(Active.Select(m => (JsonNode)new JsonObject
    {
        ["memberId"] = m.Id, ["name"] = m.Name, ["world"] = m.World, ["connected"] = m.Link is { Open: true }, ["joinedUtc"] = m.JoinedUtc.ToString("O"),
    }).ToArray());

    private static string Error(string? commandId, string code, string message) =>
        new JsonObject { ["type"] = "error", ["commandId"] = commandId, ["code"] = code, ["message"] = message }.ToJsonString();
}

/// <summary>One simulated WebSocket. Frames to the client wait in <see cref="Inbox"/> until the test delivers them.</summary>
internal sealed class FakeLink(FakeRelay relay, SimClient client)
{
    public bool Open { get; private set; } = true;
    public string? MemberId { get; set; }
    public List<string> Inbox { get; } = [];
    public List<DateTimeOffset> CommandTimes { get; } = [];

    public void ToRelay(string frame)
    {
        if (!Open) return;
        if (client.HoldOutgoing) client.Held.Add(frame);
        else relay.OnFrame(this, frame);
    }

    public void Send(string frame)
    {
        if (Open) Inbox.Add(frame);
    }

    /// <summary>Connection lost: undelivered frames are gone.</summary>
    public void Close()
    {
        if (!Open) return;
        Open = false;
        Inbox.Clear();
        relay.OnClosed(this);
        client.Session.OnDisconnected("link closed");
    }
}
