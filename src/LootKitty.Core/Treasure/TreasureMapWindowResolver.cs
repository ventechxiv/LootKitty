using LootKitty.Core.Queue;

namespace LootKitty.Core.Treasure;

/// <summary>What the game's <c>TreasureMap</c> window draws: the zone map texture and the crop shown.</summary>
public sealed record TreasureMapWindowReading(string TexturePath, int U, int V, int Width, int Height);

public sealed record SpotResolution(TreasureSpot? Spot, LocationConfidence Confidence, float WorldX, float WorldZ, float DistanceToSpot, string Reason);

/// <summary>
/// Turns the deciphered-map window into a treasure spot, before anyone travels.
///
/// Verified in game 2026-12-06 (Leather map, Western La Noscea): the window's map image loads the zone map texture
/// <c>ui/map/s1f4/00/s1f400_m.tex</c> (2048×2048) cropped at U/V 1088,1050 size 190×160, and the X sits exactly at the
/// crop centre. Map textures put world 0 at pixel 1024 and scale by <c>Map.SizeFactor/100</c>, so the crop centre
/// (1183,1130) → world (159,106), matching TreasureSpot #22 at world (160,106).
/// </summary>
public static class TreasureMapWindowResolver
{
    /// <summary>World units within which the crop centre must land on a catalog spot to count as confirmed.</summary>
    public const float ConfirmTolerance = 6f;

    /// <summary>Beyond this, no spot is suggested at all.</summary>
    public const float CandidateTolerance = 25f;

    /// <summary>"ui/map/s1f4/00/s1f400_m.tex" → "s1f4/00". Null for anything that is not a zone map texture.</summary>
    public static string? TextureIdFromPath(string path)
    {
        const string prefix = "ui/map/";
        var p = path.Replace('\\', '/').Trim();
        if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var lastSlash = p.LastIndexOf('/');
        if (lastSlash <= prefix.Length) return null;
        var id = p[prefix.Length..lastSlash];
        return id.Count(c => c == '/') == 1 ? id : null;
    }

    public static (float X, float Z) CropCentreToWorld(TreasureMapWindowReading r, MapInfo map)
    {
        var scale = (map.SizeFactor == 0 ? 100 : map.SizeFactor) / 100f;
        var px = r.U + r.Width / 2f;
        var py = r.V + r.Height / 2f;
        return ((px - 1024f) / scale - map.OffsetX, (py - 1024f) / scale - map.OffsetY);
    }

    public static SpotResolution Resolve(TreasureCatalog catalog, uint rankId, TreasureMapWindowReading reading)
    {
        if (TextureIdFromPath(reading.TexturePath) is not { } textureId)
            return new(null, LocationConfidence.Unknown, 0, 0, float.NaN, $"Not a zone map texture: {reading.TexturePath}");

        // A texture id can belong to more than one Map row; use the one(s) where this map type has spots.
        SpotResolution? best = null;
        foreach (var map in catalog.MapsForTexture(textureId))
        {
            var (x, z) = CropCentreToWorld(reading, map);
            var spot = catalog.NearestSpot(rankId, map.TerritoryId, x, z, CandidateTolerance);
            if (spot is null) continue;
            var d = MathF.Sqrt((spot.WorldX - x) * (spot.WorldX - x) + (spot.WorldZ - z) * (spot.WorldZ - z));
            if (best is not null && d >= best.DistanceToSpot) continue;
            best = d <= ConfirmTolerance
                ? new(spot, LocationConfidence.Confirmed, x, z, d, $"Map window matches spot {spot.SpotIndex} ({d:0.0} y)")
                : new(spot, LocationConfidence.Candidate, x, z, d, $"Nearest spot {spot.SpotIndex} is {d:0.0} y from the map window centre");
        }
        return best ?? new(null, LocationConfidence.Unknown, 0, 0, float.NaN,
            catalog.MapsForTexture(textureId).Count == 0
                ? $"Map texture {textureId} has no treasure spots for this map type"
                : $"No spot of this map type near the map window centre");
    }
}
