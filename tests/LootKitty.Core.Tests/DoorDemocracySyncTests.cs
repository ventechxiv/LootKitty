using LootKitty.Core.Dungeon;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class DoorDemocracySyncTests
{
    [Fact]
    public void Eight_clients_vote_and_agree_on_the_winner_and_outcome()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), "Nyxxie@Lamia");
        var net = new SimNetwork();
        net.Join("Nyxxie", import: SessionSnapshot.From(engine.Data));
        foreach (var n in new[] { "Zoey", "Lily", "Moogle", "Kupo", "Tataru", "Alpha", "Omega" }) net.Join(n);
        net.Settle();
        var host = net.Clients[0];
        Assert.True(host.Actions.Advance().Ok);
        net.Settle();
        Assert.True(host.Actions.SetState(SessionState.InsideTreasureDungeon, true, "test").Ok);
        net.Settle();

        var id = Guid.NewGuid();
        Assert.False(net.Clients[1].Actions.OpenDecision(id, 1, Voting.TwoDoors, VotingMode.Majority, 30).Ok); // not the host
        Assert.True(host.Actions.OpenDecision(id, 1, Voting.ThreeDoors, VotingMode.Majority, 30).Ok);
        net.Settle();
        Assert.All(net.Clients, c => Assert.Equal(SessionState.DungeonDecision, c.Session.Data.State));

        for (var i = 0; i < net.Clients.Count; i++) Assert.True(net.Clients[i].Actions.CastVote(id, i < 5 ? 2 : 0).Ok);
        net.Clients[7].Actions.CastVote(id, 2); // changes their mind
        net.Settle();

        net.Clock.Advance(TimeSpan.FromSeconds(31));
        net.Clients[6].Actions.CastVote(id, 1); // too late: refused on every client
        net.Settle();

        foreach (var c in net.Clients)
        {
            var t = Voting.Tally(c.Session.Data.Decisions.Single(), net.Clock.Now);
            Assert.Equal([2, 0, 6], t.Counts);
            Assert.Equal(2, t.Winner);
            Assert.True(t.Closed);
        }

        Assert.True(host.Actions.RecordOutcome(id, 2, DecisionResult.Success, "Zoey@Lamia", false).Ok);
        net.Settle();
        Assert.All(net.Clients, c =>
        {
            Assert.Equal(SessionState.InsideTreasureDungeon, c.Session.Data.State);
            Assert.Equal("Zoey@Lamia", c.Session.Data.Decisions.Single().SelectorKey);
        });
        Assert.Single(net.Clients.Select(c => c.Fingerprint()).Distinct());
    }
}
