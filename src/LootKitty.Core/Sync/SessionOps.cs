using System.Text.Json;
using System.Text.Json.Nodes;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Sync;

/// <summary>
/// Applies relay events to a session. Deterministic: the same events in the same order give the same session on every
/// client (time comes from the event, ids from the command). The relay already checked permissions; what is checked here
/// (e.g. allowed state changes) is checked identically everywhere, so a rejected event is rejected by every client.
/// </summary>
public static class SessionOps
{
    public static OperationResult Apply(SessionEngine engine, SyncClock clock, ProtocolEvent e, string? myMemberId)
    {
        clock.Override = e.Utc;
        try
        {
            return ApplyCore(engine, e, ActorKey(engine.Data, e.Actor));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NullReferenceException or ArgumentException)
        {
            return OperationResult.Fail($"Malformed {e.Op}: {ex.Message}");
        }
        finally
        {
            clock.Override = null;
            foreach (var p in engine.Data.Participants) p.IsLocalPlayer = myMemberId is not null && p.MemberId == myMemberId;
        }
    }

    /// <summary>"Name@World" of a member for the session log, falling back to the raw id.</summary>
    public static string ActorKey(SessionData d, string actor) =>
        d.Participants.FirstOrDefault(p => p.MemberId == actor)?.Key ?? actor;

