using LootKitty.Core.Treasure;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LootKitty.Plugin;

/// <summary>
/// Reads the game's deciphered-map window (addon <c>TreasureMap</c>, verified in game 2026-12-06) without touching it:
/// finds the visible image node whose texture is a zone map (<c>ui/map/...</c>) and returns its crop. Looks the node up
/// by texture path rather than node id so a layout change in a patch doesn't silently read the wrong node.
/// Framework thread only.
/// </summary>
internal static unsafe class TreasureMapWindowReader
{
    public const string AddonName = "TreasureMap";

    public static TreasureMapWindowReading? Read()
    {
        var mgr = RaptureAtkUnitManager.Instance();
        if (mgr == null) return null;
        var unit = mgr->GetAddonByName(AddonName, 1);
        if (unit == null || !unit->IsVisible) return null;

        for (var i = 0; i < unit->UldManager.NodeListCount; i++)
        {
            var node = unit->UldManager.NodeList[i];
            if (node == null || node->Type != NodeType.Image || !node->IsVisible()) continue;
            var img = (AtkImageNode*)node;
            var parts = img->PartsList;
            if (parts == null || parts->Parts == null || img->PartId >= parts->PartCount) continue;
            var part = parts->Parts[img->PartId];
            if (part.UldAsset == null) continue;
            var res = part.UldAsset->AtkTexture.Resource;
            if (res == null || res->TexFileResourceHandle == null) continue;
            var path = res->TexFileResourceHandle->FileName.ToString();
            if (TreasureMapWindowResolver.TextureIdFromPath(path) is null) continue;
            return new TreasureMapWindowReading(path, part.U, part.V, part.Width, part.Height);
        }
        return null;
    }
}
