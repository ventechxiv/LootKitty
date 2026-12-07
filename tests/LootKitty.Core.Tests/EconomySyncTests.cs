using LootKitty.Core.Economy;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class EconomySyncTests
{
    private static LootRecord Gil(string player, long amount) => new()
    {
        Id = Guid.NewGuid(), PlayerKey = player, ItemId = LootRecord.GilItemId, ItemName = "Gil", Quantity = amount, Trade = ItemTrade.Gil,
        Source = EconomySource.Detected, Utc = Fixtures.T0,
    };

    [Fact]
    public void Shared_loot_is_the_same_everywhere_and_private_loot_stays_home_until_shared()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), "Nyxxie@Lamia");
        var net = new SimNetwork();
        net.Join("Nyxxie", import: SessionSnapshot.From(engine.Data));
        foreach (var n in new[] { "Zoey", "Lily", "Moogle", "Kupo", "Tataru", "Alpha", "Omega" }) net.Join(n);
        net.Settle();

        // Everyone shares their own gil, twice over a flaky moment: still one record each.
        for (var i = 0; i < net.Clients.Count; i++)
            Assert.True(net.Clients[i].Actions.RecordLoot(Gil($"{net.Clients[i].Name}@Lamia", 1000 * (i + 1)), share: true).Ok);
        net.Settle();
        Assert.All(net.Clients, c => Assert.Equal(8, c.Session.Data.Loot.Count));

        // Zoey keeps hers private: nobody else sees it.
        var zoey = net.Clients[1];
        var secret = Gil("Zoey@Lamia", 77_777);
        Assert.True(zoey.Actions.RecordLoot(secret, share: false).Ok);
        net.Settle();
        Assert.Single(zoey.Session.Data.PrivateLoot);
        Assert.All(net.Clients.Where(c => c != zoey), c => Assert.DoesNotContain(c.Session.Data.Loot, r => r.Id == secret.Id));
        Assert.Single(net.Clients.Select(c => c.Fingerprint()).Distinct()); // private records aren't shared state

        // Not hers to record or correct.
        Assert.False(zoey.Actions.RecordLoot(Gil("Lily@Lamia", 5), share: true).Ok);
        var lilys = net.Clients[2].Session.Data.Loot.Single(r => r.PlayerKey == "Lily@Lamia");
        Assert.False(zoey.Actions.CorrectLoot(lilys.Id, 1, null, true, null).Ok);

        // She turns sharing on: the record is published once and leaves her private list.
        while (zoey.Actions.PublishOnePrivate()) net.Settle();
        net.Settle();
        Assert.Empty(zoey.Session.Data.PrivateLoot);
        Assert.All(net.Clients, c => Assert.Contains(c.Session.Data.Loot, r => r.Id == secret.Id && r.Utc == Fixtures.T0));

        // The host corrects someone's record; every client agrees.
        var host = net.Clients[0];
        Assert.True(host.Actions.CorrectLoot(lilys.Id, 2500, null, false, null).Ok);
        Assert.True(host.Actions.RecordExpense(new ExpenseRecord { Id = Guid.NewGuid(), PlayerKey = "Nyxxie@Lamia", Kind = ExpenseKind.Teleport, Amount = 812 }, share: true).Ok);
        net.Settle();
        Assert.All(net.Clients, c => Assert.Equal(2500, c.Session.Data.Loot.Single(r => r.Id == lilys.Id).Quantity));
        Assert.Single(net.Clients.Select(c => c.Fingerprint()).Distinct());

        var totals = net.Clients.Select(c => ProfitCalculator.Build(c.Session.Data, c.Session.Data.Loot, c.Session.Data.Expenses, (_, _) => null, Fixtures.T0).Total.EstimatedNet).Distinct();
        Assert.Equal(1000 + 77_777 + 2500 + 4000 + 5000 + 6000 + 7000 + 8000 + 2000 - 812, Assert.Single(totals));
    }
}
