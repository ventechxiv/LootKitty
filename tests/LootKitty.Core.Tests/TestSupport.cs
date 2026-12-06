using LootKitty.Core.Diagnostics;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan t) => Now += t;
}

internal static class Fixtures
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 6, 20, 0, 0, TimeSpan.Zero);

    public static (SessionEngine Engine, ManualClock Clock) NewSession(string origin = "test")
    {
        var clock = new ManualClock(T0);
        var engine = SessionEngine.StartNew("Map night", new Participant { Name = "Nyxxie", World = "Lamia" }, false, origin, clock, new DebugLog(clock));
        return (engine, clock);
    }

    public static TreasureLocation Heritage(float x = 24.3f, float y = 18.7f) =>
        new(1191, 0, "Heritage Found", x, y, 3, LocationConfidence.Manual);
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lootkitty-tests-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}
