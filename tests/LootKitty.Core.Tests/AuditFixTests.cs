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

    // ---- A5, A9 ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("not_found", true)]
    [InlineData("quota", false)]
    [InlineData("taken", false)]
    public void A_refused_join_ends_and_says_whether_the_session_is_gone(string code, bool gone)
    {
        var c = new SimClient("Zoey", "Lamia", new ManualClock(Fixtures.T0));
        c.Session.OnConnected();
        c.Session.OnMessage($$"""{"type":"error","commandId":null,"code":"{{code}}","message":"m"}""");
        Assert.Equal(SyncStatus.Closed, c.Session.Status);
        Assert.Equal(gone, c.Session.Gone);
    }

    // ---- A6 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Party_registration_waits_after_a_failure_and_follows_changes_at_once()
    {
        var now = new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc);
        var r = new PartyRegistration();
        Assert.True(r.ShouldRegister("AAAA", "party1", now));
        r.Started("AAAA", "party1", now);
        r.Failed(now);
        Assert.False(r.ShouldRegister("AAAA", "party1", now.AddSeconds(59)));
        Assert.True(r.ShouldRegister("AAAA", "party1", now.AddSeconds(60)));
        Assert.True(r.ShouldRegister("AAAA", "party2", now.AddSeconds(1)));
        Assert.True(r.ShouldRegister("BBBB", "party1", now.AddSeconds(1)));
        r.Started("AAAA", "party1", now);
        r.Succeeded("key", "AAAA", now);
        Assert.Equal(("key", "AAAA"), r.Active);
        Assert.False(r.ShouldRegister("AAAA", "party1", now + PartyDiscovery.RegisterRefresh - TimeSpan.FromSeconds(1)));
        Assert.True(r.ShouldRegister("AAAA", "party1", now + PartyDiscovery.RegisterRefresh));
        r.Clear();
        Assert.Null(r.Active);
        Assert.True(r.ShouldRegister("AAAA", "party1", now));
    }

    // ---- A7 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_session_set_aside_comes_back_only_for_its_character()
    {
        using var dir = new TempDir();
        var (net, host, _) = Party();
        Assert.Equal("Nyxxie@Lamia", host.Session.OwnerKey);
        Assert.Null(new SimClient("Lily", "Lamia", net.Clock).Session.OwnerKey);
        var repo = new Persistence.SessionRepository(dir.Path);
        repo.SaveCurrent(host.Session.Data);
        repo.Park(host.Session.Data, host.Session.OwnerKey!);
        Assert.Null(repo.LoadCurrent().Value);
        Assert.Null(repo.TakeParked("Zoey@Lamia"));

        var back = repo.TakeParked("Nyxxie@Lamia")!;
        Assert.Equal(host.Session.Info.Token, back.Sync!.Token);
        Assert.NotNull(repo.LoadCurrent().Value);
        Assert.Null(repo.TakeParked("Nyxxie@Lamia"));

        host.Disconnect();
        var again = new SimClient("Nyxxie", "Lamia", net.Clock, restored: back);
        net.Clients.Add(again);
        again.Connect(net.Relay);
        net.Settle();
        Assert.Equal(SyncStatus.Online, again.Session.Status);
        Assert.Equal("Nyxxie@Lamia", again.Session.OwnerKey);
    }

    [Fact]
    public void Archiving_a_session_drops_only_its_own_older_set_aside_copy()
    {
        using var dir = new TempDir();
        var (_, host, _) = Party();
        var (_, other, _) = Party();
        other.Session.Data.SessionId = Guid.NewGuid();
        var repo = new Persistence.SessionRepository(dir.Path);
        repo.Park(host.Session.Data, "Nyxxie@Lamia");
        repo.Park(other.Session.Data, "Lily@Lamia");
        repo.Archive(host.Session.Data);
        Assert.Null(repo.TakeParked("Nyxxie@Lamia"));
        Assert.NotNull(repo.TakeParked("Lily@Lamia"));
    }

    // ---- A8 --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Entering_and_leaving_the_dungeon_from_traveling_lets_the_party_move_on()
    {
        var (net, host, _) = Party();
        host.Actions.Advance();
        net.Settle();
        Assert.Equal(SessionState.Traveling, host.Session.Data.State);
        Assert.True(SessionStateRules.DungeonEntryApplies(host.Session.Data.State));
        host.Actions.SetState(SessionState.InsideTreasureDungeon, true, "Entered the treasure dungeon");
        net.Settle();
        Assert.False(host.Session.Engine.Advance("Nyxxie@Lamia").Ok);
        Assert.True(host.Session.Engine.TransitionTo(SessionState.RecordingRewards, "Left the treasure dungeon", "Nyxxie@Lamia").Ok);
        Assert.True(host.Session.Engine.Advance("Nyxxie@Lamia").Ok);
        foreach (var s in new[] { SessionState.Preparing, SessionState.InsideTreasureDungeon, SessionState.DungeonDecision, SessionState.RecordingRewards, SessionState.SessionCompleted })
            Assert.False(SessionStateRules.DungeonEntryApplies(s));
    }

    // ---- A9, A14 ---------------------------------------------------------------------------------------------------

    private sealed class DropsTransport(Exception? error) : ITransport
    {
        public Task ConnectAsync(Uri uri, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReceiveAsync(CancellationToken ct) => error is null ? Task.FromResult<string?>(null) : throw error;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an exception nobody expected must not end reconnecting
    public async Task Being_dropped_right_after_connecting_backs_off_but_keeps_trying(bool unexpected)
    {
        var made = 0;
        var log = new DebugLog(TimeProvider.System);
        var session = new SyncSession(SyncSession.NewData("http://relay.test", "K7QX2MPA"), "Zoey", "Lamia", TimeProvider.System, log);
        var c = new SyncConnection(session, new Uri("ws://relay.test"), () => { Interlocked.Increment(ref made); return new DropsTransport(unexpected ? new NotSupportedException("x") : null); }, log);
        c.Start();
        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // tries at 0, 1 and 3 s; the next at 7 s
        c.Dispose();
        Assert.Equal(3, made);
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
