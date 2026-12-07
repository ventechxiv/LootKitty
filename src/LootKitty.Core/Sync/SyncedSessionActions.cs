using System.Text.Json.Nodes;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Sync;

/// <summary>
/// Session actions in a multiplayer session: sent to the relay, applied when the event comes back. Checks the relay would
/// refuse anyway (host only, owner only) are made here too, so the player gets the reason at once.
/// </summary>
public sealed class SyncedSessionActions(SyncSession sync) : ISessionActions
{
    public bool IsShared => true;
    public bool CanHost => sync.IsHost;

    private string MyName => sync.Data.Participants.FirstOrDefault(p => p.MemberId == sync.MemberId)?.Name ?? "";

    private OperationResult HostOnly(string op, JsonObject args, string what) =>
        sync.IsHost ? sync.Send(op, args) : OperationResult.Fail($"Only the host can {what}.");

    private OperationResult OwnerOrHost(Guid id, string op, JsonObject args)
    {
        var entry = sync.Data.Queue.FirstOrDefault(e => e.Id == id);
        if (entry is null) return OperationResult.Fail("No such map");
        if (!sync.IsHost && entry.Owner != MyName) return OperationResult.Fail("Only the map's owner or the host can change it.");
        return sync.Send(op, args);
    }

    public OperationResult AddMap(Guid id, string owner, uint rankId, string mapType, TreasureLocation? location)
    {
        if (!sync.IsHost && owner != MyName) return OperationResult.Fail("Only the host can add maps for other players.");
        return sync.Send(Ops.MapAdd, new JsonObject
        {
            ["id"] = id.ToString(), ["owner"] = owner, ["rankId"] = rankId, ["mapType"] = mapType,
            ["location"] = ProtocolJson.ToNode(location),
        });
    }

    public OperationResult RemoveMap(Guid id) => OwnerOrHost(id, Ops.MapRemove, new JsonObject { ["id"] = id.ToString() });

    public OperationResult MoveMap(Guid id, int toIndex) =>
        HostOnly(Ops.MapMove, new JsonObject { ["id"] = id.ToString(), ["toIndex"] = toIndex }, "reorder the queue");

    public OperationResult SetMapStatus(Guid id, MapStatus status) =>
        OwnerOrHost(id, Ops.MapStatus, new JsonObject { ["id"] = id.ToString(), ["status"] = status.ToString() });

    public OperationResult SetLocation(Guid id, TreasureLocation location)
    {
        if (sync.Data.Queue.FirstOrDefault(e => e.Id == id) is { } e && e.Location == location) return OperationResult.Success();
        return OwnerOrHost(id, Ops.MapLocation, new JsonObject { ["id"] = id.ToString(), ["location"] = ProtocolJson.ToNode(location) });
    }

    public OperationResult SetMode(QueueMode mode) =>
        HostOnly(Ops.QueueMode, new JsonObject { ["mode"] = mode.ToString() }, "change the queue mode");

    public OperationResult Advance(bool hostOverride = false) =>
        HostOnly(Ops.QueueAdvance, new JsonObject { ["hostOverride"] = hostOverride }, "move the party to the next map");

    public OperationResult SetState(SessionState to, bool force, string reason) =>
        HostOnly(Ops.StateSet, new JsonObject { ["to"] = to.ToString(), ["force"] = force, ["reason"] = reason }, "change the session state");

    public OperationResult AddParticipant(string name, string world) =>
        HostOnly(Ops.ParticipantAdd, new JsonObject { ["name"] = name.Trim(), ["world"] = world.Trim() }, "add players");

    public OperationResult RemoveParticipant(string key) =>
        HostOnly(Ops.ParticipantRemove, new JsonObject { ["key"] = key }, "remove players");

    public OperationResult MoveParticipant(int from, int to) =>
        HostOnly(Ops.ParticipantMove, new JsonObject { ["from"] = from, ["to"] = to }, "change the party order");

    public OperationResult TransferHost(string memberId) =>
        HostOnly(Ops.HostTransfer, new JsonObject { ["memberId"] = memberId }, "hand over hosting");

    public OperationResult RecordLostKittyIncident(LostKitty.LostKittyIncident i) => !sync.IsHost
        ? OperationResult.Fail("Only the host records Lost Kitty statistics.")
        : sync.Send(Ops.LostKittyIncident, new JsonObject
        {
            ["key"] = i.MemberKey, ["name"] = i.Name, ["kind"] = i.Kind.ToString(), ["revision"] = i.DestinationRevision,
            ["delaySeconds"] = Math.Round(i.Delay.TotalSeconds),
        });

    public OperationResult OpenDecision(Guid id, int floor, IReadOnlyList<string> choices, Dungeon.VotingMode mode, int seconds) =>
        HostOnly(Ops.DecisionOpen, new JsonObject
        {
            ["id"] = id.ToString(), ["floor"] = floor, ["choices"] = new JsonArray(choices.Select(c => (JsonNode)c).ToArray()),
            ["mode"] = mode.ToString(), ["seconds"] = seconds,
        }, "start a door vote");

    public OperationResult CastVote(Guid id, int choice) =>
        sync.Send(Ops.VoteCast, new JsonObject { ["id"] = id.ToString(), ["choice"] = choice });

    public OperationResult CloseDecision(Guid id) => HostOnly(Ops.DecisionClose, new JsonObject { ["id"] = id.ToString() }, "close the vote");

    public OperationResult CancelDecision(Guid id) => HostOnly(Ops.DecisionCancel, new JsonObject { ["id"] = id.ToString() }, "cancel the vote");

