namespace LootKitty.Core.Economy;

/// <summary>One item's quantity change in the player's own inventory (gil is item 1). Positive: received.</summary>
public sealed record InventoryChange(uint ItemId, bool Hq, long Delta);

/// <summary>Whether items received now count as treasure loot, and for which map.</summary>
public sealed record TreasureContext(bool Active, Guid? MapId, bool InDungeon)
{
    public static readonly TreasureContext None = new(false, null, false);
}

public sealed record DetectedLoot(uint ItemId, bool Hq, long Quantity, Guid? MapId, bool InDungeon);

/// <summary>
/// When the player is "at a treasure map": inside a treasure dungeon, near the current map's treasure spot, or in a
/// treasure state of the session. Stays on for a grace period afterwards, because loot rolls can finish after the party moved on.
/// </summary>
public sealed class TreasureContextTracker(TimeSpan grace)
{
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(3);

    private Guid? lastMap;
    private bool lastInDungeon;
    private DateTimeOffset lastActive = DateTimeOffset.MinValue;

    public TreasureContext Update(DateTimeOffset now, Guid? currentMapId, bool inTreasureDungeon, bool atTreasure, bool treasureState)
    {
        if (currentMapId is not null && (inTreasureDungeon || atTreasure || treasureState))
        {
            lastMap = currentMapId;
            lastInDungeon = inTreasureDungeon;
            lastActive = now;
            return new TreasureContext(true, currentMapId, inTreasureDungeon);
        }
        // Grace: rolls still finishing, or the exit cutscene. Loot after leaving the dungeon isn't "in the dungeon".
        return lastMap is not null && now - lastActive <= grace ? new TreasureContext(true, lastMap, false) : TreasureContext.None;
    }
}

/// <summary>
/// Turns the player's inventory changes into loot and teleport costs. Only what actually arrived in the player's own
/// inventory counts (never the loot list), and only at a treasure map. Purchases (items in, gil out) and vendor sales
/// (items out, gil in) are ignored. Teleport cost = the gil that left right after a Kitty Express teleport, not the listed
/// price (tickets and discounts change it).
/// </summary>
public sealed class LootDetector
{
    public static readonly TimeSpan TeleportWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SpendQuietTime = TimeSpan.FromSeconds(3);

    private (DateTimeOffset Until, long Listed, Guid? MapId)? teleport;
    private DateTimeOffset lastSpend = DateTimeOffset.MinValue;

    /// <summary>A Kitty Express teleport was started (button clicked) to a destination with this listed fee.</summary>
    public void ArmTeleport(DateTimeOffset now, long listedCost, Guid? mapId) =>
        teleport = listedCost > 0 ? (now + TeleportWindow, listedCost, mapId) : null;

    public sealed record Result(IReadOnlyList<DetectedLoot> Loot, long? TeleportCost, Guid? TeleportMapId, string? Ignored);

    public Result Classify(IReadOnlyList<InventoryChange> batch, TreasureContext context, DateTimeOffset now)
    {
        var gil = batch.Where(c => c.ItemId == LootRecord.GilItemId).Sum(c => c.Delta);
        var gained = batch.Where(c => c.ItemId != LootRecord.GilItemId && c.Delta > 0)
            .GroupBy(c => (c.ItemId, c.Hq)).Select(g => (g.Key.ItemId, g.Key.Hq, Qty: g.Sum(x => x.Delta))).ToList();
        var lost = batch.Any(c => c.ItemId != LootRecord.GilItemId && c.Delta < 0);

        // Teleport fee: gil out, nothing else, soon after a Kitty Express teleport, no more than the listed fee.
        if (gil < 0 && gained.Count == 0 && !lost && teleport is { } t && now <= t.Until && -gil <= t.Listed)
        {
            teleport = null;
            lastSpend = now;
            return new Result([], -gil, t.MapId, null);
        }
        if (gil < 0) lastSpend = now;

        if (!context.Active) return new Result([], null, null, null);
        if (gained.Count > 0 && (gil < 0 || now - lastSpend <= SpendQuietTime)) return new Result([], null, null, "looks like a purchase");
        if (gil > 0 && lost) return new Result([], null, null, "looks like a vendor sale");

        var loot = gained.Select(g => new DetectedLoot(g.ItemId, g.Hq, g.Qty, context.MapId, context.InDungeon)).ToList();
        if (gil > 0) loot.Insert(0, new DetectedLoot(LootRecord.GilItemId, false, gil, context.MapId, context.InDungeon));
        return new Result(loot, null, null, null);
    }
}
