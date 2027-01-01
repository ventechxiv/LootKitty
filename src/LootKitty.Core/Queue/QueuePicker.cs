using LootKitty.Core.Sessions;

namespace LootKitty.Core.Queue;

/// <summary>
/// Chooses the next map according to the session's <see cref="QueueMode"/>. Deterministic: given the same session data
/// it returns the same entry, so the UI can call it every frame and synced clients agree.
/// </summary>
public static class QueuePicker
{
    public static QueueEntry? Pick(SessionData data)
    {
        var eligible = data.Queue.Where(e => !e.IsFinished && e.Id != data.CurrentEntryId).ToList();
        if (eligible.Count == 0) return null;
        return data.Mode switch
        {
            QueueMode.RoundRobin => RoundRobin(data, eligible),
            QueueMode.RandomOrder => Random(data, eligible),
            QueueMode.ZoneOptimized => ZoneOptimized(data, eligible),
            QueueMode.OwnerPriority => OwnerPriority(data, eligible),
            _ => eligible[0],
        };
    }

    public static string Label(QueueMode m) => m switch
    {
        QueueMode.ManualOrder => "Manual order",
        QueueMode.RoundRobin => "Round robin",
        QueueMode.RandomOrder => "Random order",
        QueueMode.ZoneOptimized => "Zone optimized",
        QueueMode.OwnerPriority => "Owner priority",
        _ => m.ToString(),
    };

    public static string Describe(QueueMode m) => m switch
    {
        QueueMode.ManualOrder => "Top to bottom, as you arrange the list.",
        QueueMode.RoundRobin => "Owners take turns, in the party list order.",
        QueueMode.RandomOrder => "A random map each time (every player sees the same pick).",
        QueueMode.ZoneOptimized => "Stays in the current zone while it has maps, then goes where most maps wait. Fewer teleports.",
        QueueMode.OwnerPriority => "All maps of the first player in the party list, then the next player.",
        _ => "",
    };

    private static int OwnerRank(SessionData data, string owner)
    {
        var i = data.Participants.FindIndex(p => p.Name == owner);
        return i < 0 ? int.MaxValue : i;
    }

    private static QueueEntry RoundRobin(SessionData data, List<QueueEntry> eligible)
    {
        // Whose map was most recently started (current, else last finished)? The next owner after them goes.
        var last = data.CurrentEntryId is { } id ? data.Queue.FirstOrDefault(e => e.Id == id) : null;
        last ??= data.Queue.Where(e => e.IsFinished).OrderByDescending(e => e.CompletedUtc).FirstOrDefault();
        var owners = data.Participants.Select(p => p.Name).Concat(eligible.Select(e => e.Owner)).Distinct().ToList();
        if (owners.Count == 0) return eligible[0];
        var start = last is null ? 0 : owners.IndexOf(last.Owner) + 1;
        for (var k = 0; k < owners.Count; k++)
        {
            var owner = owners[(start + k) % owners.Count];
            if (eligible.FirstOrDefault(e => e.Owner == owner) is { } e) return e;
        }
        return eligible[0];
    }

    private static QueueEntry Random(SessionData data, List<QueueEntry> eligible)
    {
        // Seed from things every client shares; Guid hashing is stable across processes.
        // The current map counts as finished: it will be when this pick is made, and the map announced before must be the same.
        var finished = data.Queue.Count(e => e.IsFinished || e.Id == data.CurrentEntryId);
        // Not HashCode.Combine: that is randomised per process, and every client must make the same pick.
        var seed = unchecked((data.SessionId.GetHashCode() * 31 + finished) * 31 + (data.CurrentEntryId?.GetHashCode() ?? 0));
        var ordered = eligible.OrderBy(e => e.Id).ToList(); // independent of list order
        return ordered[new Random(seed).Next(ordered.Count)];
    }

    private static QueueEntry ZoneOptimized(SessionData data, List<QueueEntry> eligible)
    {
        var here = data.CurrentEntryId is { } id ? data.Queue.FirstOrDefault(e => e.Id == id)?.Location?.TerritoryId : null;
        here ??= data.Queue.Where(e => e.IsFinished && e.Location is not null).OrderByDescending(e => e.CompletedUtc).FirstOrDefault()?.Location?.TerritoryId;
        if (here is { } t && eligible.FirstOrDefault(e => e.Location?.TerritoryId == t) is { } same) return same;
        var busiest = eligible.Where(e => e.Location is not null)
            .GroupBy(e => e.Location!.TerritoryId)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => eligible.IndexOf(g.First()))
            .FirstOrDefault();
        return busiest?.First() ?? eligible[0];
    }

    private static QueueEntry OwnerPriority(SessionData data, List<QueueEntry> eligible) =>
        eligible.OrderBy(e => OwnerRank(data, e.Owner)).ThenBy(e => eligible.IndexOf(e)).First();
}