    public OperationResult RecordOutcome(Guid id, int? actualChoice, Dungeon.DecisionResult result, string? selectorKey, bool finalChamber) =>
        HostOnly(Ops.DecisionOutcome, new JsonObject
        {
            ["id"] = id.ToString(), ["actualChoice"] = actualChoice, ["result"] = result.ToString(), ["selector"] = selectorKey, ["finalChamber"] = finalChamber,
        }, "record what happened at the door");

    // ---- Loot and costs ------------------------------------------------------------------------------------------

    private string MyKey => sync.Data.Participants.FirstOrDefault(p => p.MemberId == sync.MemberId)?.Key ?? "";
    private readonly HashSet<Guid> published = [];

    private OperationResult MayRecordFor(string playerKey, string what) =>
        playerKey == MyKey || sync.IsHost ? OperationResult.Success() : OperationResult.Fail($"Only the player or the host can {what}.");

    public static JsonObject LootArgs(Economy.LootRecord r) => new()
    {
        ["id"] = r.Id.ToString(), ["player"] = r.PlayerKey, ["mapId"] = r.MapId?.ToString(), ["itemId"] = r.ItemId, ["name"] = r.ItemName,
        ["quantity"] = r.Quantity, ["hq"] = r.Hq, ["trade"] = r.Trade.ToString(), ["inDungeon"] = r.InDungeon, ["soldFor"] = r.SoldFor,
        ["source"] = r.Source.ToString(), ["removed"] = r.Removed, ["utc"] = r.Utc == default ? null : r.Utc.ToString("O"),
    };

    public static JsonObject ExpenseArgs(Economy.ExpenseRecord r) => new()
    {
        ["id"] = r.Id.ToString(), ["player"] = r.PlayerKey, ["mapId"] = r.MapId?.ToString(), ["kind"] = r.Kind.ToString(), ["amount"] = r.Amount,
        ["note"] = r.Note, ["source"] = r.Source.ToString(), ["removed"] = r.Removed, ["utc"] = r.Utc == default ? null : r.Utc.ToString("O"),
    };

    public OperationResult RecordLoot(Economy.LootRecord record, bool share)
    {
        if (!share) return sync.Engine.AddLoot(record, MyKey, privateRecord: true);
        var may = MayRecordFor(record.PlayerKey, "record their loot");
        return may.Ok ? sync.Send(Ops.LootAdd, LootArgs(record)) : may;
    }

    public OperationResult CorrectLoot(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId)
    {
        if (sync.Data.PrivateLoot.Any(x => x.Id == id) && sync.Data.Loot.All(x => x.Id != id))
            return sync.Engine.CorrectLoot(id, quantity, soldFor, removed, mapId, MyKey);
        if (sync.Data.Loot.FirstOrDefault(x => x.Id == id) is not { } r) return OperationResult.Fail("No such loot record");
        var may = MayRecordFor(r.PlayerKey, "correct their loot");
        return may.Ok
            ? sync.Send(Ops.LootUpdate, new JsonObject { ["id"] = id.ToString(), ["quantity"] = quantity, ["soldFor"] = soldFor, ["removed"] = removed, ["mapId"] = mapId?.ToString() })
            : may;
    }

    public OperationResult RecordExpense(Economy.ExpenseRecord record, bool share)
    {
        if (!share) return sync.Engine.AddExpense(record, MyKey, privateRecord: true);
        var may = MayRecordFor(record.PlayerKey, "record their costs");
        return may.Ok ? sync.Send(Ops.ExpenseAdd, ExpenseArgs(record)) : may;
    }

    public OperationResult CorrectExpense(Guid id, long amount, string note, bool removed)
    {
        if (sync.Data.PrivateExpenses.Any(x => x.Id == id) && sync.Data.Expenses.All(x => x.Id != id))
            return sync.Engine.CorrectExpense(id, amount, note, removed, MyKey);
        if (sync.Data.Expenses.FirstOrDefault(x => x.Id == id) is not { } r) return OperationResult.Fail("No such cost record");
        var may = MayRecordFor(r.PlayerKey, "correct their costs");
        return may.Ok
            ? sync.Send(Ops.ExpenseUpdate, new JsonObject { ["id"] = id.ToString(), ["amount"] = amount, ["note"] = note, ["removed"] = removed })
            : may;
    }

    /// <summary>
    /// "Share my loot" turned on (or a local session became multiplayer): sends one record kept on this PC to the session.
    /// Call it now and then, not in a loop: the relay allows 20 commands per 10 s. The private copy goes when the shared one arrives.
    /// </summary>
    /// <returns>True if something was sent.</returns>
    public bool PublishOnePrivate()
    {
        if (sync.Status != SyncStatus.Online || !sync.Data.Imported) return false;
        bool Mine(string key) => key == MyKey || sync.IsHost;
        if (sync.Data.PrivateLoot.FirstOrDefault(r => Mine(r.PlayerKey) && !published.Contains(r.Id) && sync.Data.Participants.Any(p => p.Key == r.PlayerKey)) is { } loot)
        {
            published.Add(loot.Id);
            return sync.Send(Ops.LootAdd, LootArgs(loot)).Ok;
        }
        if (sync.Data.PrivateExpenses.FirstOrDefault(r => Mine(r.PlayerKey) && !published.Contains(r.Id) && sync.Data.Participants.Any(p => p.Key == r.PlayerKey)) is { } cost)
        {
            published.Add(cost.Id);
            return sync.Send(Ops.ExpenseAdd, ExpenseArgs(cost)).Ok;
        }
        return false;
    }

    /// <summary>Host: ends the session for everyone. Others: leave it (it goes on without them).</summary>
    public OperationResult End() => sync.IsHost
        ? sync.Send(Ops.SessionEnd, [])
        : sync.Send(Ops.MemberLeave, new JsonObject { ["memberId"] = sync.MemberId });
}
