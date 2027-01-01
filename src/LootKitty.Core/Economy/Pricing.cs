using System.Text.Json.Nodes;

namespace LootKitty.Core.Economy;

/// <summary>How an item's market value is estimated.</summary>
public enum PriceMethod
{
    /// <summary>Cheapest current listing.</summary>
    LowestListing,
    /// <summary>Median price per unit of the recent sales.</summary>
    RecentMedian,
    /// <summary>Average price per unit of the recent sales.</summary>
    RecentAverage,
    /// <summary>Only prices the player typed in.</summary>
    Manual,
}

/// <summary>Whose market: the player's home world, or its whole data center.</summary>
public enum PriceScope
{
    World,
    DataCenter,
}

public sealed record MarketSale(long PricePerUnit, int Quantity, bool Hq, DateTimeOffset Utc);

/// <summary>One item's market data as Universalis returned it.</summary>
public sealed record MarketItem(
    uint ItemId,
    long? MinNq,
    long? MinHq,
    IReadOnlyList<MarketSale> Sales,
    DateTimeOffset? LastUpload,
    DateTimeOffset FetchedUtc);

/// <summary>A unit price and where it came from (shown next to every estimate).</summary>
public sealed record PriceQuote(long UnitPrice, string Basis);

public delegate PriceQuote? PriceLookup(uint itemId, bool hq);

/// <summary>
/// Reads Universalis market board responses (<c>GET https://universalis.app/api/v2/{world or data center}/{ids}</c>).
/// Verified 2026-12-07 against live responses: a request for several ids returns <c>{ itemIDs, items: { "id": … },
/// unresolvedItems, worldName | dcName }</c>; each item has <c>itemID</c>, <c>lastUploadTime</c> (ms), <c>listings</c>,
/// <c>recentHistory</c> (<c>pricePerUnit</c>, <c>quantity</c>, <c>hq</c>, <c>timestamp</c> in s), <c>minPriceNQ</c>,
/// <c>minPriceHQ</c> (0 when there is no listing). A single id returns the item itself at the top level.
/// Rate limit (docs.universalis.app): 25 requests/s, 8 simultaneous connections per IP; LootKitty stays far below.
/// </summary>
public static class UniversalisParser
{
    public const int MaxIdsPerRequest = 100;

    public static Dictionary<uint, MarketItem> Parse(JsonNode? root, DateTimeOffset fetched)
    {
        var result = new Dictionary<uint, MarketItem>();
        if (root is not JsonObject o) return result;
        if (o["items"] is JsonObject items)
        {
            foreach (var (_, node) in items)
                if (ParseItem(node as JsonObject, fetched) is { } m) result[m.ItemId] = m;
        }
        else if (ParseItem(o, fetched) is { } single)
        {
            result[single.ItemId] = single;
        }
        return result;
    }

