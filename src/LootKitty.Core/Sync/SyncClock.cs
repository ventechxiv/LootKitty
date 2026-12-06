namespace LootKitty.Core.Sync;

/// <summary>
/// Real time, except while a relay event is applied: then "now" is the event's server time, so timestamps written into
/// the session (map started/completed, transitions) are identical on every client.
/// </summary>
public sealed class SyncClock(TimeProvider inner) : TimeProvider
{
    public DateTimeOffset? Override { get; set; }
    public override DateTimeOffset GetUtcNow() => Override ?? inner.GetUtcNow();
}
