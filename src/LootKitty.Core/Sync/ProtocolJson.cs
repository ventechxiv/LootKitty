using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LootKitty.Core.Sync;

/// <summary>JSON settings of the sync protocol (docs/protocol.md): camelCase names, enums as their C# names.</summary>
public static class ProtocolJson
{
    public const int Version = 1;

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);

    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);

    public static string Write(JsonObject o) => o.ToJsonString(Options);
}

/// <summary>An event as stored and broadcast by the relay.</summary>
public sealed record ProtocolEvent(long Seq, string? CommandId, string Actor, string Op, JsonObject Args, DateTimeOffset Utc)
{
    public static ProtocolEvent Parse(JsonObject o) => new(
        o["seq"]!.GetValue<long>(),
        o["commandId"]?.GetValue<string>(),
        o["actor"]?.GetValue<string>() ?? "relay",
        o["op"]!.GetValue<string>(),
        o["args"] as JsonObject ?? [],
        DateTimeOffset.Parse(o["utc"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));

    public JsonObject ToJson() => new()
    {
        ["type"] = "event",
        ["seq"] = Seq,
        ["commandId"] = CommandId,
        ["actor"] = Actor,
        ["op"] = Op,
        ["args"] = Args.DeepClone(),
        ["utc"] = Utc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>Operation names (docs/protocol.md, "Operations").</summary>
public static class Ops
{
    public const string SessionImport = "session.import";
    public const string SessionEnd = "session.end";
    public const string MapAdd = "map.add";
    public const string MapRemove = "map.remove";
    public const string MapMove = "map.move";
    public const string MapStatus = "map.status";
    public const string MapLocation = "map.location";
    public const string QueueMode = "queue.mode";
    public const string QueueAdvance = "queue.advance";
    public const string StateSet = "state.set";
    public const string ParticipantAdd = "participant.add";
    public const string ParticipantRemove = "participant.remove";
    public const string ParticipantMove = "participant.move";
    public const string HostTransfer = "host.transfer";
    public const string MemberJoin = "member.join";
    public const string MemberLeave = "member.leave";
    public const string HostChange = "host.change";
    public const string LostKittyIncident = "lostkitty.incident";
    public const string DecisionOpen = "decision.open";
    public const string VoteCast = "vote.cast";
    public const string DecisionClose = "decision.close";
    public const string DecisionCancel = "decision.cancel";
    public const string DecisionOutcome = "decision.outcome";
    public const string LootAdd = "loot.add";
    public const string LootUpdate = "loot.update";
    public const string ExpenseAdd = "expense.add";
    public const string ExpenseUpdate = "expense.update";
}
