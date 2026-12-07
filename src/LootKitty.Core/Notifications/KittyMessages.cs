namespace LootKitty.Core.Notifications;

public enum NoticeKind
{
    NextDestination,
    AlreadyInZone,
    MapUpNext,
    QueueFinished,
}

/// <summary>Local notice text, playful or neutral. Never sent to party chat.</summary>
public static class KittyMessages
{
    public static string NextDestination(bool playful, string owner, string zone) => playful
        ? $"All aboard the Kitty Express! Next stop: {zone} ({owner}'s map)."
        : $"Next map: {owner}, {zone}.";

    public static string WaitingForLocation(bool playful, string owner) => playful
        ? $"{owner}'s treasure map is up next! Open it from Key Items so the kitties know where to go."
        : $"Next map: {owner}. Location not known yet; the owner can open it from Key Items.";

    public static string AlreadyInZone(bool playful) => playful
        ? "You're already in the correct zone, kitty!"
        : "Already in the destination zone.";

    public static string QueueFinished(bool playful) => playful
        ? "The treasure train has reached the end of the line. Add more maps to keep rolling!"
        : "No more maps in the queue.";

    // ---- Lost Kitty (shown only to the player concerned, or on the panel) ----

    public static string YouSeemLost(bool playful, string zone) => playful
        ? $"Psst, kitty! The party is waiting in {zone}. Kitty Express can take you there."
        : $"The party is in {zone}. Use Kitty Express to travel there.";

    public static string YouSeemInWrongInstance(bool playful, int instance) => playful
        ? $"Right zone, wrong instance, kitty! The party is in instance {instance}."
        : $"The party is in instance {instance} of this zone.";

    public static string Nudge(bool playful, string from, string zone) => playful
        ? $"{from} is calling the kitties home: the party is in {zone}!"
        : $"Reminder from {from}: the party is in {zone}.";

    public static string Reunion(bool playful, string name) => playful
        ? $"{name} found the way back. Lost kitty reunited!"
        : $"{name} reached the destination.";

    public static string LostKittyOfTheNight(string name, int incidents) => incidents == 1
        ? $"Lost Kitty of the Night: {name} (1 wrong turn)"
        : $"Lost Kitty of the Night: {name} ({incidents} wrong turns)";
}

/// <summary>Allows each notice key at most once per <paramref name="cooldown"/>, so nothing spams the chat log.</summary>
public sealed class NoticeRateLimiter(TimeProvider clock, TimeSpan cooldown)
{
    private readonly Dictionary<string, DateTimeOffset> last = new(StringComparer.Ordinal);

    public bool TryAcquire(string key)
    {
        var now = clock.GetUtcNow();
        if (last.TryGetValue(key, out var t) && now - t < cooldown) return false;
        last[key] = now;
        return true;
    }
}

/// <summary>
/// All of LootKitty's chat notices go through one queue: a repeated key waits out its cooldown, at most one notice
/// shows per <c>spacing</c>, and when too many pile up (e.g. after a loading screen) the oldest are dropped.
/// </summary>
public sealed class NoticeQueue(TimeProvider clock, TimeSpan spacing, int maxQueued = 4)
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, DateTimeOffset> lastByKey = new(StringComparer.Ordinal);
    private readonly Queue<string> waiting = new();
    private DateTimeOffset lastShown = DateTimeOffset.MinValue;

    public int Waiting => waiting.Count;

    /// <returns>False when the same key was shown within its cooldown (nothing queued).</returns>
    public bool Enqueue(string key, string text, TimeSpan? cooldown = null)
    {
        var now = clock.GetUtcNow();
        if (lastByKey.TryGetValue(key, out var t) && now - t < (cooldown ?? DefaultCooldown)) return false;
        lastByKey[key] = now;
        waiting.Enqueue(text);
        while (waiting.Count > maxQueued) waiting.Dequeue();
        return true;
    }

    /// <summary>The next notice to show now, if spacing allows.</summary>
    public string? Next()
    {
        var now = clock.GetUtcNow();
        if (waiting.Count == 0 || now - lastShown < spacing) return null;
        lastShown = now;
        return waiting.Dequeue();
    }
}

public static class TrainMessages
{
    public static string WaitingForKitties(bool playful, int here, int total) => playful
        ? $"The treasure train is waiting for the remaining kitties ({here}/{total} at the treasure)."
        : $"Waiting for the party: {here}/{total} at the treasure.";

    public static string AllAboard(bool playful, int total) => playful
        ? $"All {total} kitties are at the treasure. Paws on the coffer!"
        : $"Everyone ({total}) is at the treasure.";

    public static string LootSummary(bool playful, string mapLabel, long gil, int items, long estimated) =>
        (playful ? "Loot for the kitty: " : "Loot recorded: ")
        + string.Join(", ", new[]
        {
            gil > 0 ? $"{gil.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} gil" : null,
            items > 0 ? $"{items} item{(items == 1 ? "" : "s")}" + (estimated > 0 ? $" (~{estimated.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} gil)" : "") : null,
        }.Where(x => x is not null))
        + $" from {mapLabel}.";
}

/// <summary>
/// "Waiting for the remaining kitties" and "everyone's here", each at most once per destination: the first when you
/// reach the treasure before the others, the second when the last kitty arrives (only if someone had to wait).
/// </summary>
public sealed class ArrivalNotices
{
    private int revision = -1;
    private bool waitingSaid, allSaid;

    public string? Check(int destinationRevision, bool meAtTreasure, int atTreasure, int total, bool playful)
    {
        if (destinationRevision != revision)
        {
            revision = destinationRevision;
            waitingSaid = allSaid = false;
        }
        if (total < 2 || !meAtTreasure) return null;
        if (atTreasure >= total)
        {
            if (allSaid || !waitingSaid) return null;
            allSaid = true;
            return TrainMessages.AllAboard(playful, total);
        }
        if (waitingSaid) return null;
        waitingSaid = true;
        return TrainMessages.WaitingForKitties(playful, atTreasure, total);
    }
}