    private static OperationResult ApplyCore(SessionEngine engine, ProtocolEvent e, string actor)
    {
        var a = e.Args;
        switch (e.Op)
        {
            case Ops.MemberJoin:
                return engine.UpsertMember(Str(a, "memberId"), Str(a, "name"), Str(a, "world"), actor);
            case Ops.MemberLeave:
                return engine.RemoveMember(Str(a, "memberId"), actor);
            case Ops.HostChange:
                return engine.SetHost(Str(a, "memberId"), actor);
            case Ops.SessionImport:
                var snapshot = ProtocolJson.FromNode<SessionSnapshot>(a["snapshot"]) ?? throw new FormatException("snapshot missing");
                return engine.Import(snapshot, actor);
            case Ops.SessionEnd:
                return engine.End(actor);
            case Ops.MapAdd:
            {
                var id = Id(a, "id");
                if (engine.Data.Queue.Any(q => q.Id == id)) return OperationResult.Fail("Map already queued");
                engine.AddMap(Str(a, "owner"), a["rankId"]!.GetValue<uint>(), Str(a, "mapType"),
                    ProtocolJson.FromNode<TreasureLocation>(a["location"]), actor, id);
                return OperationResult.Success();
            }
            case Ops.MapRemove:
                return engine.RemoveMap(Id(a, "id"), actor);
            case Ops.MapMove:
            {
                var from = engine.Data.Queue.FindIndex(q => q.Id == Id(a, "id"));
                return from < 0 ? OperationResult.Fail("No such map") : engine.MoveMap(from, a["toIndex"]!.GetValue<int>(), actor);
            }
            case Ops.MapStatus:
                return engine.SetMapStatus(Id(a, "id"), Enum<MapStatus>(a, "status"), actor);
            case Ops.MapLocation:
                var loc = ProtocolJson.FromNode<TreasureLocation>(a["location"]) ?? throw new FormatException("location missing");
                return engine.SetLocation(Id(a, "id"), loc, actor);
            case Ops.QueueMode:
                return engine.SetMode(Enum<QueueMode>(a, "mode"), actor);
            case Ops.QueueAdvance:
                return engine.Advance(actor, a["hostOverride"]?.GetValue<bool>() ?? false);
            case Ops.StateSet:
            {
                var to = Enum<SessionState>(a, "to");
                var reason = a["reason"]?.GetValue<string>() ?? "Set by host";
                return a["force"]?.GetValue<bool>() == true ? engine.ForceState(to, reason, actor) : engine.TransitionTo(to, reason, actor);
            }
            case Ops.ParticipantAdd:
                return engine.AddParticipant(Str(a, "name"), Str(a, "world"), hasPlugin: false, actor);
            case Ops.ParticipantRemove:
                return engine.RemoveParticipant(Str(a, "key"), actor);
            case Ops.ParticipantMove:
                return engine.MoveParticipant(a["from"]!.GetValue<int>(), a["to"]!.GetValue<int>(), actor);
            case Ops.LostKittyIncident:
                return engine.RecordLostKittyIncident(Str(a, "key"), Str(a, "name"), Enum<LostKitty.IncidentKind>(a, "kind"),
                    a["revision"]!.GetValue<int>(), a["delaySeconds"]!.GetValue<double>(), actor);
            case Ops.DecisionOpen:
                return engine.OpenDecision(Id(a, "id"), a["floor"]!.GetValue<int>(),
                    (a["choices"] as JsonArray ?? throw new FormatException("choices missing")).Select(c => c!.GetValue<string>()).ToList(),
                    Enum<Dungeon.VotingMode>(a, "mode"), a["seconds"]!.GetValue<int>(), actor);
            case Ops.VoteCast:
                return engine.CastVote(Id(a, "id"), a["choice"]!.GetValue<int>(), actor);
            case Ops.DecisionClose:
                return engine.CloseDecision(Id(a, "id"), actor);
            case Ops.DecisionCancel:
                return engine.CancelDecision(Id(a, "id"), actor);
            case Ops.DecisionOutcome:
                return engine.RecordOutcome(Id(a, "id"), a["actualChoice"]?.GetValue<int>(), Enum<Dungeon.DecisionResult>(a, "result"),
                    a["selector"]?.GetValue<string>(), a["finalChamber"]?.GetValue<bool>() ?? false, actor);
            case Ops.LootAdd:
                return engine.AddLoot(new Economy.LootRecord
                {
                    Id = Id(a, "id"), PlayerKey = Str(a, "player"), MapId = OptId(a, "mapId"), ItemId = a["itemId"]!.GetValue<uint>(),
                    ItemName = Str(a, "name"), Quantity = a["quantity"]!.GetValue<long>(), Hq = a["hq"]?.GetValue<bool>() ?? false,
                    Trade = Enum<Economy.ItemTrade>(a, "trade"), InDungeon = a["inDungeon"]?.GetValue<bool>() ?? false,
                    SoldFor = a["soldFor"]?.GetValue<long>(), Source = Enum<Economy.EconomySource>(a, "source"),
                    Removed = a["removed"]?.GetValue<bool>() ?? false, Utc = OptUtc(a),
                }, actor);
            case Ops.LootUpdate:
                return engine.CorrectLoot(Id(a, "id"), a["quantity"]!.GetValue<long>(), a["soldFor"]?.GetValue<long>(),
                    a["removed"]?.GetValue<bool>() ?? false, OptId(a, "mapId"), actor);
            case Ops.ExpenseAdd:
                return engine.AddExpense(new Economy.ExpenseRecord
                {
                    Id = Id(a, "id"), PlayerKey = Str(a, "player"), MapId = OptId(a, "mapId"), Kind = Enum<Economy.ExpenseKind>(a, "kind"),
                    Amount = a["amount"]!.GetValue<long>(), Note = a["note"]?.GetValue<string>() ?? "",
                    Source = Enum<Economy.EconomySource>(a, "source"), Removed = a["removed"]?.GetValue<bool>() ?? false, Utc = OptUtc(a),
                }, actor);
            case Ops.ExpenseUpdate:
                return engine.CorrectExpense(Id(a, "id"), a["amount"]!.GetValue<long>(), a["note"]?.GetValue<string>() ?? "",
                    a["removed"]?.GetValue<bool>() ?? false, actor);
            default:
                // A newer client's op: ignored, identically everywhere.
                return OperationResult.Fail($"Unknown operation {e.Op}");
        }
    }

    private static string Str(JsonObject a, string name) =>
        a[name]?.GetValue<string>() ?? throw new FormatException($"{name} missing");

    private static Guid Id(JsonObject a, string name) => Guid.Parse(Str(a, name));

    private static Guid? OptId(JsonObject a, string name) => a[name]?.GetValue<string>() is { } s ? Guid.Parse(s) : null;

    /// <summary>When the item was received (sent by the player, e.g. for a record published later); else the event's time.</summary>
    private static DateTimeOffset OptUtc(JsonObject a) =>
        a["utc"]?.GetValue<string>() is { } s
            ? DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind)
            : default;

    private static T Enum<T>(JsonObject a, string name) where T : struct, System.Enum =>
        System.Enum.TryParse<T>(Str(a, name), ignoreCase: false, out var v) && System.Enum.IsDefined(v)
            ? v
            : throw new FormatException($"{name}: unknown value");
}