    private static MarketItem? ParseItem(JsonObject? o, DateTimeOffset fetched)
    {
        if (o?["itemID"] is not JsonValue idValue || !idValue.TryGetValue<long>(out var id) || id <= 0) return null;
        long? Price(string name) => o[name] is JsonValue v && v.TryGetValue<double>(out var p) && p > 0 ? (long)Math.Round(p) : null;
        var sales = new List<MarketSale>();
        foreach (var s in (o["recentHistory"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (s["pricePerUnit"] is not JsonValue pv || !pv.TryGetValue<double>(out var price) || price <= 0) continue;
            var qty = s["quantity"] is JsonValue qv && qv.TryGetValue<int>(out var q) ? q : 1;
            var hq = s["hq"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h;
            var ts = s["timestamp"] is JsonValue tv && tv.TryGetValue<long>(out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : fetched;
            sales.Add(new MarketSale((long)Math.Round(price), Math.Max(1, qty), hq, ts));
        }
        DateTimeOffset? upload = o["lastUploadTime"] is JsonValue uv && uv.TryGetValue<long>(out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return new MarketItem((uint)id, Price("minPriceNQ"), Price("minPriceHQ"), sales, upload, fetched);
    }
}

/// <summary>
/// Cached market data for one market (a world or a data center). Never more than one request per item per
/// <see cref="Fresh"/>; failed items wait <see cref="RetryAfter"/>.
/// </summary>
public sealed class PriceBook(TimeProvider clock)
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    public const int MinSalesForStats = 1;

    private readonly Dictionary<uint, MarketItem> items = [];
    private readonly Dictionary<uint, DateTimeOffset> requested = [];

    /// <summary>World or data center name the cached prices belong to; changing it empties the cache.</summary>
    public string Market { get; private set; } = "";

    public int Count => items.Count;

    public void SetMarket(string market)
    {
        if (market == Market) return;
        Market = market;
        items.Clear();
        requested.Clear();
    }

    public void Store(IEnumerable<MarketItem> fetched)
    {
        foreach (var m in fetched) items[m.ItemId] = m;
    }

    /// <summary>Items to fetch now (unknown or older than <see cref="Fresh"/>, not asked recently), at most one request's worth. Marks them asked.</summary>
    public IReadOnlyList<uint> TakeStale(IEnumerable<uint> wanted)
    {
        var now = clock.GetUtcNow();
        var list = wanted.Distinct()
            .Where(id => !(items.TryGetValue(id, out var m) && now - m.FetchedUtc < Fresh))
            .Where(id => !(requested.TryGetValue(id, out var at) && now - at < RetryAfter))
            .Take(UniversalisParser.MaxIdsPerRequest)
            .ToList();
        foreach (var id in list) requested[id] = now;
        return list;
    }

    /// <summary>The request failed: these may be asked for again as soon as the caller's own wait is over.</summary>
    public void Failed(IEnumerable<uint> ids)
    {
        foreach (var id in ids) requested.Remove(id);
    }

    public MarketItem? Get(uint itemId) => items.GetValueOrDefault(itemId);

    /// <summary>
    /// Unit price for one item. A manual price always wins. HQ items use HQ data, falling back to NQ (said in the basis).
    /// Null: no price (counted as "unpriced", never as zero).
    /// </summary>
    public PriceQuote? Quote(uint itemId, bool hq, PriceMethod method, IReadOnlyDictionary<uint, long> manual)
    {
        if (manual.TryGetValue(itemId, out var typed) && typed > 0) return new PriceQuote(typed, "your price");
        if (method == PriceMethod.Manual || !items.TryGetValue(itemId, out var m)) return null;
        return Quote(m, hq, method) ?? (hq ? Quote(m, false, method) is { } nq ? nq with { Basis = nq.Basis + ", NQ" } : null : null);
    }

    private static PriceQuote? Quote(MarketItem m, bool hq, PriceMethod method)
    {
        switch (method)
        {
            case PriceMethod.LowestListing:
                return (hq ? m.MinHq : m.MinNq) is { } min ? new PriceQuote(min, "lowest listing") : null;
            case PriceMethod.RecentMedian:
            case PriceMethod.RecentAverage:
                var prices = m.Sales.Where(s => s.Hq == hq).Select(s => s.PricePerUnit).Order().ToList();
                if (prices.Count < MinSalesForStats) return null;
                if (method == PriceMethod.RecentAverage)
                    return new PriceQuote((long)Math.Round(prices.Average()), $"average of {prices.Count} sales");
                var mid = prices.Count / 2;
                var median = prices.Count % 2 == 1 ? prices[mid] : (long)Math.Round((prices[mid - 1] + prices[mid]) / 2.0);
                return new PriceQuote(median, $"median of {prices.Count} sales");
            default:
                return null;
        }
    }

    public static string Label(PriceMethod m) => m switch
    {
        PriceMethod.LowestListing => "Lowest listing",
        PriceMethod.RecentMedian => "Recent sales (median)",
        PriceMethod.RecentAverage => "Recent sales (average)",
        _ => "My own prices only",
    };
}

/// <summary>How long to wait before asking a price service again after it failed: doubling from 3 s up to 5 min, or
/// what the service asked for (HTTP Retry-After) if that is longer.</summary>
public static class RetryDelay
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Max = TimeSpan.FromMinutes(5);

    public static TimeSpan After(int failures, TimeSpan? retryAfter = null)
    {
        var doubled = failures <= 0 ? First : TimeSpan.FromSeconds(Math.Min(Max.TotalSeconds, First.TotalSeconds * Math.Pow(2, Math.Min(failures, 20))));
        var wanted = retryAfter is { } r && r > doubled ? r : doubled;
        return wanted > Max ? Max : wanted;
    }
}
