using System.Net.WebSockets;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Economy;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

/// <summary>Fixes from the 2026-12-31 audit (docs/AUDIT.md, A1–A4).</summary>
public class AuditFixTests
{
    private static LootRecord Loot(string key) => new()
    {
        Id = Guid.NewGuid(), PlayerKey = key, ItemId = 40000, ItemName = "Gemdraught", Quantity = 1, Trade = ItemTrade.Marketable, Source = EconomySource.Detected,
    };

    private static (SimNetwork Net, SimClient Host, SimClient Zoey) Party()
    {
        var net = new SimNetwork();
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), "Nyxxie@Lamia");
        var host = net.Join("Nyxxie", import: SessionSnapshot.From(engine.Data));
        return (net, host, net.Join("Zoey"));
    }

    // ---- A1 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_log_split_over_several_frames_rebuilds_the_same_session()
    {
        var (net, host, _) = Party();
        for (var i = 0; i < 15; i++) host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), true);
        net.Settle();
        net.Relay.WelcomeEvents = 4;
        var late = net.Join("Lily");
        Assert.Equal(SyncStatus.Online, late.Session.Status);
        Assert.Equal(15, late.Session.Data.Loot.Count);
        Assert.Equal(host.Fingerprint(), late.Fingerprint());
    }

    // ---- A2 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Stop_sharing_continues_as_a_local_session()
    {
        var (net, host, zoey) = Party();
        host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), share: false);
        host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), share: true);
        net.Settle();

        var data = host.Session.StopSharing()!;
        net.Settle();

        Assert.Null(data.Sync);
        Assert.Null(data.HostMemberId);
        Assert.All(data.Participants, p => Assert.Null(p.MemberId));
        Assert.Equal("Nyxxie@Lamia", Assert.Single(data.Participants, p => p.IsLocalPlayer).Key);
        Assert.Equal(2, data.Loot.Count);
        Assert.Empty(data.PrivateLoot);
        Assert.Single(data.Queue);

        // It works as a local session: changes show, and it can end.
        var engine = new SessionEngine(data, "local", net.Clock, new DebugLog(net.Clock));
        var actions = new LocalSessionActions(engine, () => "Nyxxie@Lamia");
        Assert.True(actions.RecordLoot(Loot("Nyxxie@Lamia"), true).Ok);
        Assert.Equal(3, engine.Data.Loot.Count);
        Assert.True(actions.Advance().Ok);
        Assert.True(engine.End("Nyxxie@Lamia").Ok);
        Assert.Equal(SessionState.SessionCompleted, engine.State);

        // The others go on, with Zoey as host.
        Assert.Equal(SyncStatus.Online, zoey.Session.Status);
        Assert.True(zoey.Session.IsHost);
    }

    [Fact]
    public void Stop_sharing_while_offline_keeps_waiting_changes()
    {
        var (net, host, _) = Party();
        host.Disconnect();
        host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), true);
        host.Actions.SetMode(QueueMode.RoundRobin);
        var data = host.Session.StopSharing()!;
        Assert.Single(data.Loot);
        Assert.Equal(QueueMode.RoundRobin, data.Mode);
        Assert.Equal(SyncStatus.Closed, host.Session.Status);
    }

    [Fact]
    public void Stop_sharing_after_an_unsent_end_or_leave_ends_the_session()
    {
        foreach (var leave in new[] { false, true })
        {
            var (_, host, zoey) = Party();
            var c = leave ? zoey : host;
            c.Disconnect();
            Assert.True(c.Actions.End().Ok);
            Assert.Equal(SessionState.SessionCompleted, c.Session.StopSharing()!.State);
        }
    }

    [Fact]
    public void Stop_sharing_before_the_relay_answered_keeps_the_hosts_session()
    {
        var clock = new ManualClock(Fixtures.T0);
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", null, "Nyxxie@Lamia");
        var c = new SimClient("Nyxxie", "Lamia", clock, SessionSnapshot.From(engine.Data));
        var data = c.Session.StopSharing()!;
        Assert.Single(data.Queue);
        Assert.Equal("Nyxxie@Lamia", Assert.Single(data.Participants, p => p.IsLocalPlayer).Key);
        Assert.Null(new SimClient("Zoey", "Lamia", clock).Session.StopSharing()); // a joiner has nothing yet
    }

    // ---- A3 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Many_offline_changes_all_arrive_within_the_rate_limit()
    {
        var (net, host, zoey) = Party();
        net.Relay.RateLimit = true;
        host.Disconnect();
        for (var i = 0; i < 50; i++) host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), true);
        host.Connect(net.Relay);
        net.Settle();
        Assert.Equal(SyncSession.MaxCommandsPerWindow, zoey.Session.Data.Loot.Count);
        for (var i = 0; i < 40; i++) net.Tick(TimeSpan.FromSeconds(1));
        Assert.Equal(50, zoey.Session.Data.Loot.Count);
        Assert.Equal(0, host.Session.PendingCount);
        Assert.Empty(host.Notices);
        Assert.Equal(host.Session.Data.Loot.Select(l => l.Id), zoey.Session.Data.Loot.Select(l => l.Id));
    }

    [Fact]
    public void A_rate_limited_command_is_kept_and_sent_again()
    {
        var (net, host, zoey) = Party();
        net.Relay.RateLimit = true;
        for (var i = 0; i < 20; i++) host.Link!.CommandTimes.Add(net.Clock.Now); // the relay counted more than we did
        host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), true);
        net.Settle();
        Assert.Equal(1, host.Session.PendingCount);
        for (var i = 0; i < 12; i++) net.Tick(TimeSpan.FromSeconds(1));
        Assert.Equal(0, host.Session.PendingCount);
        Assert.Single(zoey.Session.Data.Loot);
    }

    [Fact]
    public void Reconnecting_before_the_session_was_shared_shares_it_once_and_first()
    {
        var net = new SimNetwork();
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", null, "Nyxxie@Lamia");
        var host = new SimClient("Nyxxie", "Lamia", net.Clock, SessionSnapshot.From(engine.Data)) { HoldOutgoing = false };
        net.Clients.Add(host);
        host.Connect(net.Relay);
        host.HoldOutgoing = true; // the import never leaves
        net.Settle();
        Assert.True(host.Actions.SetMode(QueueMode.RoundRobin).Ok);
        host.Disconnect();
        host.Held.Clear();
        host.HoldOutgoing = false;
        host.Connect(net.Relay);
        net.Settle();
        Assert.Single(host.Session.Data.Queue);
        Assert.Equal(QueueMode.RoundRobin, host.Session.Data.Mode);
        Assert.Single(net.Relay.Log, e => e["op"]!.GetValue<string>() == Ops.SessionImport);
    }

    // ---- A4 --------------------------------------------------------------------------------------------------------

    private sealed class FakeTransport(bool answers, bool failSends) : ITransport
    {
        private readonly System.Threading.Channels.Channel<string> replies = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public Task ConnectAsync(Uri uri, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(string text, CancellationToken ct)
        {
            if (failSends) throw new WebSocketException("broken");
            if (answers && text == "ping") replies.Writer.TryWrite("pong");
            return Task.CompletedTask;
        }
        public async Task<string?> ReceiveAsync(CancellationToken ct) => await replies.Reader.ReadAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<int> Connections(bool answers, bool failSends, TimeSpan silence)
    {
        var made = 0;
        var log = new DebugLog(TimeProvider.System);
        var session = new SyncSession(SyncSession.NewData("http://relay.test", "K7QX2MPA"), "Zoey", "Lamia", TimeProvider.System, log);
        var c = new SyncConnection(session, new Uri("ws://relay.test"), () => { made++; return new FakeTransport(answers, failSends); }, log,
            pingInterval: TimeSpan.FromMilliseconds(100), silenceLimit: silence);
        c.Start();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < until && made < 2)
        {
            c.Pump();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        c.Dispose();
        return made;
    }

    [Fact]
    public async Task A_silent_link_is_replaced() => Assert.Equal(2, await Connections(answers: false, failSends: false, TimeSpan.FromSeconds(1)));

    [Fact]
    public async Task A_link_that_cannot_send_is_replaced() => Assert.Equal(2, await Connections(answers: false, failSends: true, TimeSpan.FromMinutes(1)));

    [Fact]
    public async Task A_quiet_link_that_answers_pings_is_kept() => Assert.Equal(1, await Connections(answers: true, failSends: false, TimeSpan.FromSeconds(1)));
}
