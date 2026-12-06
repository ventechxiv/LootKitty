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
