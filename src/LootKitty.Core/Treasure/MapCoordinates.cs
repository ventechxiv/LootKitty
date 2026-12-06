namespace LootKitty.Core.Treasure;

/// <summary>
/// World ↔ in-game map coordinate conversion. Same formula as <c>Dalamud.Utility.MapUtil.ConvertWorldCoordXZToMapCoord</c>;
/// verified 2026-12-06 by comparing against values Dalamud's MapUtil produced (see MapCoordinateTests). Inputs come from
/// the <c>Map</c> sheet: <c>SizeFactor</c> and <c>OffsetX</c>/<c>OffsetY</c>.
/// </summary>
public static class MapCoordinates
{
    public static float WorldToMap(float world, uint sizeFactor, int offset)
    {
        if (sizeFactor == 0) sizeFactor = 100;
        return 0.02f * offset + 2048f / sizeFactor + 0.02f * world + 1.0f;
    }

    public static float MapToWorld(float map, uint sizeFactor, int offset)
    {
        if (sizeFactor == 0) sizeFactor = 100;
        return (map - 1.0f - 2048f / sizeFactor - 0.02f * offset) / 0.02f;
    }

    /// <summary>Straight-line distance in map units (what players read off the map). Only meaningful within one map.</summary>
    public static float MapDistance(float x1, float y1, float x2, float y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Sanity check for manually typed coordinates: in-game maps run from 1 to about 42.</summary>
    public static bool IsPlausibleMapCoordinate(float v) => v >= 1f && v <= 44f;
}
