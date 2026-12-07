using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Economy;

/// <summary>
/// Money for one group of records (a player, a map, a map type…). Realized = gil actually received (direct gil and
/// recorded sales) minus costs. Estimated adds the market value of unsold marketable items, which is a guess, not gil.
/// </summary>
public sealed record ProfitLine(
    string Key,
    string Label,
    long DirectGil,
    long Sales,
    long EstimatedValue,
    long MapCosts,
    long TeleportCosts,
    long OtherCosts,
    int Items,
    int Unpriced,
    int NotValued)
{
    public long Costs => MapCosts + TeleportCosts + OtherCosts;
    public long Realized => DirectGil + Sales - Costs;
    public long EstimatedNet => DirectGil + Sales + EstimatedValue - Costs;
}

public sealed record ValuedDrop(LootRecord Record, long Value, string Basis);

public sealed record ProfitReport(
    ProfitLine Total,
    IReadOnlyList<ProfitLine> Players,
    IReadOnlyList<ProfitLine> Maps,
    IReadOnlyList<ProfitLine> MapTypes,
    /// <summary>Loot received inside treasure dungeons, per map.</summary>
    IReadOnlyList<ProfitLine> Dungeons,
    IReadOnlyList<ValuedDrop> TopDrops,
    TimeSpan Duration,
    /// <summary>Estimated net per hour; null for sessions under 10 minutes.</summary>
    long? EstimatedPerHour)
{
    public int MapsCompleted { get; init; }
    public long? EstimatedPerMap => MapsCompleted == 0 ? null : Total.EstimatedNet / MapsCompleted;
}

public static class ProfitCalculator
{
    public static readonly TimeSpan MinDurationForRate = TimeSpan.FromMinutes(10);

    /// <summary>Value of one record: gil, a recorded sale, or quantity × the market price (null = no price).</summary>
    public static (long? Value, string Basis) Value(LootRecord r, PriceLookup price)
    {
        if (r.IsGil) return (r.Quantity, "gil");
        if (r.SoldFor is { } sold) return (sold, "sold");
        if (r.Trade != ItemTrade.Marketable) return (null, r.Trade == ItemTrade.Untradable ? "untradable" : "not on the market board");
        return price(r.ItemId, r.Hq) is { } q ? (q.UnitPrice * r.Quantity, q.Basis) : (null, "no price yet");
    }

    public static ProfitLine Line(string key, string label, IEnumerable<LootRecord> loot, IEnumerable<ExpenseRecord> costs, PriceLookup price)
    {
        long gil = 0, sales = 0, estimated = 0;
        int items = 0, unpriced = 0, notValued = 0;
        foreach (var r in loot.Where(r => !r.Removed))
        {
            if (r.IsGil)
            {
                gil += r.Quantity;
                continue;
            }
            items++;
            if (r.SoldFor is { } sold)
            {
                sales += sold;
                continue;
            }
            if (r.Trade != ItemTrade.Marketable)
            {
                notValued++;
                continue;
            }
            if (price(r.ItemId, r.Hq) is { } q) estimated += q.UnitPrice * r.Quantity;
            else unpriced++;
        }
        var live = costs.Where(c => !c.Removed).ToList();
        return new ProfitLine(key, label, gil, sales, estimated,
            live.Where(c => c.Kind == ExpenseKind.MapPurchase).Sum(c => c.Amount),
            live.Where(c => c.Kind == ExpenseKind.Teleport).Sum(c => c.Amount),
            live.Where(c => c.Kind == ExpenseKind.Other).Sum(c => c.Amount),
            items, unpriced, notValued);
    }

    public static string MapLabel(QueueEntry? e) => e is null ? "Not tied to a map" : $"{e.Owner} · {e.MapType}";

    /// <param name="loot">Usually <c>SessionEngine.AllLoot</c> (shared and this PC's private records).</param>
    public static ProfitReport Build(SessionData d, IEnumerable<LootRecord> loot, IEnumerable<ExpenseRecord> costs, PriceLookup price, DateTimeOffset now)
    {
        var l = loot.Where(r => !r.Removed).ToList();
        var c = costs.Where(x => !x.Removed).ToList();
        var maps = d.Queue.ToDictionary(e => e.Id);
        QueueEntry? Map(Guid? id) => id is { } g ? maps.GetValueOrDefault(g) : null;
        string Name(string key) => d.Participants.FirstOrDefault(p => p.Key == key)?.Name ?? key.Split('@')[0];

        var players = l.Select(r => r.PlayerKey).Concat(c.Select(x => x.PlayerKey)).Distinct()
            .Select(k => Line(k, Name(k), l.Where(r => r.PlayerKey == k), c.Where(x => x.PlayerKey == k), price))
            .OrderByDescending(p => p.EstimatedNet).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();

        var mapLines = l.Select(r => r.MapId).Concat(c.Select(x => x.MapId)).Distinct()
            .Select(id => Line(id?.ToString() ?? "", MapLabel(Map(id)), l.Where(r => r.MapId == id), c.Where(x => x.MapId == id), price))
            .OrderByDescending(p => p.EstimatedNet).ToList();

        string TypeOf(Guid? id) => Map(id)?.MapType is { Length: > 0 } t ? t : "Not tied to a map";
        var types = l.Select(r => TypeOf(r.MapId)).Concat(c.Select(x => TypeOf(x.MapId))).Distinct()
            .Select(t => Line(t, t, l.Where(r => TypeOf(r.MapId) == t), c.Where(x => TypeOf(x.MapId) == t), price))
            .OrderByDescending(p => p.EstimatedNet).ToList();

        var dungeons = l.Where(r => r.InDungeon).GroupBy(r => r.MapId)
            .Select(g => Line(g.Key?.ToString() ?? "", MapLabel(Map(g.Key)), g, [], price))
            .OrderByDescending(p => p.EstimatedNet).ToList();

        var drops = l.Where(r => !r.IsGil)
            .Select(r => (r, v: Value(r, price)))
            .Where(x => x.v.Value is > 0)
            .Select(x => new ValuedDrop(x.r, x.v.Value!.Value, x.v.Basis))
            .OrderByDescending(x => x.Value).ThenBy(x => x.Record.Id).Take(10).ToList();

        var duration = d.Duration(now);
        var total = Line("total", "Everyone", l, c, price);
        long? perHour = duration >= MinDurationForRate ? (long)(total.EstimatedNet / duration.TotalHours) : null;
        return new ProfitReport(total, players, mapLines, types, dungeons, drops, duration, perHour)
        {
            MapsCompleted = d.Queue.Count(e => e.Status == MapStatus.Completed),
        };
    }

    /// <summary>"1,234,567 gil"; negative with a minus sign.</summary>
    public static string Gil(long amount) => amount.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " gil";
}
