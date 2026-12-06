using LootKitty.Core.Notifications;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Travel;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

public class QueueModeTests
{
    private static TreasureLocation Zone(uint t, float x = 20) => new(t, 0, $"Zone{t}", x, 20, 1, LocationConfidence.Manual);

    private static SessionEngine Party(params string[] others)
    {
        var (engine, _) = Fixtures.NewSession(); // Nyxxie
        foreach (var o in others) engine.AddParticipant(o, "Lamia", false, "me");
        return engine;
    }

    [Fact]
    public void ManualOrderIsListOrder()
    {
        var e = Party("Zoey");
        var a = e.AddMap("Zoey", 28, "m", Zone(1), "me");
        e.AddMap("Nyxxie", 28, "m", Zone(2), "me");
        Assert.Equal(a.Id, e.NextEligible()!.Id);
    }

    [Fact]
    public void RoundRobinAlternatesOwners()
    {
        var e = Party("Zoey", "Lily");
        e.AddMap("Nyxxie", 28, "m", Zone(1), "me");
        e.AddMap("Nyxxie", 28, "m", Zone(1), "me");
        e.AddMap("Zoey", 28, "m", Zone(1), "me");
        e.AddMap("Lily", 28, "m", Zone(1), "me");
        e.SetMode(QueueMode.RoundRobin, "me");
        var owners = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            e.Advance("me");
            owners.Add(e.CurrentEntry!.Owner);
        }
        Assert.Equal(["Nyxxie", "Zoey", "Lily", "Nyxxie"], owners);
    }

    [Fact]
    public void OwnerPriorityFollowsPartyOrderAndCanBeReordered()
    {
        var e = Party("Zoey");
        e.AddMap("Zoey", 28, "m", Zone(1), "me");
        var mine = e.AddMap("Nyxxie", 28, "m", Zone(1), "me");
        e.SetMode(QueueMode.OwnerPriority, "me");
        Assert.Equal(mine.Id, e.NextEligible()!.Id);
        e.MoveParticipant(1, 0, "me");
        Assert.Equal("Zoey", e.NextEligible()!.Owner);
    }

    [Fact]
    public void ZoneOptimizedStaysInZoneThenGoesToBusiestZone()
    {
        var e = Party();
        e.AddMap("Nyxxie", 28, "m", Zone(5), "me");
        var lone = e.AddMap("Nyxxie", 28, "m", Zone(7), "me");
        var busy1 = e.AddMap("Nyxxie", 28, "m", Zone(9), "me");
        e.AddMap("Nyxxie", 28, "m", Zone(9), "me");
        e.AddMap("Nyxxie", 28, "m", Zone(9), "me");
        var sameAsFirst = e.AddMap("Nyxxie", 28, "m", Zone(5, 30), "me");
        e.SetMode(QueueMode.ZoneOptimized, "me");

        Assert.Equal(busy1.Id, e.NextEligible()!.Id); // nothing current: busiest zone (9) first
        e.SetMode(QueueMode.ManualOrder, "me");
        e.Advance("me"); // current = first map in zone 5
        e.SetMode(QueueMode.ZoneOptimized, "me");
        Assert.Equal(sameAsFirst.Id, e.NextEligible()!.Id);
        Assert.NotEqual(lone.Id, e.NextEligible()!.Id);
    }

    [Fact]
    public void RandomPickIsStableAcrossCallsAndCopies()
    {
        var e = Party();
        for (var i = 0; i < 6; i++) e.AddMap("Nyxxie", 28, "m", Zone(1), "me");
        e.SetMode(QueueMode.RandomOrder, "me");
        var first = e.NextEligible()!.Id;
        for (var i = 0; i < 5; i++) Assert.Equal(first, e.NextEligible()!.Id);
        // Same data in a different list order (as another client might hold it): same pick.
        e.Data.Queue.Reverse();
        Assert.Equal(first, QueuePicker.Pick(e.Data)!.Id);
    }

    [Fact]
    public void ModeChangeUpdatesUpNextButNotDestination()
    {
        var e = Party("Zoey");
        var a = e.AddMap("Zoey", 28, "m", Zone(1), "me");
        var b = e.AddMap("Nyxxie", 28, "m", Zone(1), "me");
        var rev = e.Data.DestinationRevision;
        e.SetMode(QueueMode.OwnerPriority, "me");
        Assert.Equal(MapStatus.UpNext, b.Status);
        Assert.Equal(MapStatus.Waiting, a.Status);
        Assert.Equal(rev, e.Data.DestinationRevision);
    }
}

