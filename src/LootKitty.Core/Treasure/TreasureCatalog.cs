using LootKitty.Core.Queue;

namespace LootKitty.Core.Treasure;

/// <summary>One map type, from the <c>TreasureHuntRank</c> sheet (verified 2026-12-06).</summary>
public sealed record TreasureRank(
    uint RankId,
    /// <summary>Timeworn item name, e.g. "Timeworn Br'aaxskin Map".</summary>
    string ItemName,
    uint ItemId,
    /// <summary>The deciphered key item (<c>EventItem</c>) a player holds after deciphering.</summary>
    uint KeyItemId,
    string KeyItemName,
    /// <summary>1 = solo map, 8 = party map.</summary>
    byte MaxPartySize,
    /// <summary>True when <c>InstanceMap</c> is set: the map can open a portal to a treasure dungeon.</summary>
    bool CanOpenPortal)
{
    public string ShortName => ItemName.StartsWith("Timeworn ", StringComparison.Ordinal) ? ItemName["Timeworn ".Length..] : ItemName;
}

/// <summary>One possible treasure location, from <c>TreasureSpot</c> → <c>Level</c> (verified 2026-12-06).</summary>
public sealed record TreasureSpot(
    uint RankId,
    int SpotIndex,
    uint TerritoryId,
    uint MapId,
    string ZoneName,
    float WorldX,
    float WorldY,
    float WorldZ,
    float MapX,
    float MapY)
{
    public TreasureLocation ToLocation(LocationConfidence confidence) =>
        new(TerritoryId, MapId, ZoneName, MapX, MapY, SpotIndex, confidence, WorldX, WorldY, WorldZ);
}

/// <summary>
/// A map used by treasure spots, from the <c>Map</c> sheet. <see cref="TextureId"/> is <c>Map.Id</c> (e.g. "s1f4/00"),
/// which names the map texture <c>ui/map/s1f4/00/s1f400_m.tex</c>.
/// </summary>
public sealed record MapInfo(uint MapId, uint TerritoryId, string TextureId, uint SizeFactor, int OffsetX, int OffsetY);

public sealed class TreasureCatalog
{
    private readonly Dictionary<uint, TreasureRank> ranks;
    private readonly Dictionary<uint, List<TreasureSpot>> spotsByRank;
    private readonly Dictionary<uint, TreasureRank> byKeyItem;
    private readonly Dictionary<string, List<MapInfo>> mapsByTexture;

    public TreasureCatalog(IEnumerable<TreasureRank> ranks, IEnumerable<TreasureSpot> spots, IEnumerable<string>? problems = null,
        IEnumerable<MapInfo>? maps = null)
    {
        mapsByTexture = (maps ?? []).GroupBy(m => m.TextureId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        this.ranks = ranks.ToDictionary(r => r.RankId);
        spotsByRank = spots.GroupBy(s => s.RankId).ToDictionary(g => g.Key, g => g.OrderBy(s => s.SpotIndex).ToList());
        byKeyItem = new Dictionary<uint, TreasureRank>();
        // Some key items belong to two rows (Leather: rank 0 is an empty duplicate of rank 1, verified 2026-12-06).
        // Prefer the row that actually has spots, then the one with the most.
        foreach (var r in this.ranks.Values.Where(r => r.KeyItemId != 0)
                     .OrderByDescending(r => spotsByRank.TryGetValue(r.RankId, out var l) ? l.Count : 0))
            byKeyItem.TryAdd(r.KeyItemId, r);
        Problems = problems?.ToList() ?? [];
    }

    public static TreasureCatalog Empty { get; } = new([], []);

    public IReadOnlyList<string> Problems { get; }
    public int RankCount => ranks.Count;
    public int SpotCount => spotsByRank.Values.Sum(l => l.Count);

    /// <summary>Ranks that have at least one spot, newest expansion first (higher rank ids are newer).</summary>
    public IEnumerable<TreasureRank> PlayableRanks =>
        ranks.Values.Where(r => spotsByRank.ContainsKey(r.RankId)).OrderByDescending(r => r.RankId);

    public TreasureRank? Rank(uint rankId) => ranks.GetValueOrDefault(rankId);

    public IReadOnlyList<MapInfo> MapsForTexture(string textureId) =>
        mapsByTexture.TryGetValue(textureId, out var l) ? l : [];

    public MapInfo? MapForTerritory(uint territoryId) =>
        mapsByTexture.Values.SelectMany(l => l).FirstOrDefault(m => m.TerritoryId == territoryId);

    /// <summary>Within this many map units of a known spot, typed coordinates snap to that spot.</summary>
    public const float SnapDistance = 1.0f;

    /// <summary>
    /// Location from coordinates a player typed (e.g. from a party member's map link). Snaps to a known spot of the map
    /// type when one is close; otherwise keeps the typed point. Always <see cref="Queue.LocationConfidence.Manual"/>.
    /// Returns null for coordinates outside the map.
    /// </summary>
    public TreasureLocation? FromTypedCoordinates(uint rankId, uint territoryId, string zoneName, float mapX, float mapY)
    {
        if (!MapCoordinates.IsPlausibleMapCoordinate(mapX) || !MapCoordinates.IsPlausibleMapCoordinate(mapY)) return null;
        var snap = Spots(rankId, territoryId)
            .Select(s => (Spot: s, D: MapCoordinates.MapDistance(s.MapX, s.MapY, mapX, mapY)))
            .Where(x => x.D <= SnapDistance)
            .OrderBy(x => x.D)
            .Select(x => x.Spot)
            .FirstOrDefault();
        if (snap is not null) return snap.ToLocation(LocationConfidence.Manual);

        var map = MapForTerritory(territoryId);
        return new TreasureLocation(territoryId, map?.MapId ?? 0, zoneName, mapX, mapY, null, LocationConfidence.Manual,
            map is null ? null : MapCoordinates.MapToWorld(mapX, map.SizeFactor, map.OffsetX), null,
            map is null ? null : MapCoordinates.MapToWorld(mapY, map.SizeFactor, map.OffsetY));
    }

    public TreasureRank? RankForKeyItem(uint keyItemId) => byKeyItem.GetValueOrDefault(keyItemId);

    public IReadOnlyList<TreasureSpot> Spots(uint rankId) => spotsByRank.TryGetValue(rankId, out var l) ? l : [];

    public IReadOnlyList<TreasureSpot> Spots(uint rankId, uint territoryId) => Spots(rankId).Where(s => s.TerritoryId == territoryId).ToList();

    public IEnumerable<(uint TerritoryId, string ZoneName)> Zones(uint rankId) =>
        Spots(rankId).Select(s => (s.TerritoryId, s.ZoneName)).Distinct();

    /// <summary>
    /// Nearest spot of a rank to a world position in a territory. Used to turn a coffer/marker position into a spot.
    /// Returns null if nothing lies within <paramref name="maxDistance"/> world units, so a stray position never
    /// becomes a wrong match.
    /// </summary>
    public TreasureSpot? NearestSpot(uint rankId, uint territoryId, float worldX, float worldZ, float maxDistance)
    {
        TreasureSpot? best = null;
        var bestD = float.MaxValue;
        foreach (var s in Spots(rankId, territoryId))
        {
            var dx = s.WorldX - worldX;
            var dz = s.WorldZ - worldZ;
            var d = MathF.Sqrt(dx * dx + dz * dz);
            if (d < bestD)
            {
                bestD = d;
                best = s;
            }
        }
        return bestD <= maxDistance ? best : null;
    }
}
