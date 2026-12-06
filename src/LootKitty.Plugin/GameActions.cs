using System.Numerics;
using LootKitty.Core.Queue;
using LootKitty.Core.Treasure;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace LootKitty.Plugin;

/// <summary>
/// The only game actions LootKitty performs, each only from a player's click. Signatures verified 2026-12-06 against the
/// installed FFXIVClientStructs: <c>Telepo.Teleport(uint aetheryteId, byte subIndex)</c>,
/// <c>AgentMap.SetFlagMapMarker(uint territoryId, uint mapId, Vector3 worldPosition, uint iconId = 60561)</c>,
/// <c>AgentMap.OpenMapByMapId(uint mapId, uint territoryId = 0, bool a4 = false)</c>. Framework thread only (ImGui draw is).
/// The game itself still refuses a teleport it doesn't allow (combat, gil, locked), so these return what was requested,
/// not what happened.
/// </summary>
internal static unsafe class GameActions
{
    public static bool Teleport(uint aetheryteId)
    {
        var telepo = Telepo.Instance();
        if (telepo == null) return false;
        return telepo->Teleport(aetheryteId, 0);
    }

    public static bool PlaceFlag(TreasureLocation location, TreasureCatalog catalog)
    {
        var map = AgentMap.Instance();
        if (map == null || WorldPosition(location, catalog) is not { } pos) return false;
        map->SetFlagMapMarker(location.TerritoryId, MapId(location, catalog), pos);
        return true;
    }

    public static bool OpenMap(TreasureLocation location, TreasureCatalog catalog)
    {
        var map = AgentMap.Instance();
        if (map == null) return false;
        var mapId = MapId(location, catalog);
        if (mapId == 0) return false;
        map->OpenMapByMapId(mapId, location.TerritoryId);
        return true;
    }

    private static uint MapId(TreasureLocation l, TreasureCatalog catalog) =>
        l.MapId != 0 ? l.MapId : catalog.MapForTerritory(l.TerritoryId)?.MapId ?? 0;

    /// <summary>Stored world position, or one computed from map coordinates for older saved entries.</summary>
    private static Vector3? WorldPosition(TreasureLocation l, TreasureCatalog catalog)
    {
        if (l.WorldX is { } x && l.WorldZ is { } z) return new Vector3(x, l.WorldY ?? 0, z);
        if (catalog.MapForTerritory(l.TerritoryId) is not { } m) return null;
        return new Vector3(MapCoordinates.MapToWorld(l.MapX, m.SizeFactor, m.OffsetX), 0, MapCoordinates.MapToWorld(l.MapY, m.SizeFactor, m.OffsetY));
    }
}
