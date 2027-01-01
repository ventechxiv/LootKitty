namespace LootKitty.Core.LostKitty;

/// <summary>Where a party member is on the way to the treasure. Shown on the Party / Lost Kitty panel.</summary>
public enum TravelStatus
{
    Ready,
    PreparingToTravel,
    Teleporting,
    Loading,
    InCorrectZone,
    TravelingToTreasure,
    AtTreasureLocation,
    WrongZone,
    WrongInstance,
    StillInsideDungeon,
    Busy,
    Disconnected,
    LocationUnknown,
    SyncStale,
}

/// <summary>Green at the treasure; blue in the zone; yellow on the way; orange possibly lost; red lost; gray unknown.</summary>
public enum StatusColor
{
    Green,
    Blue,
    Yellow,
    Orange,
    Red,
    Gray,
}

/// <summary>How far from the treasure. Only buckets are ever shared, never a position.</summary>
public enum DistanceBucket
{
    Unknown,
    /// <summary>Within <see cref="DistanceBuckets.AtTreasure"/> yalms.</summary>
    AtTreasure,
    /// <summary>Within <see cref="DistanceBuckets.Near"/> yalms.</summary>
    Near,
    Far,
}

public static class DistanceBuckets
{
    /// <summary>Close enough to see and open the coffer.</summary>
    public const float AtTreasure = 25f;
    public const float Near = 150f;

    public static DistanceBucket From(float? yalms) => yalms switch
    {
        null => DistanceBucket.Unknown,
        <= AtTreasure => DistanceBucket.AtTreasure,
        <= Near => DistanceBucket.Near,
        _ => DistanceBucket.Far,
    };
}

/// <summary>What a player is doing that makes "wrong zone" meaningless for now (deferrals).</summary>
[Flags]
public enum TravelFlags
{
    None = 0,
    Loading = 1,
    Teleporting = 2,
    Casting = 4,
    InCombat = 8,
    InCutscene = 16,
    /// <summary>In a duty or other content (not the treasure dungeon).</summary>
    BoundByDuty = 32,
    /// <summary>Crafting, gathering, a menu or event that locks the character.</summary>
    Occupied = 64,
    /// <summary>Still inside a treasure dungeon from an earlier map.</summary>
    InTreasureDungeon = 128,
}

public enum ObservationSource
{
    /// <summary>The local player, read from the game.</summary>
    Self,
    /// <summary>A status report from the player's LootKitty, through the relay.</summary>
    Relay,
    /// <summary>The game's party list (members without LootKitty, or when no report has arrived).</summary>
    PartyList,
}

/// <summary>One look at where a player is. Null fields: not known or not shared (privacy settings).</summary>
public sealed record TravelObservation(
    ObservationSource Source,
    DateTimeOffset ObservedUtc,
    uint? TerritoryId,
    /// <summary>Zone instance (1, 2, 3); 0 when the zone has no instances; null when unknown.</summary>
    int? Instance,
    DistanceBucket Distance,
    TravelFlags Flags)
{
    /// <summary>The newer of two observations, preferring LootKitty reports (they carry flags and instance) while fresh.</summary>
    public static TravelObservation? Best(TravelObservation? report, TravelObservation? partyList, DateTimeOffset now, TimeSpan staleAfter)
    {
        if (report is null) return partyList;
        if (partyList is null) return report;
        return now - report.ObservedUtc <= staleAfter ? report : partyList;
    }
}

/// <summary>The session's situation, for every member at once.</summary>
public sealed record TravelContext(
    Sessions.SessionState State,
    Queue.TreasureLocation? Destination,
    int DestinationRevision,
    /// <summary>Breaks ties when deciding which instance the party is in.</summary>
    string? HostKey,
    /// <summary>Destination revisions start over in every session.</summary>
    Guid SessionId = default);

public sealed record MemberInput(
    string Key,
    string Name,
    bool HasPlugin,
    /// <summary>Connected to the session (always true for the local player and for players without LootKitty).</summary>
    bool Online,
    /// <summary>False when the player turned off Lost Kitty tracking or sharing: shown as unknown, never as lost.</summary>
    bool Tracked,
    TravelObservation? Observation);

public sealed record MemberTravel(
    string Key,
    string Name,
    TravelStatus Status,
    StatusColor Color,
    /// <summary>Wrong zone or instance for longer than the grace period.</summary>
    bool IsLost,
    /// <summary>How long they have been in the wrong place (grace included); null when not.</summary>
    TimeSpan? WrongFor,
    int? Instance);

public enum IncidentKind
{
    WrongZone,
    WrongInstance,
    /// <summary>A lost kitty reached the destination zone; <see cref="LostKittyIncident.Delay"/> says how long it took.</summary>
    Reunion,
}

/// <summary>Raised once per (member, destination revision, kind). The host records it in the session (if stats are on).</summary>
public sealed record LostKittyIncident(string MemberKey, string Name, IncidentKind Kind, int DestinationRevision, DateTimeOffset Utc, TimeSpan Delay);

public sealed record TravelBoard(
    IReadOnlyList<MemberTravel> Members,
    /// <summary>Kitties at the treasure (within a few yalms).</summary>
    int AtTreasure,
    /// <summary>Kitties in the destination zone and instance, at the treasure or not.</summary>
    int InZone,
    int Total,
    IReadOnlyList<LostKittyIncident> NewIncidents)
{
    public static readonly TravelBoard Empty = new([], 0, 0, 0, []);
}

public sealed record LostKittyOptions
{
    /// <summary>Time to get to the new zone before "wrong zone" counts as lost. Teleport, loading and a slow walk fit easily.</summary>
    public TimeSpan WrongZoneGrace { get; init; } = TimeSpan.FromSeconds(180);
    public TimeSpan WrongInstanceGrace { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>A report older than this is stale (reports come at least every 60 s).</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(150);
}