public class AetheryteResolverTests
{
    private static readonly AetheryteInfo Near = new(1, "Near", 100, 10, 20, 20);
    private static readonly AetheryteInfo Far = new(2, "Far", 100, 10, 35, 35);
    private static readonly AetheryteInfo Elsewhere = new(3, "Elsewhere", 200, 11, 20, 20);
    private static readonly AetheryteInfo[] All = [Near, Far, Elsewhere];
    private static readonly TreasureLocation Treasure = new(100, 10, "Zone", 21, 21, 1, LocationConfidence.Confirmed);
    private static readonly Dictionary<uint, uint> NoFallback = [];

    private static Dictionary<uint, UnlockedAetheryte> Unlocked(params uint[] ids) => ids.ToDictionary(i => i, i => new UnlockedAetheryte(i, 100 + i));

    [Fact]
    public void NearestUnlockedInSameZoneWins()
    {
        var r = AetheryteResolver.Resolve(Treasure, All, Unlocked(1, 2), NoFallback);
        Assert.Equal("Near", r.Recommended!.Aetheryte.Name);
        Assert.Equal(101u, r.Recommended.ListedGilCost);
        Assert.Equal("Far", Assert.Single(r.Alternatives).Aetheryte.Name);
    }

    [Fact]
    public void LockedNearestFallsBackToUnlockedAndSaysSo()
    {
        var r = AetheryteResolver.Resolve(Treasure, All, Unlocked(2), NoFallback);
        Assert.Equal("Far", r.Recommended!.Aetheryte.Name);
        Assert.Contains("Near is closer but not unlocked", r.Note);
    }

    [Fact]
    public void NothingUnlockedRecommendsNearestAsLocked()
    {
        var r = AetheryteResolver.Resolve(Treasure, All, Unlocked(), NoFallback);
        Assert.Equal("Near", r.Recommended!.Aetheryte.Name);
        Assert.False(r.Recommended.Unlocked);
        Assert.Contains("isn't unlocked", r.Note);
    }

    [Fact]
    public void ZoneWithoutAetheryteUsesGameFallback()
    {
        var hinterlands = new TreasureLocation(399, 9, "The Dravanian Hinterlands", 20, 20, 1, LocationConfidence.Confirmed);
        var idyllshire = new AetheryteInfo(75, "Idyllshire", 478, 12, 7, 5);
        var r = AetheryteResolver.Resolve(hinterlands, [idyllshire], Unlocked(75), new Dictionary<uint, uint> { [399] = 75 });
        Assert.Equal("Idyllshire", r.Recommended!.Aetheryte.Name);
        Assert.False(r.Recommended.SameZone);
        Assert.True(float.IsNaN(r.Recommended.MapDistance));
        Assert.Contains("has no aetheryte", r.Note);
    }

    [Fact]
    public void PlayerOverrideWins()
    {
        var r = AetheryteResolver.Resolve(Treasure, All, Unlocked(1, 2), NoFallback, overrideAetheryteId: 2);
        Assert.Equal("Far", r.Recommended!.Aetheryte.Name);
        Assert.True(r.Recommended.IsOverride);
    }

    [Fact]
    public void OtherZonesAetherytesAreNotCandidates()
    {
        var r = AetheryteResolver.Resolve(Treasure, All, Unlocked(1, 2, 3), NoFallback);
        Assert.DoesNotContain(r.Alternatives, o => o.Aetheryte.Name == "Elsewhere");
    }
}

public class TravelAdvisorTests
{
    private static readonly TreasureLocation Dest = new(100, 10, "Heritage Found", 21, 21, 1, LocationConfidence.Confirmed);
    private static readonly AetheryteAdvice Ok = new(new AetheryteOption(new AetheryteInfo(1, "A", 100, 10, 20, 20), 1.4f, true, 100, true, false), [], "");
    private static PlayerTravelState At(uint t, bool combat = false, bool loading = false, bool duty = false) => new(t, combat, loading, duty, false, false);

