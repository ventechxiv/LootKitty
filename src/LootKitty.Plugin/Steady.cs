namespace LootKitty.Plugin;

/// <summary>
/// The plugin's only clock: the PC's time when the plugin loaded, plus the time that passed since. Correcting the PC's
/// clock while playing must not stall, rush or close anything (timers, votes, notices, travel status).
/// </summary>
internal sealed class Steady : TimeProvider
{
    public static readonly Steady Clock = new();
    public static DateTime Now => Clock.GetUtcNow().UtcDateTime;

    private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
    private readonly long ticks = Environment.TickCount64; // also counts while the PC sleeps

    private Steady() { }

    public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Environment.TickCount64 - ticks);
}
