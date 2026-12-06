using LootKitty.Core.Queue;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Travel;

/// <summary>
/// An aetheryte with its position on its zone map. Built from the <c>Aetheryte</c> sheet (IsAetheryte) and its
/// <c>MapMarker</c> row (DataType 3, DataKey = aetheryte id), verified 2026-12-06: 107 of 108 aetherytes have a marker
/// (the missing one is an empty row).
/// </summary>
public sealed record AetheryteInfo(uint AetheryteId, string Name, uint TerritoryId, uint MapId, float MapX, float MapY);

/// <summary>What the player's own teleport list says about one aetheryte.</summary>
public sealed record UnlockedAetheryte(uint AetheryteId, uint ListedGilCost);

public sealed record AetheryteOption(
    AetheryteInfo Aetheryte,
    /// <summary>Straight-line distance on the map in map units; NaN when the aetheryte is in another zone.</summary>
    float MapDistance,
    bool Unlocked,
    /// <summary>Cost shown in the teleport list. Tickets and discounts can make the real cost lower.</summary>
    uint? ListedGilCost,
    bool SameZone,
    bool IsOverride);

public sealed record AetheryteAdvice(AetheryteOption? Recommended, IReadOnlyList<AetheryteOption> Alternatives, string Note);

/// <summary>
/// Picks the most practical aetheryte for a treasure location: the nearest unlocked aetheryte in the treasure's own
/// territory. Distances are straight lines on the zone map (the client has no navigation data to measure terrain), so
/// players can override the pick. Territories without their own aetheryte use the game's designated one
/// (<c>TerritoryType.Aetheryte</c>, e.g. The Dravanian Hinterlands → Idyllshire).
/// </summary>
public static class AetheryteResolver
{
    public static AetheryteAdvice Resolve(
        TreasureLocation location,
        IReadOnlyList<AetheryteInfo> aetherytes,
        IReadOnlyDictionary<uint, UnlockedAetheryte> unlocked,
        IReadOnlyDictionary<uint, uint> zoneFallback,
        uint? overrideAetheryteId = null)
    {
        var options = aetherytes
            .Where(a => a.TerritoryId == location.TerritoryId)
            .Select(a => Option(a, MapCoordinates.MapDistance(a.MapX, a.MapY, location.MapX, location.MapY), true, unlocked, overrideAetheryteId))
            .OrderBy(o => o.MapDistance)
            .ToList();

        var note = "";
        if (options.Count == 0 && zoneFallback.TryGetValue(location.TerritoryId, out var fallbackId)
            && aetherytes.FirstOrDefault(a => a.AetheryteId == fallbackId) is { } fallback)
        {
            options.Add(Option(fallback, float.NaN, false, unlocked, overrideAetheryteId));
            note = $"{location.ZoneName} has no aetheryte; the nearest is {fallback.Name}.";
        }

        if (overrideAetheryteId is { } oid && options.All(o => o.Aetheryte.AetheryteId != oid)
            && aetherytes.FirstOrDefault(a => a.AetheryteId == oid) is { } chosen)
        {
            var sameZone = chosen.TerritoryId == location.TerritoryId;
            options.Add(Option(chosen, sameZone ? MapCoordinates.MapDistance(chosen.MapX, chosen.MapY, location.MapX, location.MapY) : float.NaN, sameZone, unlocked, oid));
        }

        if (options.Count == 0) return new(null, [], $"No aetheryte found for {location.ZoneName}.");

        var recommended = options.FirstOrDefault(o => o.IsOverride)
            ?? options.FirstOrDefault(o => o.Unlocked)
            ?? options[0];

        if (!recommended.Unlocked)
            note = Join(note, $"{recommended.Aetheryte.Name} isn't unlocked on this character.");
        else if (options.FirstOrDefault(o => o.SameZone) is { Unlocked: false } nearerLocked && nearerLocked != recommended
                 && nearerLocked.MapDistance < recommended.MapDistance)
            note = Join(note, $"{nearerLocked.Aetheryte.Name} is closer but not unlocked.");

        var alternatives = options.Where(o => o != recommended)
            .OrderByDescending(o => o.Unlocked)
            .ThenBy(o => float.IsNaN(o.MapDistance) ? float.MaxValue : o.MapDistance)
            .ToList();
        return new(recommended, alternatives, note);
    }

    private static AetheryteOption Option(AetheryteInfo a, float distance, bool sameZone, IReadOnlyDictionary<uint, UnlockedAetheryte> unlocked, uint? overrideId) =>
        new(a, distance, unlocked.ContainsKey(a.AetheryteId), unlocked.TryGetValue(a.AetheryteId, out var u) ? u.ListedGilCost : null, sameZone, a.AetheryteId == overrideId);

    private static string Join(string a, string b) => a.Length == 0 ? b : a + " " + b;
}