    [Fact]
    public void ElsewhereSuggestsTeleport()
    {
        var a = TravelAdvisor.Advise(Dest, Ok, At(1), SessionState.Traveling);
        Assert.Equal(PrimaryTravelAction.Teleport, a.Primary);
        Assert.True(a.CanTeleport);
    }

    [Fact]
    public void InZoneSuggestsFlagNotTeleport()
    {
        var a = TravelAdvisor.Advise(Dest, Ok, At(100), SessionState.Traveling);
        Assert.Equal(PrimaryTravelAction.PlaceFlag, a.Primary);
        Assert.True(a.AlreadyInZone);
    }

    [Theory]
    [InlineData(true, false, false, "combat")]
    [InlineData(false, true, false, "Loading")]
    [InlineData(false, false, true, "duty")]
    public void RestrictedStatesBlockTeleportWithReason(bool combat, bool loading, bool duty, string reasonPart)
    {
        var a = TravelAdvisor.Advise(Dest, Ok, At(1, combat, loading, duty), SessionState.Traveling);
        Assert.False(a.CanTeleport);
        Assert.Contains(reasonPart, a.TeleportBlockedReason);
        Assert.Equal(PrimaryTravelAction.PlaceFlag, a.Primary);
    }

    [Fact]
    public void NoTeleportPromptWhileStillInsideTheMap()
    {
        var a = TravelAdvisor.Advise(Dest, Ok, At(1), SessionState.InsideTreasureDungeon);
        Assert.False(a.CanTeleport);
        Assert.Contains("still in the current map", a.TeleportBlockedReason);
    }

    [Fact]
    public void LockedAetheryteBlocksTeleport()
    {
        var locked = new AetheryteAdvice(Ok.Recommended! with { Unlocked = false }, [], "");
        Assert.False(TravelAdvisor.Advise(Dest, locked, At(1), SessionState.Traveling).CanTeleport);
    }

    [Fact]
    public void UnknownLocationOffersNothing()
    {
        var a = TravelAdvisor.Advise(null, null, At(1), SessionState.WaitingForMapLocation);
        Assert.Equal(PrimaryTravelAction.None, a.Primary);
    }
}

public class TypedCoordinateTests
{
    private static TreasureCatalog Catalog() => new(
        [new TreasureRank(1, "Timeworn Leather Map", 1, 2001087, "Leather Treasure Map", 1, false)],
        [new TreasureSpot(1, 22, 138, 18, "Western La Noscea", 160, 0, 106, 24.7f, 23.6f)],
        maps: [new MapInfo(18, 138, "s1f4/00", 100, 0, 0)]);

    [Fact]
    public void NearbyTypedCoordinatesSnapToSpot()
    {
        var l = Catalog().FromTypedCoordinates(1, 138, "Western La Noscea", 24.5f, 23.9f)!;
        Assert.Equal(22, l.SpotIndex);
        Assert.Equal(LocationConfidence.Manual, l.Confidence);
        Assert.Equal(160f, l.WorldX);
    }

    [Fact]
    public void FarTypedCoordinatesKeepTypedPointWithWorldPosition()
    {
        var l = Catalog().FromTypedCoordinates(1, 138, "Western La Noscea", 30f, 30f)!;
        Assert.Null(l.SpotIndex);
        Assert.Equal(30f, MapCoordinates.WorldToMap(l.WorldX!.Value, 100, 0), 2);
    }

    [Fact]
    public void OutOfRangeIsRejected()
    {
        Assert.Null(Catalog().FromTypedCoordinates(1, 138, "x", 0f, 99f));
    }
}

public class NoticeTests
{
    [Fact]
    public void RateLimiterAllowsOncePerCooldownPerKey()
    {
        var clock = new ManualClock(Fixtures.T0);
        var r = new NoticeRateLimiter(clock, TimeSpan.FromSeconds(30));
        Assert.True(r.TryAcquire("a"));
        Assert.False(r.TryAcquire("a"));
        Assert.True(r.TryAcquire("b"));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(r.TryAcquire("a"));
    }

    [Fact]
    public void NeutralMessagesHaveNoKittyTalk()
    {
        Assert.DoesNotContain("kitty", KittyMessages.NextDestination(false, "Zoey", "Il Mheg"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Kitty Express", KittyMessages.NextDestination(true, "Zoey", "Il Mheg"));
    }
}
