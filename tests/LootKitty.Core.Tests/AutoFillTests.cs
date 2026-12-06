using LootKitty.Core.Queue;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

public class AutoFillTests
{
    private static readonly TreasureRank Braax = new(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);

    private static TreasureLocation Spot(int index, LocationConfidence c = LocationConfidence.Confirmed) =>
        new(1191, 50, "Heritage Found", 20 + index, 20, index, c);

    [Fact]
    public void HoldingAMapAddsItOnceWithoutLocation()
    {
        var (engine, _) = Fixtures.NewSession();
        var r1 = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, null, "me");
        var r2 = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, null, "me");
        Assert.Equal(AutoFillAction.Added, r1.Action);
        Assert.Equal(AutoFillAction.None, r2.Action);
        var e = Assert.Single(engine.Data.Queue);
        Assert.Null(e.Location);
        Assert.Equal("Br'aaxskin Map", e.MapType);
    }

    [Fact]
    public void OpeningTheMapFillsTheSpotThenRepeatsAreNoOps()
    {
        var (engine, _) = Fixtures.NewSession();
        MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, null, "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(7), "me");
        Assert.Equal(AutoFillAction.LocationSet, r.Action);
        var events = engine.Data.Events.Count;
        for (var i = 0; i < 10; i++) Assert.Equal(AutoFillAction.None, MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(7), "me").Action);
        Assert.Equal(events, engine.Data.Events.Count);
        Assert.Equal(7, Assert.Single(engine.Data.Queue).Location!.SpotIndex);
    }

    [Fact]
    public void OpeningDirectlyAddsWithSpot()
    {
        var (engine, _) = Fixtures.NewSession();
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(3), "me");
        Assert.Equal(AutoFillAction.Added, r.Action);
        Assert.Equal(LocationConfidence.Confirmed, r.Entry!.Location!.Confidence);
    }

    [Fact]
    public void ConfirmedReadingCorrectsAHandPickedSpot()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Spot(1, LocationConfidence.Manual), "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(5), "me");
        Assert.Equal(AutoFillAction.LocationCorrected, r.Action);
        Assert.Equal(5, Assert.Single(engine.Data.Queue).Location!.SpotIndex);
    }

    [Fact]
    public void LikelySpotNeverOverwritesOrDuplicates()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Spot(1, LocationConfidence.Manual), "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(5, LocationConfidence.Candidate), "me");
        Assert.Equal(AutoFillAction.None, r.Action);
        Assert.Equal(1, Assert.Single(engine.Data.Queue).Location!.SpotIndex);
    }

    [Fact]
    public void LikelyThenConfirmedSameSpotUpgrades()
    {
        var (engine, _) = Fixtures.NewSession();
        MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(4, LocationConfidence.Candidate), "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(4), "me");
        Assert.Equal(AutoFillAction.LocationSet, r.Action);
        Assert.Equal(LocationConfidence.Confirmed, Assert.Single(engine.Data.Queue).Location!.Confidence);
    }

    [Fact]
    public void FinishedMapDoesNotBlockTheNextOne()
    {
        var (engine, _) = Fixtures.NewSession();
        var first = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me").Entry!;
        engine.SetMapStatus(first.Id, MapStatus.Completed, "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(6), "me");
        Assert.Equal(AutoFillAction.Added, r.Action);
        Assert.Equal(2, engine.Data.Queue.Count);
    }

    [Fact]
    public void OtherPlayersEntriesAreLeftAlone()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Zoey", 28, "Br'aaxskin Map", null, "me");
        MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me");
        Assert.Null(engine.Data.Queue[0].Location);
        Assert.Equal(2, engine.Data.Queue.Count);
    }

    [Fact]
    public void RemovedOrSkippedMapIsNotAddedBackWhileStillHeld()
    {
        var (engine, _) = Fixtures.NewSession();
        var e = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me").Entry!;
        engine.RemoveMap(e.Id, "me");
        Assert.Equal(AutoFillAction.None, MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me", allowAdd: false).Action);
        Assert.Equal(AutoFillAction.None, MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, null, "me", allowAdd: false).Action);
        Assert.Empty(engine.Data.Queue);
    }

    [Fact]
    public void HandledHoldingStillFillsInTheSpot()
    {
        var (engine, _) = Fixtures.NewSession();
        MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, null, "me");
        var r = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(4), "me", allowAdd: false);
        Assert.Equal(AutoFillAction.LocationSet, r.Action);
    }

    [Fact]
    public void FinishedSameSpotIsNotQueuedAgainAfterReload()
    {
        var (engine, _) = Fixtures.NewSession();
        var e = MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me").Entry!;
        engine.SetMapStatus(e.Id, MapStatus.Skipped, "me");
        Assert.Equal(AutoFillAction.None, MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me", allowAdd: true).Action);
        Assert.Single(engine.Data.Queue);
    }

    [Fact]
    public void NoActiveSessionDoesNothing()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.End("me");
        Assert.Equal(AutoFillAction.None, MapAutoFill.OnMapHeld(engine, "Nyxxie", Braax, Spot(2), "me").Action);
        Assert.Empty(engine.Data.Queue);
    }
}
