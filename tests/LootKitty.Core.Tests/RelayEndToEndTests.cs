using LootKitty.Core.Diagnostics;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

/// <summary>
/// Eight real WebSocket clients against a running relay. Skipped unless LOOTKITTY_RELAY is set, e.g.
/// <c>cd relay; npm run dev</c> and then <c>$env:LOOTKITTY_RELAY="http://127.0.0.1:8787"; dotnet test</c>.
/// </summary>
public class RelayEndToEndTests
{
    private static readonly string? RelayUrl = Environment.GetEnvironmentVariable("LOOTKITTY_RELAY");
    private static readonly TreasureRank Braax = new(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private sealed class Client(string name, SyncSession session, Uri ws, DebugLog log)
    {
        public string Name { get; } = name;
        public SyncSession Session { get; } = session;
        public SyncedSessionActions Actions { get; } = new(session);
        public SyncConnection? Connection { get; private set; }

        public void Connect()
        {
            Connection = new SyncConnection(Session, ws, () => new WebSocketTransport(), log);
            Connection.Start();
        }

        public void Drop()
        {
            Connection?.Dispose();
            Connection = null;
            Session.OnDisconnected("test dropped the connection");
        }
    }

    private static async Task WaitUntil(IEnumerable<Client> clients, Func<bool> done, string what)
    {
        var list = clients.ToList();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < until)
        {
            foreach (var c in list) c.Connection?.Pump();
            if (done()) return;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException("Timed out waiting for: " + what);
    }

    [Fact]
    public async Task Eight_clients_share_a_map_night_through_the_relay()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(RelayUrl), "Set LOOTKITTY_RELAY to a running relay (npm run dev in relay/) to run this test.");
        var baseUri = RelayApi.BaseUri(RelayUrl!)!;
        var created = await RelayApi.CreateSessionAsync(Http, baseUri, "E2E map night", TestContext.Current.CancellationToken);
        var ws = RelayApi.WebSocketUri(baseUri, created.Code);
        var log = new DebugLog(TimeProvider.System);

        var (hostEngine, _) = Fixtures.NewSession();
        hostEngine.AddMap("Nyxxie", 28, "Br'aaxskin", new TreasureLocation(1191, 50, "Heritage Found", 20, 20, 0, LocationConfidence.Confirmed), "Nyxxie@Lamia");
        var snapshot = SessionSnapshot.From(hostEngine.Data);

        var names = new[] { "Nyxxie", "Zoey", "Lily", "Moogle", "Kupo", "Tataru", "Alpha", "Omega" };
        var clients = new List<Client>();
        Client NewClient(string name, SessionSnapshot? import = null) =>
            new(name, new SyncSession(SyncSession.NewData(RelayUrl!, created.Code), name, "Lamia", TimeProvider.System, log, import), ws, log);

        var host = NewClient(names[0], snapshot);
        clients.Add(host);
        host.Connect();
        await WaitUntil(clients, () => host.Session.Data.Imported, "host shares the session");
        Assert.True(host.Session.IsHost);

        foreach (var n in names.Skip(1))
        {
            var c = NewClient(n);
            clients.Add(c);
            c.Connect();
        }
        await WaitUntil(clients, () => clients.All(c => c.Session.Status == SyncStatus.Online && c.Session.Data.Participants.Count == 8), "everyone joined");

        // Ninth player: refused.
        var late = NewClient("Late");
        late.Connect();
        await WaitUntil([late], () => late.Session.Status == SyncStatus.Closed, "ninth player refused");
        Assert.Contains("full", late.Session.CloseReason);
        late.Drop();

