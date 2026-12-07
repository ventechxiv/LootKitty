using System.Text.Json.Nodes;
using LootKitty.Core.Dungeon;
using LootKitty.Core.Economy;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class EconomyTests
{
    private const string Me = "Nyxxie@Lamia";

    private static LootRecord Loot(uint item, long qty, ItemTrade trade = ItemTrade.Marketable, string player = Me, Guid? map = null, bool hq = false) => new()
    {
        Id = Guid.NewGuid(), PlayerKey = player, MapId = map, ItemId = item, ItemName = $"Item {item}", Quantity = qty, Hq = hq, Trade = trade,
        Source = EconomySource.Detected,
    };

    private static PriceLookup Prices(params (uint Id, long Price)[] prices) =>
        (id, _) => prices.FirstOrDefault(p => p.Id == id) is { Price: > 0 } p ? new PriceQuote(p.Price, "test") : null;

    // ---- Engine --------------------------------------------------------------------------------------------------

    [Fact]
    public void Loot_is_validated_and_can_be_corrected_and_removed()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddParticipant("Zoey", "Lamia", false, Me);
        Assert.False(engine.AddLoot(Loot(5, 0), Me).Ok);
        Assert.False(engine.AddLoot(Loot(5, 1, player: "Stranger@Lamia"), Me).Ok);
        Assert.False(engine.AddLoot(Loot(5, 1, player: Me), "Zoey@Lamia").Ok); // not theirs, not the host

        var r = Loot(5, 2);
        Assert.True(engine.AddLoot(r, Me).Ok);
        Assert.False(engine.AddLoot(r, Me).Ok); // same id
        Assert.True(engine.AddLoot(Loot(6, 1, player: "Zoey@Lamia"), Me).Ok); // host records for a player without LootKitty

        Assert.False(engine.CorrectLoot(r.Id, 3, null, false, null, "Zoey@Lamia").Ok);
        Assert.True(engine.CorrectLoot(r.Id, 3, 50_000, false, null, Me).Ok);
        Assert.Equal(EconomySource.Manual, engine.Data.Loot[0].Source);
        Assert.True(engine.CorrectLoot(r.Id, 3, 50_000, true, null, Me).Ok);
        Assert.True(engine.Data.Loot[0].Removed);
    }

    [Fact]
    public void Expenses_are_validated()
    {
        var (engine, _) = Fixtures.NewSession();
        Assert.False(engine.AddExpense(new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = Me, Amount = -1 }, Me).Ok);
        Assert.False(engine.AddExpense(new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = Me, Amount = 1, Note = new string('x', 81) }, Me).Ok);
        var e = new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = Me, Kind = ExpenseKind.Teleport, Amount = 999 };
        Assert.True(engine.AddExpense(e, Me).Ok);
        Assert.True(engine.CorrectExpense(e.Id, 800, "ticket", false, Me).Ok);
        Assert.Equal(800, engine.Data.Expenses.Single().Amount);
    }

    // ---- Detection -----------------------------------------------------------------------------------------------

    private static readonly DateTimeOffset T = Fixtures.T0;
    private static readonly Guid Map = Guid.NewGuid();
    private static readonly TreasureContext At = new(true, Map, false);

    [Fact]
    public void Items_and_gil_received_at_a_treasure_map_are_loot()
    {
        var d = new LootDetector();
        var r = d.Classify([new(LootRecord.GilItemId, false, 12_000), new(5, false, 2), new(5, false, 1), new(7, true, 1)], At, T);
        Assert.Equal(3, r.Loot.Count);
        Assert.Equal((LootRecord.GilItemId, 12_000L), (r.Loot[0].ItemId, r.Loot[0].Quantity));
        Assert.Equal(3, r.Loot.Single(l => l.ItemId == 5).Quantity);
        Assert.True(r.Loot.Single(l => l.ItemId == 7).Hq);
        Assert.All(r.Loot, l => Assert.Equal(Map, l.MapId));
    }

    [Fact]
    public void Nothing_counts_away_from_treasure_and_purchases_and_sales_are_ignored()
    {
        var d = new LootDetector();
        Assert.Empty(d.Classify([new(5, false, 1)], TreasureContext.None, T).Loot);
        var purchase = d.Classify([new(5, false, 1), new(LootRecord.GilItemId, false, -300)], At, T);
        Assert.Empty(purchase.Loot);
        Assert.Equal("looks like a purchase", purchase.Ignored);
        // The item arriving a frame after the gil left is still a purchase.
        Assert.Empty(d.Classify([new(5, false, 1)], At, T + TimeSpan.FromSeconds(1)).Loot);
        Assert.Single(d.Classify([new(5, false, 1)], At, T + TimeSpan.FromSeconds(10)).Loot);
        var sale = d.Classify([new(5, false, -1), new(LootRecord.GilItemId, false, 40)], At, T + TimeSpan.FromSeconds(20));
        Assert.Empty(sale.Loot);
        Assert.Equal("looks like a vendor sale", sale.Ignored);
    }

    [Fact]
    public void Teleport_cost_is_the_gil_actually_spent_after_a_Kitty_Express_teleport()
    {
        var d = new LootDetector();
        Assert.Null(d.Classify([new(LootRecord.GilItemId, false, -500)], TreasureContext.None, T).TeleportCost); // no teleport
        d.ArmTeleport(T, 999, Map);
        var r = d.Classify([new(LootRecord.GilItemId, false, -749)], TreasureContext.None, T + TimeSpan.FromSeconds(8));
        Assert.Equal(749, r.TeleportCost); // discounted: not the listed 999
        Assert.Equal(Map, r.TeleportMapId);
        Assert.Null(d.Classify([new(LootRecord.GilItemId, false, -749)], TreasureContext.None, T + TimeSpan.FromSeconds(9)).TeleportCost); // used up

        d.ArmTeleport(T, 999, Map);
        Assert.Null(d.Classify([new(LootRecord.GilItemId, false, -5000)], TreasureContext.None, T + TimeSpan.FromSeconds(5)).TeleportCost); // more than listed
        d.ArmTeleport(T, 999, Map);
        Assert.Null(d.Classify([new(LootRecord.GilItemId, false, -999)], TreasureContext.None, T + TimeSpan.FromSeconds(61)).TeleportCost); // too late
    }

    [Fact]
    public void Treasure_context_has_a_grace_period_for_loot_rolls()
    {
        var t = new TreasureContextTracker(TimeSpan.FromMinutes(3));
        Assert.False(t.Update(T, Map, false, false, false).Active);
        Assert.True(t.Update(T, Map, false, true, false).Active);
        var inside = t.Update(T + TimeSpan.FromMinutes(1), Map, true, false, false);
        Assert.True(inside.InDungeon);
        var after = t.Update(T + TimeSpan.FromMinutes(3), Guid.NewGuid(), false, false, false);
        Assert.True(after.Active);
        Assert.Equal(Map, after.MapId);
        Assert.False(after.InDungeon);
        Assert.False(t.Update(T + TimeSpan.FromMinutes(5), null, false, false, false).Active);
    }

    // ---- Prices --------------------------------------------------------------------------------------------------

    private const string Response = """
        {"itemIDs":[43557,2,99],"items":{
          "43557":{"itemID":43557,"lastUploadTime":1796605263414,"minPriceNQ":74521,"minPriceHQ":0,"listings":[],
            "recentHistory":[{"hq":false,"pricePerUnit":98000,"quantity":1,"timestamp":1796604735},
                             {"hq":false,"pricePerUnit":80000,"quantity":1,"timestamp":1796604000},
                             {"hq":false,"pricePerUnit":90000,"quantity":2,"timestamp":1796603000}]},
          "2":{"itemID":2,"lastUploadTime":1796605263414,"minPriceNQ":3,"minPriceHQ":0,"listings":[],"recentHistory":[]}},
         "dcName":"Aether","unresolvedItems":[99]}
        """;

    [Fact]
    public void Universalis_responses_are_read()
    {
        var items = UniversalisParser.Parse(JsonNode.Parse(Response), T);
        Assert.Equal(2, items.Count);
        var map = items[43557];
        Assert.Equal(74521, map.MinNq);
        Assert.Null(map.MinHq);
        Assert.Equal(3, map.Sales.Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796605263414), map.LastUpload);

        var single = UniversalisParser.Parse(JsonNode.Parse("""{"itemID":5,"minPriceNQ":10,"minPriceHQ":20,"recentHistory":[]}"""), T);
        Assert.Equal(20, single[5].MinHq);
        Assert.Empty(UniversalisParser.Parse(JsonNode.Parse("""{"error":"nope"}"""), T));
    }

    [Fact]
    public void Price_methods_manual_prices_and_hq_fallback()
    {
        var clock = new ManualClock(T);
        var book = new PriceBook(clock);
        book.SetMarket("Aether");
        book.Store(UniversalisParser.Parse(JsonNode.Parse(Response), T).Values);
        var none = new Dictionary<uint, long>();
        Assert.Equal(74521, book.Quote(43557, false, PriceMethod.LowestListing, none)!.UnitPrice);
        Assert.Equal(90000, book.Quote(43557, false, PriceMethod.RecentMedian, none)!.UnitPrice);
        Assert.Equal(89333, book.Quote(43557, false, PriceMethod.RecentAverage, none)!.UnitPrice);
        var hq = book.Quote(43557, true, PriceMethod.LowestListing, none)!;
        Assert.Equal(74521, hq.UnitPrice);
        Assert.Contains("NQ", hq.Basis);
        Assert.Null(book.Quote(2, false, PriceMethod.RecentMedian, none)); // no sales: unpriced, not zero
        Assert.Null(book.Quote(43557, false, PriceMethod.Manual, none));
        Assert.Equal(60000, book.Quote(43557, false, PriceMethod.LowestListing, new Dictionary<uint, long> { [43557] = 60000 })!.UnitPrice);
    }

    [Fact]
    public void Prices_are_cached_and_requests_are_limited()
    {
        var clock = new ManualClock(T);
        var book = new PriceBook(clock);
        book.SetMarket("Lamia");
        Assert.Equal([5u, 6u], book.TakeStale([5, 6, 5]));
        Assert.Empty(book.TakeStale([5, 6])); // asked recently
        book.Store([new MarketItem(5, 10, null, [], null, T)]);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal([6u], book.TakeStale([5, 6])); // 5 is fresh, 6 failed and may be retried
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Contains(5u, book.TakeStale([5]));
        Assert.Equal(100, book.TakeStale(Enumerable.Range(1000, 250).Select(i => (uint)i)).Count);
        book.SetMarket("Aether");
        Assert.Equal(0, book.Count);
    }

    // ---- Profit --------------------------------------------------------------------------------------------------

    private static (SessionEngine Engine, ManualClock Clock, Guid Map1, Guid Map2) Night()
    {
        var (engine, clock) = Fixtures.NewSession();
        engine.AddParticipant("Zoey", "Lamia", false, Me);
        var m1 = engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), Me).Id;
        var m2 = engine.AddMap("Zoey", 27, "Loboskin", Fixtures.Heritage(), Me).Id;
        engine.AddLoot(Loot(LootRecord.GilItemId, 20_000, ItemTrade.Gil, map: m1), Me);
        engine.AddLoot(Loot(100, 2, map: m1), Me); // 2 × 5,000
        engine.AddLoot(Loot(101, 1, ItemTrade.Untradable, map: m1), Me);
        engine.AddLoot(Loot(102, 1, map: m2, player: "Zoey@Lamia"), Me); // no price
        var sold = Loot(103, 1, map: m2, player: "Zoey@Lamia");
        sold.SoldFor = 30_000;
        engine.AddLoot(sold, Me);
        var removed = Loot(100, 50, map: m2);
        removed.Removed = true;
        engine.AddLoot(removed, Me);
        engine.AddExpense(new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = Me, MapId = m1, Kind = ExpenseKind.MapPurchase, Amount = 8_000 }, Me);
        engine.AddExpense(new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = Me, Kind = ExpenseKind.Teleport, Amount = 500 }, Me);
        return (engine, clock, m1, m2);
    }

    [Fact]
    public void Profit_separates_realized_gil_from_estimates()
    {
        var (engine, clock, m1, _) = Night();
        clock.Advance(TimeSpan.FromHours(2));
        var r = ProfitCalculator.Build(engine.Data, engine.AllLoot, engine.AllExpenses, Prices((100, 5_000), (103, 99_999)), clock.GetUtcNow());
        var t = r.Total;
        Assert.Equal(20_000, t.DirectGil);
        Assert.Equal(30_000, t.Sales); // the sale wins over the market price
        Assert.Equal(10_000, t.EstimatedValue);
        Assert.Equal(8_500, t.Costs);
        Assert.Equal(41_500, t.Realized);
        Assert.Equal(51_500, t.EstimatedNet);
        Assert.Equal(1, t.Unpriced);
        Assert.Equal(1, t.NotValued);
        Assert.Equal(25_750, r.EstimatedPerHour);

        var me = r.Players.Single(p => p.Key == Me);
        Assert.Equal(20_000 + 10_000 - 8_500, me.EstimatedNet);
        Assert.Equal(20_000 + 10_000 - 8_000, r.Maps.Single(m => m.Key == m1.ToString()).EstimatedNet);
        Assert.Equal(30_000, r.MapTypes.Single(m => m.Key == "Loboskin").EstimatedNet);
        Assert.Equal(30_000, r.TopDrops[0].Value);
    }

    [Fact]
    public void Short_sessions_have_no_hourly_rate()
    {
        var (engine, clock, _, _) = Night();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(ProfitCalculator.Build(engine.Data, engine.AllLoot, engine.AllExpenses, Prices(), clock.GetUtcNow()).EstimatedPerHour);
    }

    // ---- Leaderboards and recap ----------------------------------------------------------------------------------

    private static SessionData DoorNight(DateTimeOffset started)
    {
        var (engine, clock) = Fixtures.NewSession();
        engine.Data.StartedUtc = started;
        engine.AddParticipant("Zoey", "Lamia", false, Me);
        for (var i = 0; i < 4; i++)
        {
            var map = engine.AddMap(i % 2 == 0 ? "Nyxxie" : "Zoey", 28, i < 2 ? "Br'aaxskin" : "Loboskin", Fixtures.Heritage(), Me);
            engine.SetMapStatus(map.Id, MapStatus.Completed, Me);
            var id = Guid.NewGuid();
            engine.Data.CurrentEntryId = map.Id;
            engine.OpenDecision(id, 1, Voting.TwoDoors, VotingMode.Majority, 0, Me);
            engine.RecordOutcome(id, 0, i == 3 ? DecisionResult.Failure : DecisionResult.Success, i < 3 ? Me : "Zoey@Lamia", false, Me);
            clock.Advance(TimeSpan.FromMinutes(5));
        }
        engine.AddLoot(Loot(LootRecord.GilItemId, 5_000, ItemTrade.Gil), Me);
        engine.AddLoot(Loot(LootRecord.GilItemId, 9_000, ItemTrade.Gil, player: "Zoey@Lamia"), Me);
        return engine.Data;
    }

    [Fact]
    public void Leaderboards_respect_samples_exclusions_and_filters()
    {
        var night = DoorNight(Fixtures.T0);
        var none = new HashSet<string>();
        var rate = Leaderboards.Build([night], BoardCategory.DoorRate, new(), Prices(), none, Fixtures.T0);
        Assert.Equal(Me, Assert.Single(rate).Key); // Zoey has 1 door: below the minimum sample
        Assert.Equal(3, rate[0].Sample);

        var gil = Leaderboards.Build([night, DoorNight(Fixtures.T0.AddDays(-1))], BoardCategory.DirectGil, new(), Prices(), none, Fixtures.T0);
        Assert.Equal(("Zoey@Lamia", 18_000d), (gil[0].Key, gil[0].Value));
        Assert.DoesNotContain(Leaderboards.Build([night], BoardCategory.DirectGil, new(), Prices(), new HashSet<string> { "Zoey@Lamia" }, Fixtures.T0), r => r.Key == "Zoey@Lamia");

        var maps = Leaderboards.Build([night], BoardCategory.MapsCompleted, new BoardFilter("Loboskin"), Prices(), none, Fixtures.T0);
        Assert.All(maps, r => Assert.Equal(1, r.Value));
        Assert.Equal(1, maps[0].Rank);
        Assert.Equal(1, maps[1].Rank); // a tie shares the rank

        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero); // a Wednesday
        Assert.True(Leaderboards.InPeriod(DoorNight(new(2026, 12, 7, 20, 0, 0, TimeSpan.Zero)), BoardPeriod.ThisWeek, now));
        Assert.False(Leaderboards.InPeriod(DoorNight(new(2026, 12, 6, 20, 0, 0, TimeSpan.Zero)), BoardPeriod.ThisWeek, now));
        Assert.True(Leaderboards.InPeriod(DoorNight(new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero)), BoardPeriod.ThisMonth, now));
    }

    [Fact]
    public void Recap_reports_what_happened_and_respects_settings()
    {
        var night = DoorNight(Fixtures.T0);
        night.LostKittyIncidents.Add(new LostKittyRecord("Zoey@Lamia", "Zoey", LostKitty.IncidentKind.WrongZone, 1, Fixtures.T0, 200));
        night.LostKittyIncidents.Add(new LostKittyRecord("Zoey@Lamia", "Zoey", LostKitty.IncidentKind.WrongZone, 2, Fixtures.T0, 200));
        night.LostKittyIncidents.Add(new LostKittyRecord("Zoey@Lamia", "Zoey", LostKitty.IncidentKind.WrongInstance, 3, Fixtures.T0, 200));
        var report = ProfitCalculator.Build(night, night.Loot, night.Expenses, Prices(), Fixtures.T0.AddHours(1));
        var none = new HashSet<string>();

        var text = Recap.Build(night, report, none, new RecapOptions(true, true, true, "test prices"), Fixtures.T0);
        Assert.StartsWith("LOOTKITTY — MAP NIGHT RECAP", text);
        Assert.Contains("Maps completed: 4", text);
        Assert.Contains("Estimated net profit: 14,000 gil", text);
        Assert.Contains("Lucky Kitty: Nyxxie", text);
        Assert.Contains("Gil Gremlin: Zoey", text);
        Assert.Contains("Lost Kitty: Zoey", text);
        Assert.Contains("relieved of navigation privileges", text);
        Assert.Contains(LuckStats.Disclaimer, text);

        var plain = Recap.Build(night, report, new HashSet<string> { "Zoey@Lamia" }, new RecapOptions(false, false, true, ""), Fixtures.T0);
        Assert.DoesNotContain("Lost Kitty:", plain);
        Assert.DoesNotContain("navigation", plain);
        Assert.DoesNotContain("Gil Gremlin", plain);
        Assert.Contains("Best door record: Nyxxie", plain);
    }
}
