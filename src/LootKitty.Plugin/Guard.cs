using LootKitty.Core.Diagnostics;

namespace LootKitty.Plugin;

/// <summary>
/// Game-event handlers run through here so one bad frame (a half-loaded zone, an object that vanished) can't take
/// the plugin or the game's event down: the error goes to the debug log at most once a minute per handler, and the
/// next event tries again.
/// </summary>
internal static class Guard
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(1);
    private static readonly Dictionary<string, (DateTime Last, int Suppressed)> Seen = new(StringComparer.Ordinal);

    public static void Run(DebugLog log, string handler, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            var now = DateTime.UtcNow;
            lock (Seen)
            {
                if (Seen.TryGetValue(handler, out var s) && now - s.Last < Quiet)
                {
                    Seen[handler] = (s.Last, s.Suppressed + 1);
                    return;
                }
                var more = s.Suppressed > 0 ? $" ({s.Suppressed} more since the last report)" : "";
                Seen[handler] = (now, 0);
                log.Add(DebugCategory.Capability, $"{handler} failed: {ex.GetType().Name}: {ex.Message}{more}");
            }
        }
    }
}
