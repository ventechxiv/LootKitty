using LootKitty.Core.Queue;

namespace LootKitty.Core.Sessions;

/// <summary>
/// What a player can do to a session. In local mode the change happens at once (<see cref="LocalSessionActions"/>); in a
/// multiplayer session it is sent to the relay and happens when the event comes back (Sync.SyncedSessionActions), so
/// the UI and map detection never touch the engine directly.
/// </summary>
public interface ISessionActions
{
    /// <summary>True when changes are sent to a relay rather than applied at once.</summary>
    bool IsShared { get; }
    /// <summary>Host-only actions (queue order, mode, state, party) are allowed. Always true in local mode.</summary>
    bool CanHost { get; }

    OperationResult AddMap(Guid id, string owner, uint rankId, string mapType, TreasureLocation? location);
    OperationResult RemoveMap(Guid id);
    OperationResult MoveMap(Guid id, int toIndex);
    OperationResult SetMapStatus(Guid id, MapStatus status);
    OperationResult SetLocation(Guid id, TreasureLocation location);
    OperationResult SetMode(QueueMode mode);
    OperationResult Advance(bool hostOverride = false);
    OperationResult SetState(SessionState to, bool force, string reason);
    OperationResult AddParticipant(string name, string world);
    OperationResult RemoveParticipant(string key);
    OperationResult MoveParticipant(int from, int to);
    OperationResult End();
    /// <summary>Host only in a multiplayer session (one copy of the statistics); others get a quiet failure.</summary>
    OperationResult RecordLostKittyIncident(LostKitty.LostKittyIncident incident);

    // Door Democracy (host opens, closes, cancels and records; everyone votes).
    OperationResult OpenDecision(Guid id, int floor, IReadOnlyList<string> choices, Dungeon.VotingMode mode, int seconds);
    OperationResult CastVote(Guid id, int choice);
    OperationResult CloseDecision(Guid id);
    OperationResult CancelDecision(Guid id);
    OperationResult RecordOutcome(Guid id, int? actualChoice, Dungeon.DecisionResult result, string? selectorKey, bool finalChamber);

    // Loot and costs (the player, or the host for anyone). share=false in a multiplayer session: kept on this PC only.
    OperationResult RecordLoot(Economy.LootRecord record, bool share);
    OperationResult CorrectLoot(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId);
    OperationResult RecordExpense(Economy.ExpenseRecord record, bool share);
    OperationResult CorrectExpense(Guid id, long amount, string note, bool removed);
}

public sealed class LocalSessionActions(SessionEngine engine, Func<string> actor) : ISessionActions
{
    public bool IsShared => false;
    public bool CanHost => true;

    public OperationResult AddMap(Guid id, string owner, uint rankId, string mapType, TreasureLocation? location)
    {
        engine.AddMap(owner, rankId, mapType, location, actor(), id);
        return OperationResult.Success();
    }

    public OperationResult RemoveMap(Guid id) => engine.RemoveMap(id, actor());

    public OperationResult MoveMap(Guid id, int toIndex)
    {
        var from = engine.Data.Queue.FindIndex(e => e.Id == id);
        return from < 0 ? OperationResult.Fail("No such map") : engine.MoveMap(from, toIndex, actor());
    }

    public OperationResult SetMapStatus(Guid id, MapStatus status) => engine.SetMapStatus(id, status, actor());
    public OperationResult SetLocation(Guid id, TreasureLocation location) => engine.SetLocation(id, location, actor());
    public OperationResult SetMode(QueueMode mode) => engine.SetMode(mode, actor());
    public OperationResult Advance(bool hostOverride = false) => engine.Advance(actor(), hostOverride);

    public OperationResult SetState(SessionState to, bool force, string reason) =>
        force ? engine.ForceState(to, reason, actor()) : engine.TransitionTo(to, reason, actor());

    public OperationResult AddParticipant(string name, string world) => engine.AddParticipant(name, world, hasPlugin: false, actor());
    public OperationResult RemoveParticipant(string key) => engine.RemoveParticipant(key, actor());
    public OperationResult MoveParticipant(int from, int to) => engine.MoveParticipant(from, to, actor());
    public OperationResult End() => engine.End(actor());

    public OperationResult RecordLostKittyIncident(LostKitty.LostKittyIncident i) =>
        engine.RecordLostKittyIncident(i.MemberKey, i.Name, i.Kind, i.DestinationRevision, i.Delay.TotalSeconds, actor());

    public OperationResult OpenDecision(Guid id, int floor, IReadOnlyList<string> choices, Dungeon.VotingMode mode, int seconds) =>
        engine.OpenDecision(id, floor, choices, mode, seconds, actor());
    public OperationResult CastVote(Guid id, int choice) => engine.CastVote(id, choice, actor());
    public OperationResult CloseDecision(Guid id) => engine.CloseDecision(id, actor());
    public OperationResult CancelDecision(Guid id) => engine.CancelDecision(id, actor());
    public OperationResult RecordOutcome(Guid id, int? actualChoice, Dungeon.DecisionResult result, string? selectorKey, bool finalChamber) =>
        engine.RecordOutcome(id, actualChoice, result, selectorKey, finalChamber, actor());

    public OperationResult RecordLoot(Economy.LootRecord record, bool share) => engine.AddLoot(record, actor());
    public OperationResult CorrectLoot(Guid id, long quantity, long? soldFor, bool removed, Guid? mapId) =>
        engine.CorrectLoot(id, quantity, soldFor, removed, mapId, actor());
    public OperationResult RecordExpense(Economy.ExpenseRecord record, bool share) => engine.AddExpense(record, actor());
    public OperationResult CorrectExpense(Guid id, long amount, string note, bool removed) => engine.CorrectExpense(id, amount, note, removed, actor());
}
