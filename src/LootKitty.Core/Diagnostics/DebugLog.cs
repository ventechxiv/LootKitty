namespace LootKitty.Core.Diagnostics;

/// <summary>Categories match the debug window's filters.</summary>
public enum DebugCategory
{
    StateTransition,
    Destination,
    MapDetection,
    Dungeon,
    Sync,
    PartyLocation,
    LostKitty,
    Voting,
    Loot,
    Profit,
    Persistence,
    Capability,
}

public sealed record DebugEntry(DateTimeOffset Utc, DebugCategory Category, string Message);

/// <summary>Bounded in-memory log for the debug window. Thread-safe because game hooks and network callbacks may write to it.</summary>
public sealed class DebugLog
{
    private readonly object gate = new();
    private readonly LinkedList<DebugEntry> entries = new();
    private readonly int capacity;
    private readonly TimeProvider clock;

    public DebugLog(TimeProvider clock, int capacity = 1000)
    {
        this.clock = clock;
        this.capacity = capacity;
    }

    public void Add(DebugCategory category, string message)
    {
        lock (gate)
        {
            entries.AddLast(new DebugEntry(clock.GetUtcNow(), category, message));
            while (entries.Count > capacity) entries.RemoveFirst();
        }
    }

    public IReadOnlyList<DebugEntry> Snapshot(DebugCategory? filter = null)
    {
        lock (gate) return entries.Where(e => filter is null || e.Category == filter).ToList();
    }

    public void Clear()
    {
        lock (gate) entries.Clear();
    }
}
