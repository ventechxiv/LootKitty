using System.Text.Json.Nodes;
using LootKitty.Core.LostKitty;

namespace LootKitty.Core.Sync;

/// <summary>
/// A player's travel status as sent to the relay (docs/protocol.md, "Travel status"). Only what the player's privacy
/// settings allow: no zone when zone sharing is off, a distance bucket only when position sharing is on, never a position.
/// </summary>
public sealed record StatusReport(
    uint? Territory,
    int? Instance,
    DistanceBucket Distance,
    TravelFlags Flags,
    /// <summary>False: the player turned off sharing their whereabouts; shown as "location unknown", never lost.</summary>
    bool Tracked,
    /// <summary>False: the player turned off Lost Kitty statistics; no incidents are recorded for them.</summary>
    bool Stats,
    /// <summary>False: the player left themselves out of rankings and awards (Lucky Kitty etc.).</summary>
    bool Ranked = true)
{
    private static readonly TravelFlags[] KnownFlags = System.Enum.GetValues<TravelFlags>().Where(f => f != TravelFlags.None).ToArray();

    public JsonObject ToJson() => new()
    {
        ["territory"] = Territory,
        ["instance"] = Instance,
        ["distance"] = Distance.ToString(),
        ["flags"] = new JsonArray(KnownFlags.Where(f => Flags.HasFlag(f)).Select(f => (JsonNode)f.ToString()).ToArray()),
        ["tracked"] = Tracked,
        ["stats"] = Stats,
        ["ranked"] = Ranked,
    };

    /// <summary>Lenient: unknown flags and distances are ignored (a newer client may send more).</summary>
    public static StatusReport? Parse(JsonObject? o)
    {
        if (o is null) return null;
        var flags = TravelFlags.None;
        foreach (var f in (o["flags"] as JsonArray ?? []).Select(n => n?.GetValue<string>()))
            if (System.Enum.TryParse<TravelFlags>(f, out var flag) && KnownFlags.Contains(flag)) flags |= flag;
        var distance = System.Enum.TryParse<DistanceBucket>(o["distance"]?.GetValue<string>(), out var d) && System.Enum.IsDefined(d) ? d : DistanceBucket.Unknown;
        return new StatusReport(
            o["territory"]?.GetValue<uint>(),
            o["instance"]?.GetValue<int>(),
            distance,
            flags,
            o["tracked"]?.GetValue<bool>() ?? true,
            o["stats"]?.GetValue<bool>() ?? true,
            o["ranked"]?.GetValue<bool>() ?? true);
    }

    /// <summary>Unchanged apart from the timing: whether a new report is worth sending.</summary>
    public bool SameAs(StatusReport? other) => other is not null && this == other;

    public TravelObservation ToObservation(DateTimeOffset receivedUtc) =>
        new(ObservationSource.Relay, receivedUtc, Territory, Instance, Distance, Flags);
}

/// <summary>When to send the local player's status: on change (at most every 5 s) and every 60 s as a heartbeat.</summary>
public sealed class StatusReporter(TimeProvider clock)
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(60);

    private StatusReport? lastSent;
    private DateTimeOffset lastSentUtc = DateTimeOffset.MinValue;

    /// <summary>True if <paramref name="report"/> should be sent now; then it counts as sent.</summary>
    public bool ShouldSend(StatusReport report)
    {
        var now = clock.GetUtcNow();
        var since = now - lastSentUtc;
        if (since < MinInterval) return false;
        if (report.SameAs(lastSent) && since < Heartbeat) return false;
        lastSent = report;
        lastSentUtc = now;
        return true;
    }

    /// <summary>After a reconnect: the relay forgot it, so send at once.</summary>
    public void Reset()
    {
        lastSent = null;
        lastSentUtc = DateTimeOffset.MinValue;
    }
}
