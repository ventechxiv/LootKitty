using LootKitty.Core.LostKitty;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class LostKittyTests
{
    private const uint Heritage = 1191;
    private const uint Limsa = 129;

    private readonly ManualClock clock = new(Fixtures.T0);
    private readonly LostKittyTracker tracker;

    public LostKittyTests() => tracker = new LostKittyTracker(clock);

    private static TravelContext Traveling(int revision = 1, SessionState state = SessionState.Traveling) =>
        new(state, Fixtures.Heritage(), revision, "Nyxxie@Lamia");

    private TravelObservation Obs(uint? territory, int? instance = 0, DistanceBucket d = DistanceBucket.Unknown, TravelFlags f = TravelFlags.None,
        ObservationSource src = ObservationSource.Relay, TimeSpan? age = null) =>
        new(src, clock.Now - (age ?? TimeSpan.Zero), territory, instance, d, f);

    private static MemberInput M(string name, TravelObservation? o, bool online = true, bool hasPlugin = true, bool tracked = true) =>
        new(name + "@Lamia", name, hasPlugin, online, tracked, o);

    private MemberTravel One(TravelContext ctx, MemberInput m) => tracker.Evaluate(ctx, [m]).Members[0];

    [Fact]
    public void Wrong_zone_is_only_lost_after_the_grace_period()
    {
        var ctx = Traveling();
        var zoey = M("Zoey", Obs(Limsa));
        Assert.Equal(TravelStatus.PreparingToTravel, One(ctx, zoey).Status);
        clock.Advance(TimeSpan.FromSeconds(179));
        Assert.Equal(TravelStatus.PreparingToTravel, One(ctx, M("Zoey", Obs(Limsa))).Status);
        clock.Advance(TimeSpan.FromSeconds(2));
        var board = tracker.Evaluate(ctx, [M("Zoey", Obs(Limsa))]);
        Assert.Equal(TravelStatus.WrongZone, board.Members[0].Status);
        Assert.True(board.Members[0].IsLost);
        Assert.Equal(StatusColor.Red, board.Members[0].Color);
        var incident = Assert.Single(board.NewIncidents);
        Assert.Equal(IncidentKind.WrongZone, incident.Kind);

        // Raised once.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Empty(tracker.Evaluate(ctx, [M("Zoey", Obs(Limsa))]).NewIncidents);
    }

    [Theory]
    [InlineData(TravelFlags.Loading, TravelStatus.Loading)]
    [InlineData(TravelFlags.Teleporting, TravelStatus.Teleporting)]
    [InlineData(TravelFlags.InCombat, TravelStatus.Busy)]
    [InlineData(TravelFlags.InCutscene, TravelStatus.Busy)]
    [InlineData(TravelFlags.BoundByDuty, TravelStatus.Busy)]
    [InlineData(TravelFlags.Casting, TravelStatus.Busy)]
    [InlineData(TravelFlags.Occupied, TravelStatus.Busy)]
    [InlineData(TravelFlags.InTreasureDungeon, TravelStatus.StillInsideDungeon)]
    public void Deferrals_never_count_as_lost_and_restart_the_grace(TravelFlags flag, TravelStatus expected)
    {
        var ctx = Traveling();
        for (var i = 0; i < 10; i++)
        {
            var r = One(ctx, M("Zoey", Obs(Limsa, f: flag)));
            Assert.Equal(expected, r.Status);
            Assert.False(r.IsLost);
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        // Done with it: the grace period starts now, not when they first appeared in the wrong zone.
        Assert.Equal(TravelStatus.PreparingToTravel, One(ctx, M("Zoey", Obs(Limsa))).Status);
        clock.Advance(TimeSpan.FromSeconds(170));
        Assert.False(One(ctx, M("Zoey", Obs(Limsa))).IsLost);
    }

    [Fact]
    public void Destination_change_restarts_the_grace()
    {
        One(Traveling(1), M("Zoey", Obs(Limsa)));
        clock.Advance(TimeSpan.FromSeconds(170));
        // New map (revision 2): Zoey gets a full grace period for it.
        Assert.Equal(TravelStatus.PreparingToTravel, One(Traveling(2), M("Zoey", Obs(Limsa))).Status);
        clock.Advance(TimeSpan.FromSeconds(170));
        Assert.False(One(Traveling(2), M("Zoey", Obs(Limsa))).IsLost);
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(One(Traveling(2), M("Zoey", Obs(Limsa))).IsLost);
    }

    [Theory]
    [InlineData(SessionState.Preparing)]
    [InlineData(SessionState.WaitingForMapLocation)]
    [InlineData(SessionState.TreasureCombat)]
    [InlineData(SessionState.InsideTreasureDungeon)]
    [InlineData(SessionState.RecordingRewards)]
    [InlineData(SessionState.AdvancingQueue)]
    public void Nobody_is_lost_outside_traveling_and_gathering(SessionState state)
    {
        var ctx = Traveling(state: state);
        One(ctx, M("Zoey", Obs(Limsa)));
        clock.Advance(TimeSpan.FromHours(1));
        var r = One(ctx, M("Zoey", Obs(Limsa)));
        Assert.False(r.IsLost);
        Assert.NotEqual(TravelStatus.WrongZone, r.Status);
    }

    [Fact]
    public void Grace_starts_when_travel_starts()
    {
        One(Traveling(state: SessionState.Preparing), M("Zoey", Obs(Limsa)));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(One(Traveling(), M("Zoey", Obs(Limsa))).IsLost);
        clock.Advance(TimeSpan.FromSeconds(181));
        Assert.True(One(Traveling(), M("Zoey", Obs(Limsa))).IsLost);
    }

    [Fact]
    public void Stale_disconnected_unknown_and_opted_out_are_gray_and_never_lost()
    {
        var ctx = Traveling();
        clock.Advance(TimeSpan.FromMinutes(10));
        var board = tracker.Evaluate(ctx,
        [
            M("Stale", Obs(Limsa, age: TimeSpan.FromMinutes(3))),
            M("Gone", Obs(Limsa), online: false),
            M("Unknown", null),
            M("NoZone", Obs(null)),
            M("Private", Obs(Limsa), tracked: false),
        ]);
        Assert.Equal(
            [TravelStatus.SyncStale, TravelStatus.Disconnected, TravelStatus.LocationUnknown, TravelStatus.LocationUnknown, TravelStatus.LocationUnknown],
            board.Members.Select(m => m.Status));
        Assert.All(board.Members, m => Assert.Equal(StatusColor.Gray, m.Color));
        Assert.All(board.Members, m => Assert.False(m.IsLost));
    }

    [Fact]
    public void Arrival_counter_distinguishes_zone_from_treasure()
    {
        var board = tracker.Evaluate(Traveling(),
        [
            M("Nyxxie", Obs(Heritage, d: DistanceBucket.AtTreasure, src: ObservationSource.Self)),
            M("Zoey", Obs(Heritage, d: DistanceBucket.Near)),
            M("Lily", Obs(Heritage)),
            M("Kupo", Obs(Limsa)),
        ]);
        Assert.Equal([TravelStatus.AtTreasureLocation, TravelStatus.TravelingToTreasure, TravelStatus.InCorrectZone, TravelStatus.PreparingToTravel],
            board.Members.Select(m => m.Status));
        Assert.Equal(1, board.AtTreasure);
        Assert.Equal(3, board.InZone);
        Assert.Equal(4, board.Total);
        Assert.Equal(StatusColor.Green, board.Members[0].Color);
        Assert.Equal(StatusColor.Blue, board.Members[1].Color);
    }

    [Fact]
    public void Wrong_instance_uses_the_majority_and_its_own_grace()
    {
        var ctx = Traveling();
        MemberInput[] Party() =>
        [
            M("Nyxxie", Obs(Heritage, 1, src: ObservationSource.Self)),
            M("Zoey", Obs(Heritage, 1)),
            M("Lily", Obs(Heritage, 2)),
        ];
        var r = tracker.Evaluate(ctx, Party()).Members[2];
        Assert.Equal(TravelStatus.WrongInstance, r.Status);
        Assert.Equal(StatusColor.Orange, r.Color);
        Assert.False(r.IsLost);
        clock.Advance(TimeSpan.FromSeconds(121));
        var board = tracker.Evaluate(ctx, Party());
        Assert.True(board.Members[2].IsLost);
        Assert.Equal(IncidentKind.WrongInstance, Assert.Single(board.NewIncidents).Kind);
        Assert.False(board.Members[0].IsLost);
        Assert.Equal(2, board.InZone);
    }

    [Fact]
    public void Instance_tie_goes_to_the_host_and_one_player_alone_is_never_in_the_wrong_instance()
    {
        var ctx = Traveling();
        var tie = tracker.Evaluate(ctx, [M("Nyxxie", Obs(Heritage, 2)), M("Zoey", Obs(Heritage, 1))]);
        Assert.Equal(TravelStatus.InCorrectZone, tie.Members[0].Status);
        Assert.Equal(TravelStatus.WrongInstance, tie.Members[1].Status);

        var alone = tracker.Evaluate(ctx, [M("Zoey", Obs(Heritage, 3)), M("Lily", Obs(Limsa))]);
        Assert.Equal(TravelStatus.InCorrectZone, alone.Members[0].Status);
    }

    [Fact]
    public void Reunion_reports_how_long_the_kitty_was_lost()
    {
        var ctx = Traveling();
        One(ctx, M("Zoey", Obs(Limsa)));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(One(ctx, M("Zoey", Obs(Limsa))).IsLost);
        clock.Advance(TimeSpan.FromMinutes(1));
        var board = tracker.Evaluate(ctx, [M("Zoey", Obs(Heritage))]);
        var reunion = Assert.Single(board.NewIncidents);
        Assert.Equal(IncidentKind.Reunion, reunion.Kind);
        Assert.Equal(TimeSpan.FromMinutes(5), reunion.Delay);
        Assert.Equal(TravelStatus.InCorrectZone, board.Members[0].Status);
    }

    [Fact]
    public void Ready_when_there_is_no_destination()
    {
        var ctx = new TravelContext(SessionState.Preparing, null, 0, null);
        clock.Advance(TimeSpan.FromHours(1));
        var r = One(ctx, M("Zoey", Obs(Limsa)));
        Assert.Equal(TravelStatus.Ready, r.Status);
    }

    [Fact]
    public void Best_observation_prefers_a_fresh_report_then_the_party_list()
    {
        var report = Obs(Heritage, 1);
        var party = Obs(Limsa, null, src: ObservationSource.PartyList);
        var stale = TimeSpan.FromSeconds(150);
        Assert.Same(report, TravelObservation.Best(report, party, clock.Now, stale));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Same(party, TravelObservation.Best(report, party, clock.Now, stale));
        Assert.Same(party, TravelObservation.Best(null, party, clock.Now, stale));
    }

    [Fact]
    public void A_player_without_LootKitty_is_judged_from_the_party_list_and_never_disconnected()
    {
        var ctx = Traveling();
        var r = One(ctx, M("Manual", Obs(Limsa, null, src: ObservationSource.PartyList), online: false, hasPlugin: false));
        Assert.Equal(TravelStatus.PreparingToTravel, r.Status);
    }

    [Theory]
    [InlineData(null, DistanceBucket.Unknown)]
    [InlineData(3f, DistanceBucket.AtTreasure)]
    [InlineData(25f, DistanceBucket.AtTreasure)]
    [InlineData(80f, DistanceBucket.Near)]
    [InlineData(900f, DistanceBucket.Far)]
    public void Distance_buckets(float? yalms, DistanceBucket expected) => Assert.Equal(expected, DistanceBuckets.From(yalms));
}
