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
        var entry = (sync.Data.Queue.FirstOrDefault(e => e.Id == id) ?? sync.Expected().Data.Queue.FirstOrDefault(e => e.Id == id)); // maybe added while offline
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
        string.IsNullOrWhiteSpace(name) ? OperationResult.Fail("Name required")
        : sync.Data.Participants.Any(p => p.Key == $"{name.Trim()}@{world.Trim()}") ? OperationResult.Fail("Already in the session")
        : HostOnly(Ops.ParticipantAdd, new JsonObject { ["name"] = name.Trim(), ["world"] = world.Trim() }, "add players");

    public OperationResult RemoveParticipant(string key) =>
        HostOnly(Ops.ParticipantRemove, new JsonObject { ["key"] = key }, "remove players");

    public OperationResult MoveParticipant(int from, int to) =>
        HostOnly(Ops.ParticipantMove, new JsonObject { ["from"] = from, ["to"] = to }, "change the party order");

    public OperationResult TransferHost(string memberId) =>
        HostOnly(Ops.HostTransfer, new JsonObject { ["memberId"] = memberId }, "hand over hosting");

    public OperationResult RecordLostKittyIncident(LostKitty.LostKittyIncident i) => !sync.IsHost
        ? OperationResult.Fail("Only the host records Lost Kitty statistics.")
        // After a plugin reload the same wrong turn is noticed again: it counts once.
        : sync.Data.LostKittyIncidents.Any(x => x.Key == i.MemberKey && x.Revision == i.DestinationRevision && x.Kind == i.Kind)
        ? OperationResult.Fail("Already recorded")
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
        // The private copy stays until the shared one arrives, so it is never only on its way.
        if (may.Ok) may = sync.Engine.AddLoot(record, MyKey, privateRecord: true);
        return may.Ok ? sync.Send(Ops.LootAdd, LootArgs(record)) : may;
    }

    public OperationResult CorrectLoot(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId)
    {
        if (sync.Data.PrivateLoot.Any(x => x.Id == id) && sync.Data.Loot.All(x => x.Id != id))
        {
            var r = sync.Engine.CorrectLoot(id, quantity, soldFor, removed, mapId, MyKey);
            // Being shared right now as it was: the correction has to follow it.
            return r.Ok && sync.IsPending(Ops.LootAdd, id) ? sync.Send(Ops.LootUpdate, LootUpdate(id, quantity, soldFor, removed, mapId)) : r;
        }
        if (sync.Data.Loot.FirstOrDefault(x => x.Id == id) is not { } loot) return OperationResult.Fail("No such loot record");
        var may = MayRecordFor(loot.PlayerKey, "correct their loot");
        return may.Ok
            ? sync.Send(Ops.LootUpdate, LootUpdate(id, quantity, soldFor, removed, mapId))
            : may;
    }

    internal static JsonObject LootUpdate(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId) =>
        new() { ["id"] = id.ToString(), ["quantity"] = quantity, ["soldFor"] = soldFor, ["removed"] = removed, ["mapId"] = mapId?.ToString() };

    internal static JsonObject ExpenseUpdate(Guid id, long amount, string note, bool removed) =>
        new() { ["id"] = id.ToString(), ["amount"] = amount, ["note"] = note, ["removed"] = removed };

    public OperationResult RecordExpense(Economy.ExpenseRecord record, bool share)
    {
        if (!share) return sync.Engine.AddExpense(record, MyKey, privateRecord: true);
        var may = MayRecordFor(record.PlayerKey, "record their costs");
        if (may.Ok) may = sync.Engine.AddExpense(record, MyKey, privateRecord: true);
        return may.Ok ? sync.Send(Ops.ExpenseAdd, ExpenseArgs(record)) : may;
    }

    public OperationResult CorrectExpense(Guid id, long amount, string note, bool removed)
    {
        if (sync.Data.PrivateExpenses.Any(x => x.Id == id) && sync.Data.Expenses.All(x => x.Id != id))
        {
            var r = sync.Engine.CorrectExpense(id, amount, note, removed, MyKey);
            return r.Ok && sync.IsPending(Ops.ExpenseAdd, id) ? sync.Send(Ops.ExpenseUpdate, ExpenseUpdate(id, amount, note, removed)) : r;
        }
        if (sync.Data.Expenses.FirstOrDefault(x => x.Id == id) is not { } cost) return OperationResult.Fail("No such cost record");
        var may = MayRecordFor(cost.PlayerKey, "correct their costs");
        return may.Ok
            ? sync.Send(Ops.ExpenseUpdate, ExpenseUpdate(id, amount, note, removed))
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
        var underway = sync.PendingIds(Ops.LootAdd);
        underway.UnionWith(sync.PendingIds(Ops.ExpenseAdd));
        bool Due(Guid id, string key) => (key == MyKey || sync.IsHost) && !underway.Contains(id) && !sync.IsAnswered(id) && sync.Data.Participants.Any(p => p.Key == key);
        if (sync.Data.PrivateLoot.FirstOrDefault(r => Due(r.Id, r.PlayerKey)) is { } loot) return sync.Send(Ops.LootAdd, LootArgs(loot)).Ok;
        if (sync.Data.PrivateExpenses.FirstOrDefault(r => Due(r.Id, r.PlayerKey)) is { } cost) return sync.Send(Ops.ExpenseAdd, ExpenseArgs(cost)).Ok;
        return false;
    }

    /// <summary>Host: ends the session for everyone. Others: leave it (it goes on without them).</summary>
    public OperationResult End() => sync.IsHost
        ? sync.Send(Ops.SessionEnd, [])
        : sync.Send(Ops.MemberLeave, new JsonObject { ["memberId"] = sync.MemberId });
}
