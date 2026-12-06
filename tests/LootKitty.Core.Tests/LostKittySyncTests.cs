using System.Text.Json.Nodes;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

public class LostKittySyncTests
{
    private static SimNetwork Three()
    {
        var (engine, _) = Fixtures.NewSession();
        var net = new SimNetwork();
        net.Join("Nyxxie", import: SessionSnapshot.From(engine.Data));
        net.Join("Zoey");
        net.Join("Lily");
        net.Settle();
        return net;
    }

    private static LostKittyIncident Incident(string name, IncidentKind kind, int revision = 1, int delay = 200) =>
        new($"{name}@Lamia", name, kind, revision, Fixtures.T0, TimeSpan.FromSeconds(delay));

    [Fact]
    public void Statuses_reach_the_other_members_only()
    {
        var net = Three();
        var zoey = net.Clients[1];
        var report = new StatusReport(1191, 2, DistanceBucket.Near, TravelFlags.Teleporting | TravelFlags.Casting, true, false);
        zoey.Session.SendStatus(report);
        net.Settle();

        var (got, received) = net.Clients[0].Session.Statuses[zoey.Session.MemberId!];
        Assert.Equal(report, got);
        Assert.Equal(net.Clock.Now, received);
        Assert.True(net.Clients[2].Session.Statuses.ContainsKey(zoey.Session.MemberId!));
        Assert.Empty(zoey.Session.Statuses);

        var obs = got.ToObservation(received);
        Assert.Equal(ObservationSource.Relay, obs.Source);
        Assert.Equal(1191u, obs.TerritoryId);
    }

    [Fact]
    public void Nudge_reaches_only_its_target_and_only_from_the_host()
    {
        var net = Three();
        var nudged = new List<string>();
        net.Clients[1].Session.Nudged += from => nudged.Add("Zoey<-" + from);
        net.Clients[2].Session.Nudged += from => nudged.Add("Lily<-" + from);

        Assert.True(net.Clients[0].Session.SendNudge(net.Clients[1].Session.MemberId!).Ok);
        Assert.False(net.Clients[1].Session.SendNudge(net.Clients[2].Session.MemberId!).Ok);
        Assert.False(net.Clients[0].Session.SendNudge(net.Clients[0].Session.MemberId!).Ok);
        net.Settle();
        Assert.Equal(["Zoey<-m1"], nudged);
    }

    [Fact]
    public void Incidents_are_recorded_once_by_the_host_and_reach_everyone()
    {
        var net = Three();
        var host = net.Clients[0];
        Assert.True(host.Actions.RecordLostKittyIncident(Incident("Zoey", IncidentKind.WrongZone)).Ok);
        Assert.True(host.Actions.RecordLostKittyIncident(Incident("Zoey", IncidentKind.WrongZone)).Ok); // duplicate: ignored when applied
        Assert.False(net.Clients[1].Actions.RecordLostKittyIncident(Incident("Lily", IncidentKind.WrongZone)).Ok);
        net.Settle();

        foreach (var c in net.Clients)
        {
            var i = Assert.Single(c.Session.Data.LostKittyIncidents);
            Assert.Equal(("Zoey@Lamia", IncidentKind.WrongZone, 1, 200d), (i.Key, i.Kind, i.Revision, i.DelaySeconds));
        }
        Assert.Equal(host.Fingerprint(), net.Clients[2].Fingerprint());
    }

    [Fact]
    public void Status_report_round_trips_and_ignores_unknown_values()
    {
        var r = new StatusReport(null, null, DistanceBucket.Unknown, TravelFlags.Loading | TravelFlags.InTreasureDungeon, false, true);
        Assert.Equal(r, StatusReport.Parse(r.ToJson()));

        var newer = (JsonObject)JsonNode.Parse("""{"territory":129,"instance":0,"distance":"Orbit","flags":["Loading","Dancing"],"extra":1}""")!;
        var parsed = StatusReport.Parse(newer)!;
        Assert.Equal(TravelFlags.Loading, parsed.Flags);
        Assert.Equal(DistanceBucket.Unknown, parsed.Distance);
        Assert.True(parsed.Tracked);
        Assert.True(parsed.Stats);
    }

    [Fact]
    public void Reporter_sends_on_change_at_most_every_5_s_and_a_heartbeat_every_minute()
    {
        var clock = new ManualClock(Fixtures.T0);
        var reporter = new StatusReporter(clock);
        var a = new StatusReport(129, 0, DistanceBucket.Unknown, TravelFlags.None, true, true);
        var b = a with { Territory = 1191 };
        Assert.True(reporter.ShouldSend(a));
        Assert.False(reporter.ShouldSend(b)); // too soon
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(reporter.ShouldSend(b));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(reporter.ShouldSend(b)); // unchanged
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(reporter.ShouldSend(b)); // heartbeat
        reporter.Reset();
        Assert.True(reporter.ShouldSend(b));
    }

    [Fact]
    public void Lost_kitty_of_the_night_has_the_most_wrong_turns()
    {
        var (engine, _) = Fixtures.NewSession();
        var actions = new LocalSessionActions(engine, () => "Nyxxie@Lamia");
        actions.RecordLostKittyIncident(Incident("Zoey", IncidentKind.WrongZone, 1, 200));
        actions.RecordLostKittyIncident(Incident("Zoey", IncidentKind.Reunion, 1, 320));
        actions.RecordLostKittyIncident(Incident("Lily", IncidentKind.WrongZone, 2, 190));
        actions.RecordLostKittyIncident(Incident("Lily", IncidentKind.WrongInstance, 3, 130));
        Assert.False(actions.RecordLostKittyIncident(Incident("Lily", IncidentKind.WrongInstance, 3, 130)).Ok);

        var summary = LostKittyStats.Summarize(engine.Data.LostKittyIncidents);
        Assert.Equal("Lily", summary.LostKittyOfTheNight!.Name);
        Assert.Equal(2, summary.LostKittyOfTheNight.WrongTurns);
        var zoey = summary.Players.Single(p => p.Name == "Zoey");
        Assert.Equal((1, 1, TimeSpan.FromSeconds(320)), (zoey.WrongZones, zoey.Reunions, zoey.LongestDelay));
        Assert.Null(LostKittyStats.Summarize([]).LostKittyOfTheNight);
    }
}
