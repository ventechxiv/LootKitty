using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

/// <summary>Eight simulated LootKitty clients against the in-memory relay: duplicates, delays, reordering, drops, migration.</summary>
public class MultiClientSyncTests
{
    private static readonly string[] Names = ["Nyxxie", "Zoey", "Lily", "Moogle", "Kupo", "Tataru", "Alpha", "Omega"];
    private static readonly TreasureRank Braax = new(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);

    private static TreasureLocation Spot(int index) => new(1191, 50, "Heritage Found", 20 + index, 20, index, LocationConfidence.Confirmed);

    /// <summary>The host's local session, with one hand-added player and one map, shared on creation.</summary>
    private static SessionSnapshot HostLocalSession()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddParticipant("Astraea", "Lamia", hasPlugin: false, "Nyxxie@Lamia");
        engine.AddMap("Astraea", 28, "Br'aaxskin", Spot(0), "Nyxxie@Lamia");
        return SessionSnapshot.From(engine.Data);
    }

    private static SimNetwork EightPlayers(int seed = 0, bool chaos = false, int count = 8)
    {
        var net = new SimNetwork(seed, chaos);
        net.Join(Names[0], import: HostLocalSession());
        for (var i = 1; i < count; i++) net.Join(Names[i]);
        return net;
    }

    private static void AssertConverged(SimNetwork net)
    {
        var online = net.Clients.Where(c => c.Session.Status == SyncStatus.Online).ToList();
        Assert.NotEmpty(online);
        foreach (var c in online)
        {
            Assert.Equal(net.Relay.Seq, c.Session.Info.LastSeq);
            Assert.Equal(online[0].Fingerprint(), c.Fingerprint());
        }
    }

    [Fact]
    public void Host_shares_local_session_and_seven_players_join()
    {
        var net = EightPlayers(count: 7);
        AssertConverged(net);
        var d = net.Clients[3].Session.Data;
        Assert.True(d.Imported);
        Assert.Equal("m1", d.HostMemberId);
        Assert.Equal(8, d.Participants.Count); // 7 members + Astraea (hand-added by the host)
        Assert.Contains(d.Participants, p => p.Key == "Astraea@Lamia" && p.MemberId is null);
        Assert.Single(d.Queue);
        Assert.True(net.Clients[0].Session.IsHost);
        Assert.False(net.Clients[3].Session.IsHost);
        Assert.Equal("Moogle@Lamia", d.Participants.Single(p => p.IsLocalPlayer).Key);
    }

    [Fact]
    public void Ninth_player_is_refused()
    {
        var net = EightPlayers(count: 7);
        var full = net.Join("Late");
        Assert.Equal(SyncStatus.Closed, full.Session.Status);
        Assert.Contains("full", full.Session.CloseReason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Full_map_night_converges_under_reordering_and_duplicates(int seed)
    {
        var net = EightPlayers(seed, chaos: true, count: 7);
        var host = net.Clients[0];

        // Everyone's held map is picked up by auto-fill; twice each (as the 1 s tick would) before the relay answers.
        foreach (var c in net.Clients)
        {
            c.HoldOutgoing = true;
            MapAutoFill.OnMapHeld(c.Session.Data, c.Actions, c.Name, Braax, Spot(net.Clients.IndexOf(c) + 1));
            MapAutoFill.OnMapHeld(c.Session.Data, c.Actions, c.Name, Braax, Spot(net.Clients.IndexOf(c) + 1));
        }
        foreach (var c in net.Clients) c.ReleaseHeld();
        net.Settle();
        AssertConverged(net);
        Assert.Equal(8, host.Session.Data.Queue.Count); // 7 own maps + Astraea's, none twice

        Assert.True(host.Actions.SetMode(QueueMode.RoundRobin).Ok);
        net.Settle();
        for (var i = 0; i < 8; i++)
        {
            Assert.True(host.Actions.Advance().Ok);
            net.Settle();
            var current = host.Session.Engine.CurrentEntry!;
            // The owner marks their map done (as they would after the coffer).
            var owner = net.Clients.FirstOrDefault(c => c.Name == current.Owner) ?? host;
            Assert.True(owner.Actions.SetMapStatus(current.Id, MapStatus.Completed).Ok);
            net.Clock.Advance(TimeSpan.FromMinutes(3));
            net.Settle();
            AssertConverged(net);
        }
        Assert.All(host.Session.Data.Queue, e => Assert.Equal(MapStatus.Completed, e.Status));
        Assert.Equal(8, host.Session.Data.Queue.Select(e => e.Owner).Distinct().Count());

        Assert.True(host.Actions.End().Ok);
        net.Settle();
        AssertConverged(net);
        Assert.All(net.Clients, c => Assert.Equal(SessionState.SessionCompleted, c.Session.Data.State));
    }

    [Fact]
    public void Command_lost_with_the_connection_is_sent_again_and_applied_once()
    {
        var net = EightPlayers(count: 3);
        var zoey = net.Clients[1];
        MapAutoFill.OnMapHeld(zoey.Session.Data, zoey.Actions, "Zoey", Braax, Spot(5));
        zoey.Disconnect(); // the event never reaches Zoey
        Assert.Equal(1, zoey.Session.PendingCount);
        net.Settle();

        zoey.Connect(net.Relay); // reconnects with token + lastSeq, resends the pending command
        net.Settle();
        AssertConverged(net);
        Assert.Equal(0, zoey.Session.PendingCount);
        Assert.Single(zoey.Session.Data.Queue, e => e.Owner == "Zoey");
    }

    [Fact]
    public void Changes_made_while_offline_are_sent_after_reconnecting()
    {
        var net = EightPlayers(count: 3);
        var lily = net.Clients[2];
        lily.Disconnect();
        net.Settle();
        var r = MapAutoFill.OnMapHeld(lily.Session.Data, lily.Actions, "Lily", Braax, Spot(6));
        Assert.Equal(AutoFillAction.Added, r.Action);
        Assert.DoesNotContain(net.Clients[0].Session.Data.Queue, e => e.Owner == "Lily");

        lily.Connect(net.Relay);
        net.Settle();
        AssertConverged(net);
        Assert.Contains(net.Clients[0].Session.Data.Queue, e => e.Owner == "Lily");
    }

    [Fact]
    public void Missed_events_are_caught_up_on_reconnect_without_a_reset()
    {
        var net = EightPlayers(count: 4);
        var moogle = net.Clients[3];
        moogle.Disconnect();
        var host = net.Clients[0];
        host.Actions.SetMode(QueueMode.ZoneOptimized);
        host.Actions.AddParticipant("Hand", "Added");
        net.Settle();

        var before = moogle.Session.Engine;
        moogle.Connect(net.Relay);
        net.Settle();
        Assert.Same(before, moogle.Session.Engine); // caught up, not rebuilt
        AssertConverged(net);
        Assert.Equal(QueueMode.ZoneOptimized, moogle.Session.Data.Mode);
    }

    [Fact]
    public void Session_survives_a_plugin_reload()
    {
        var net = EightPlayers(count: 3);
        var zoey = net.Clients[1];
        zoey.Disconnect();
        net.Settle();

        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        repo.SaveCurrent(zoey.Session.Data);
        net.Clients[0].Actions.AddParticipant("While", "Away");
        net.Settle();

        var restored = repo.LoadCurrent().Value!;
        var reloaded = new SimClient("Zoey", "Lamia", net.Clock, restored: restored);
        net.Clients[1] = reloaded;
        reloaded.Connect(net.Relay);
        net.Settle();
        AssertConverged(net);
        Assert.Equal("m2", reloaded.Session.MemberId);
        Assert.Equal(1, net.Relay.Members.Count(m => m.Name == "Zoey"));
    }

    [Fact]
    public void Relay_reset_rebuilds_the_session()
    {
        var net = EightPlayers(count: 2);
        var zoey = net.Clients[1];
        zoey.Disconnect();
        zoey.Session.Info.LastSeq = 999; // e.g. a copy from a room that was deleted and recreated
        zoey.Connect(net.Relay);
        net.Settle();
        AssertConverged(net);
    }

    [Fact]
    public void Host_migrates_after_sixty_seconds_offline()
    {
        var net = EightPlayers(count: 4);
        var host = net.Clients[0];
        host.Disconnect();
        net.Tick(TimeSpan.FromSeconds(30));
        Assert.Equal("m1", net.Clients[1].Session.Data.HostMemberId);
        net.Tick(TimeSpan.FromSeconds(31));
        Assert.Equal("m2", net.Clients[1].Session.Data.HostMemberId);
        Assert.True(net.Clients[1].Session.IsHost);

        host.Connect(net.Relay);
        net.Settle();
        AssertConverged(net);
        Assert.False(host.Session.IsHost);
        Assert.False(host.Actions.Advance().Ok);
        Assert.True(net.Clients[1].Actions.Advance().Ok);
    }

    [Fact]
    public void Non_hosts_are_refused_locally_and_by_the_relay()
    {
        var net = EightPlayers(count: 3);
        var zoey = net.Clients[1];
        Assert.False(zoey.Actions.SetMode(QueueMode.RandomOrder).Ok);
        Assert.False(zoey.Actions.AddMap(Guid.NewGuid(), "Lily", 28, "Br'aaxskin", null).Ok);

        // A client that skips the local check is stopped by the relay.
        zoey.Session.Send(Ops.QueueMode, new System.Text.Json.Nodes.JsonObject { ["mode"] = "RandomOrder" });
        net.Settle();
        Assert.Equal(QueueMode.ManualOrder, net.Clients[0].Session.Data.Mode);
        Assert.Contains(zoey.Notices, n => n.Contains("forbidden"));
        Assert.Equal(0, zoey.Session.PendingCount);
    }

    [Fact]
    public void Member_leaves_and_disappears_for_everyone()
    {
        var net = EightPlayers(count: 3);
        var lily = net.Clients[2];
        Assert.True(lily.Actions.End().Ok); // non-host "end" = leave
        net.Settle();
        Assert.Equal(SyncStatus.Closed, lily.Session.Status);
        net.Clients.Remove(lily);
        AssertConverged(net);
        Assert.DoesNotContain(net.Clients[0].Session.Data.Participants, p => p.Name == "Lily");
    }

    [Fact]
    public void Same_name_cannot_join_twice_while_connected()
    {
        var net = EightPlayers(count: 2);
        var twin = net.Join("Zoey");
        Assert.Equal(SyncStatus.Closed, twin.Session.Status);
    }

    [Fact]
    public void Map_ids_from_auto_fill_are_stable_until_the_map_is_finished()
    {
        var data = new SessionData();
        var a = MapAutoFill.MapId(data, "Zoey", 28);
        Assert.Equal(a, MapAutoFill.MapId(data, "Zoey", 28));
        Assert.NotEqual(a, MapAutoFill.MapId(data, "Lily", 28));
        data.Queue.Add(new QueueEntry { Id = a, Owner = "Zoey", RankId = 28, Status = MapStatus.Completed });
        Assert.NotEqual(a, MapAutoFill.MapId(data, "Zoey", 28));
    }
}
