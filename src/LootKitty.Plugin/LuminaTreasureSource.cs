using LootKitty.Core.Treasure;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using TreasureRank = LootKitty.Core.Treasure.TreasureRank;
using TreasureSpot = LootKitty.Core.Treasure.TreasureSpot;

namespace LootKitty.Plugin;

/// <summary>
/// Builds the <see cref="TreasureCatalog"/> from game data. Verified 2026-12-06 (game 2026.11.25): TreasureHuntRank has
/// ItemName/KeyItemName/MaxPartySize/InstanceMap; TreasureSpot is a subrow sheet (row = rank) whose Location points to a
/// Level row carrying X/Y/Z, Territory and Map.
/// </summary>
internal static class LuminaTreasureSource
{
    public static TreasureCatalog Load(IDataManager data, IPluginLog log)
    {
        var problems = new List<string>();
        var ranks = new List<TreasureRank>();
        var spots = new List<TreasureSpot>();
        // Maps that hold spots. Verified 2026-12-06: 46 such maps, each with a unique Map.Id (texture id).
        var maps = new Dictionary<uint, MapInfo>();
        try
        {
            var spotSheet = data.GetSubrowExcelSheet<Lumina.Excel.Sheets.TreasureSpot>();
            foreach (var r in data.GetExcelSheet<TreasureHuntRank>())
            {
                if (r.ItemName.RowId == 0 || !r.ItemName.IsValid) continue;
                var itemName = r.ItemName.Value.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(itemName)) continue;
                var keyName = r.KeyItemName.IsValid ? r.KeyItemName.Value.Name.ExtractText() : "";
                ranks.Add(new TreasureRank(r.RowId, itemName, r.ItemName.RowId, r.KeyItemName.RowId, keyName, r.MaxPartySize, r.InstanceMap.RowId != 0));

                if (!spotSheet.TryGetRow(r.RowId, out var subrows)) continue;
                foreach (var s in subrows)
                {
                    if (s.Location.RowId == 0 || !s.Location.IsValid) continue;
                    var level = s.Location.Value;
                    if (!level.Map.IsValid || !level.Territory.IsValid)
                    {
                        problems.Add($"Rank {r.RowId} spot {s.SubrowId}: Level {s.Location.RowId} has no map/territory");
                        continue;
                    }
                    var map = level.Map.Value;
                    if (!maps.ContainsKey(level.Map.RowId))
                        maps[level.Map.RowId] = new MapInfo(level.Map.RowId, level.Territory.RowId, map.Id.ExtractText(), map.SizeFactor, map.OffsetX, map.OffsetY);
                    var zone = level.Territory.Value.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Territory {level.Territory.RowId}";
                    spots.Add(new TreasureSpot(r.RowId, s.SubrowId, level.Territory.RowId, level.Map.RowId, zone,
                        level.X, level.Y, level.Z,
                        MapCoordinates.WorldToMap(level.X, map.SizeFactor, map.OffsetX),
                        MapCoordinates.WorldToMap(level.Z, map.SizeFactor, map.OffsetY)));
                }
            }
        }
        catch (Exception ex)
        {
            // Sheet layout changed in a game update: keep running with manual entry only.
            log.Error(ex, "Treasure catalog could not be read; manual coordinates only");
            problems.Add($"Catalog failed to load: {ex.Message}");
        }
        log.Information("Treasure catalog: {Ranks} map types, {Spots} spots, {Problems} problems", ranks.Count, spots.Count, problems.Count);
        return new TreasureCatalog(ranks, spots, problems, maps.Values);
    }
}
