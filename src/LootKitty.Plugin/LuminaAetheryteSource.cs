using LootKitty.Core.Travel;
using LootKitty.Core.Treasure;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace LootKitty.Plugin;

/// <summary>
/// Aetheryte positions from game data. Verified 2026-12-06 (game 2026.11.25):
/// - <c>Aetheryte.Level</c> rows do not resolve, so positions come from <c>MapMarker</c>: the subrow sheet row
///   <c>Map.MapMarkerRange</c> holds markers with <c>DataType 3</c> and <c>DataKey</c> = aetheryte id; X/Y are pixels on the
///   2048-px map texture (Aleport → 1284,1242 → world 260,218). 107 of 108 aetherytes found; the missing one is an empty row.
/// - <c>TerritoryType.Aetheryte</c> names a zone's designated aetheryte, used for zones without one
///   (The Dravanian Hinterlands 399 → Idyllshire 75).
/// </summary>
internal static class LuminaAetheryteSource
{
    public static (List<AetheryteInfo> Aetherytes, Dictionary<uint, uint> ZoneFallback) Load(IDataManager data, TreasureCatalog catalog, IPluginLog log)
    {
        var list = new List<AetheryteInfo>();
        var fallback = new Dictionary<uint, uint>();
        try
        {
            var markers = data.GetSubrowExcelSheet<MapMarker>();
            foreach (var a in data.GetExcelSheet<Aetheryte>())
            {
                if (!a.IsAetheryte || a.Territory.RowId == 0 || !a.Map.IsValid) continue;
                var map = a.Map.Value;
                if (!markers.TryGetRow(map.MapMarkerRange, out var rows)) continue;
                MapMarker? marker = null;
                foreach (var m in rows)
                    if (m.DataType == 3 && m.DataKey.RowId == a.RowId) { marker = m; break; }
                if (marker is not { } mk) continue;
                var scale = (map.SizeFactor == 0 ? 100 : map.SizeFactor) / 100f;
                var worldX = (mk.X - 1024f) / scale - map.OffsetX;
                var worldZ = (mk.Y - 1024f) / scale - map.OffsetY;
                var name = a.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Aetheryte {a.RowId}";
                list.Add(new AetheryteInfo(a.RowId, name, a.Territory.RowId, a.Map.RowId,
                    MapCoordinates.WorldToMap(worldX, map.SizeFactor, map.OffsetX),
                    MapCoordinates.WorldToMap(worldZ, map.SizeFactor, map.OffsetY)));
            }

            var territories = data.GetExcelSheet<TerritoryType>();
            foreach (var rank in catalog.PlayableRanks)
            foreach (var (territoryId, _) in catalog.Zones(rank.RankId))
            {
                if (fallback.ContainsKey(territoryId) || !territories.TryGetRow(territoryId, out var t)) continue;
                if (t.Aetheryte.RowId != 0) fallback[territoryId] = t.Aetheryte.RowId;
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "Aetheryte data could not be read; aetheryte suggestions unavailable");
        }
        log.Information("Aetherytes: {Count} with map positions, {Fallback} zone fallbacks", list.Count, fallback.Count);
        return (list, fallback);
    }
}
