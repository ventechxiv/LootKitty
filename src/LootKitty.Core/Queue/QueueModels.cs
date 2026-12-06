namespace LootKitty.Core.Queue;

public enum MapStatus
{
    Waiting,
    UpNext,
    Traveling,
    AtLocation,
    InCombat,
    PortalOpened,
    InsideDungeon,
    Completed,
    Skipped,
}

public enum PortalOutcome
{
    Unknown,
    NoPortal,
    PortalOpened,
}

/// <summary>How sure we are of a map's treasure location. Only <see cref="Confirmed"/> and <see cref="Manual"/> are shown as fact.</summary>
public enum LocationConfidence
{
    /// <summary>Map type known, spot not yet chosen.</summary>
    Unknown,
    /// <summary>Inferred (e.g. nearest spot to a position); shown as "likely", never as confirmed.</summary>
    Candidate,
    /// <summary>Read from the game (map marker or coffer object).</summary>
    Confirmed,
    /// <summary>Chosen or typed by a player.</summary>
    Manual,
}

/// <summary>A treasure location: a <c>TreasureSpot</c> from game data, or manually entered map coordinates.</summary>
public sealed record TreasureLocation(
    uint TerritoryId,
    uint MapId,
    string ZoneName,
    float MapX,
    float MapY,
    int? SpotIndex,
    LocationConfidence Confidence,
    /// <summary>World position (for map flags). Null only for older saved entries; recomputed from map coordinates then.</summary>
    float? WorldX = null,
    float? WorldY = null,
    float? WorldZ = null)
{
    public string CoordinateText => $"X: {MapX:0.0} · Y: {MapY:0.0}";
}

/// <summary>How the next map is chosen when the queue advances.</summary>
public enum QueueMode
{
    /// <summary>Top to bottom, as arranged by the host.</summary>
    ManualOrder,
    /// <summary>Owners take turns, in party order.</summary>
    RoundRobin,
    /// <summary>Random, but the same pick on every client (seeded by session and progress).</summary>
    RandomOrder,
    /// <summary>Stay in the current zone while it has maps; otherwise go where most maps are waiting.</summary>
    ZoneOptimized,
    /// <summary>Owners in party order: everyone of the first owner, then the next.</summary>
    OwnerPriority,
}

public sealed class QueueEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Owner { get; set; } = "";
    public uint RankId { get; set; }
    public string MapType { get; set; } = "";
    public TreasureLocation? Location { get; set; }
    public MapStatus Status { get; set; } = MapStatus.Waiting;
    public PortalOutcome Portal { get; set; } = PortalOutcome.Unknown;
    public DateTimeOffset AddedUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }

    public bool IsFinished => Status is MapStatus.Completed or MapStatus.Skipped;
    public bool IsActive => Status is MapStatus.Traveling or MapStatus.AtLocation or MapStatus.InCombat or MapStatus.PortalOpened or MapStatus.InsideDungeon;
}