        // Everyone's own map, twice (auto-fill ticks before the relay answers).
        foreach (var c in clients.Skip(1))
        {
            var spot = new TreasureLocation(1191, 50, "Heritage Found", 20 + clients.IndexOf(c), 20, clients.IndexOf(c), LocationConfidence.Confirmed);
            MapAutoFill.OnMapHeld(c.Session.Data, c.Actions, c.Name, Braax, spot);
            MapAutoFill.OnMapHeld(c.Session.Data, c.Actions, c.Name, Braax, spot);
        }
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Queue.Count == 8 && c.Session.PendingCount == 0), "8 maps everywhere");

        // One player drops; the host keeps going; they come back and catch up.
        var lily = clients[2];
        lily.Drop();
        Assert.True(host.Actions.SetMode(QueueMode.RoundRobin).Ok);
        Assert.True(host.Actions.Advance().Ok);
        await WaitUntil(clients.Where(c => c != lily), () => host.Session.Engine.CurrentEntry is not null, "first map current");
        lily.Connect();
        await WaitUntil(clients, () => lily.Session.Status == SyncStatus.Online && lily.Session.Info.LastSeq == host.Session.Info.LastSeq, "Lily caught up");

        for (var i = 0; i < 8; i++)
        {
            if (i > 0)
            {
                Assert.True(host.Actions.Advance().Ok);
                var seq = host.Session.Info.LastSeq;
                await WaitUntil(clients, () => host.Session.Info.LastSeq > seq, "advance applied");
            }
            var current = host.Session.Engine.CurrentEntry!;
            var owner = clients.First(c => c.Name == current.Owner);
            Assert.True(owner.Actions.SetMapStatus(current.Id, MapStatus.Completed).Ok);
            await WaitUntil(clients, () => clients.All(c => c.Session.Data.Queue.First(e => e.Id == current.Id).Status == MapStatus.Completed), "map completed everywhere");
        }

        await WaitUntil(clients, () => clients.All(c => c.Session.Info.LastSeq == host.Session.Info.LastSeq), "all at the same seq");
        var fingerprint = SyncFingerprint.Of(host.Session.Data);
        Assert.All(clients, c => Assert.Equal(fingerprint, SyncFingerprint.Of(c.Session.Data)));
        Assert.All(host.Session.Data.Queue, e => Assert.Equal(MapStatus.Completed, e.Status));

        // Party directory: the host registers the session for the party; members find it, strangers don't.
        var partyInfo = new PartyInfo("Nyxxie", "Lamia", names.Select(n => (n, "Lamia")).ToList());
        var ct = TestContext.Current.CancellationToken;
        Assert.True(await RelayApi.RegisterPartyAsync(Http, baseUri, partyInfo.Key, created.Code, host.Session.Info.Token!, partyInfo.Roster, ct));
        Assert.False(await RelayApi.RegisterPartyAsync(Http, baseUri, partyInfo.Key, created.Code, clients[1].Session.Info.Token!, partyInfo.Roster, ct)); // not the host
        Assert.Equal(created.Code, await RelayApi.LookupPartyAsync(Http, baseUri, partyInfo.Key, PartyDiscovery.MemberHash("Zoey", "Lamia"), ct));
        Assert.Null(await RelayApi.LookupPartyAsync(Http, baseUri, partyInfo.Key, PartyDiscovery.MemberHash("Stranger", "Lamia"), ct));

        // Lost Kitty: a status reaches the others; the host's reminder reaches one member; incidents are logged.
        var zoey = clients[1];
        var status = new StatusReport(1191, 1, LostKitty.DistanceBucket.Near, LostKitty.TravelFlags.Teleporting, true, true);
        zoey.Session.SendStatus(status);
        await WaitUntil(clients, () => host.Session.Statuses.TryGetValue(zoey.Session.MemberId!, out var s) && s.Report == status, "status relayed");
        var nudged = false;
        zoey.Session.Nudged += _ => nudged = true;
        Assert.True(host.Session.SendNudge(zoey.Session.MemberId!).Ok);
        await WaitUntil(clients, () => nudged, "nudge delivered");
        Assert.True(host.Actions.RecordLostKittyIncident(new LostKitty.LostKittyIncident("Zoey@Lamia", "Zoey", LostKitty.IncidentKind.WrongZone, 1, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(200))).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.LostKittyIncidents.Count == 1), "incident everywhere");

        // Door Democracy: everyone votes, the host records the door.
        var vote = Guid.NewGuid();
        Assert.True(host.Actions.OpenDecision(vote, 1, Dungeon.Voting.TwoDoors, Dungeon.VotingMode.Majority, 60).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Decisions.Count == 1), "vote open everywhere");
        for (var i = 0; i < clients.Count; i++) Assert.True(clients[i].Actions.CastVote(vote, i < 5 ? 1 : 0).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Decisions[0].Votes.Count == 8), "all votes everywhere");
        Assert.True(host.Actions.RecordOutcome(vote, 1, Dungeon.DecisionResult.Success, "Zoey@Lamia", false).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Decisions[0].Result == Dungeon.DecisionResult.Success), "door recorded everywhere");
        Assert.All(clients, c => Assert.Equal(1, Dungeon.Voting.Tally(c.Session.Data.Decisions[0], DateTimeOffset.UtcNow).Winner));

        // Loot and costs: everyone shares their gil; Zoey corrects hers; the host records a teleport fee.
        foreach (var c in clients)
            Assert.True(c.Actions.RecordLoot(new Economy.LootRecord
            {
                Id = Guid.NewGuid(), PlayerKey = $"{c.Name}@Lamia", MapId = null, ItemId = Economy.LootRecord.GilItemId, ItemName = "Gil",
                Quantity = 1000, Trade = Economy.ItemTrade.Gil, Source = Economy.EconomySource.Detected, Utc = DateTimeOffset.UtcNow,
            }, share: true).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Loot.Count == 8), "loot everywhere");
        var zoeysGil = zoey.Session.Data.Loot.Single(r => r.PlayerKey == "Zoey@Lamia");
        Assert.True(zoey.Actions.CorrectLoot(zoeysGil.Id, 2500, null, false, null).Ok);
        Assert.True(host.Actions.RecordExpense(new Economy.ExpenseRecord
        {
            Id = Guid.NewGuid(), PlayerKey = "Nyxxie@Lamia", Kind = Economy.ExpenseKind.Teleport, Amount = 812, Source = Economy.EconomySource.Detected,
        }, share: true).Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.Expenses.Count == 1 && c.Session.Data.Loot.Any(r => r.Quantity == 2500)), "corrections everywhere");

        Assert.True(host.Actions.End().Ok);
        await WaitUntil(clients, () => clients.All(c => c.Session.Data.State == SessionState.SessionCompleted), "session ended everywhere");
        await RelayApi.UnregisterPartyAsync(Http, baseUri, partyInfo.Key, created.Code, host.Session.Info.Token!, ct);
        Assert.Null(await RelayApi.LookupPartyAsync(Http, baseUri, partyInfo.Key, PartyDiscovery.MemberHash("Zoey", "Lamia"), ct));
        foreach (var c in clients) c.Drop();
    }
}
