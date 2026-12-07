namespace LootKitty.Core.Economy;

/// <summary>Where a record came from: read from the game, or typed/corrected by a player.</summary>
public enum EconomySource
{
    Detected,
    Manual,
}

/// <summary>How an item counts for profit. Decided from game data (<c>Item.IsUntradable</c>, <c>Item.ItemSearchCategory</c>).</summary>
public enum ItemTrade
{
    /// <summary>Gil itself (item 1): a direct reward, always realized.</summary>
    Gil,
    /// <summary>Can be sold on the market board: valued with market prices.</summary>
    Marketable,
    /// <summary>Tradable but not on the market board (no search category): counted, not valued.</summary>
    NotMarketable,
    /// <summary>Can't be traded: counted separately, never valued.</summary>
    Untradable,
}

public enum ExpenseKind
{
    /// <summary>What the owner paid for the map (typed by the player).</summary>
    MapPurchase,
    /// <summary>Teleport fee actually paid (the gil change after a Kitty Express teleport), or typed.</summary>
    Teleport,
    Other,
}

/// <summary>
/// An item (or gil) a player actually received. Items that only appeared in the loot list are never recorded: records come
/// from the player's own inventory changes, or from the player typing them.
/// </summary>
public sealed class LootRecord
{
    public const uint GilItemId = 1;

    public Guid Id { get; set; }
    /// <summary>"Name@World" of the player who received it.</summary>
    public string PlayerKey { get; set; } = "";
    /// <summary>Queue entry the loot came from; null when it couldn't be tied to a map.</summary>
    public Guid? MapId { get; set; }
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = "";
    /// <summary>Number of items, or the gil amount for <see cref="ItemTrade.Gil"/>.</summary>
    public long Quantity { get; set; }
    public bool Hq { get; set; }
    public ItemTrade Trade { get; set; }
    /// <summary>True when received inside a treasure dungeon (profit per dungeon).</summary>
    public bool InDungeon { get; set; }
    /// <summary>Gil actually received for it on the market or from a vendor (all of it), when the player records a sale.</summary>
    public long? SoldFor { get; set; }
    public EconomySource Source { get; set; }
    public DateTimeOffset Utc { get; set; }
    /// <summary>Removed by a correction (wrongly detected); kept so the removal syncs and can be undone.</summary>
    public bool Removed { get; set; }

    public bool IsGil => Trade == ItemTrade.Gil;
}

public sealed class ExpenseRecord
{
    public Guid Id { get; set; }
    public string PlayerKey { get; set; } = "";
    public Guid? MapId { get; set; }
    public ExpenseKind Kind { get; set; }
    public long Amount { get; set; }
    public string Note { get; set; } = "";
    public EconomySource Source { get; set; }
    public DateTimeOffset Utc { get; set; }
    public bool Removed { get; set; }
}

public static class EconomyLimits
{
    public const int MaxLoot = 3000;
    public const int MaxExpenses = 1000;
    public const long MaxAmount = 999_999_999;
    public const int MaxNameLength = 64;
    public const int MaxNoteLength = 80;
}
