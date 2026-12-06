using LootKitty.Core.Treasure;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace LootKitty.Plugin;

/// <summary>
/// The deciphered map the local player holds: its key item (TreasureHuntRank.KeyItemName) in the KeyItems container.
/// Verified in game 2026-12-06 (Zonureskin, Leather, Ophiotauroskin). Framework thread only.
/// </summary>
internal static unsafe class HeldMapReader
{
    public static TreasureRank? Read(TreasureCatalog catalog)
    {
        var inv = InventoryManager.Instance();
        if (inv == null) return null;
        var container = inv->GetInventoryContainer(InventoryType.KeyItems);
        if (container == null || !container->IsLoaded) return null;
        for (var i = 0; i < container->Size; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot == null) continue;
            var id = slot->GetItemId();
            if (id != 0 && catalog.RankForKeyItem(id) is { } rank) return rank;
        }
        return null;
    }
}
