using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class QueueTests
{
    [Fact]
    public void FirstAddedMapIsUpNext()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", null, "me");
        var b = engine.AddMap("Zoey", 28, "Br'aaxskin Map", null, "me");
        Assert.Equal(MapStatus.UpNext, a.Status);
        Assert.Equal(MapStatus.Waiting, b.Status);
    }

    [Fact]
    public void AdvanceToMapWithLocationGoesTraveling()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        var rev = engine.Data.DestinationRevision;
        var r = engine.Advance("me");
        Assert.True(r.Ok);
        Assert.Equal(SessionState.Traveling, engine.State);
        Assert.Equal(a.Id, engine.CurrentEntry?.Id);
        Assert.Equal(MapStatus.Traveling, a.Status);
        Assert.Equal(rev + 1, engine.Data.DestinationRevision);
    }

    [Fact]
    public void AdvanceToMapWithoutLocationWaitsForLocation()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", null, "me");
        var r = engine.Advance("me");
        Assert.Equal(SessionState.WaitingForMapLocation, engine.State);
        Assert.Contains("needs a location", r.Message);
    }

    [Fact]
    public void AdvanceRefusedInsideDungeonUnlessHostOverride()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        var b = engine.AddMap("Zoey", 28, "Br'aaxskin Map", Fixtures.Heritage(10, 10), "me");
        engine.Advance("me");
        engine.ForceState(SessionState.InsideTreasureDungeon, "portal", "me");

        Assert.False(engine.Advance("me").Ok);
        Assert.Equal(a.Id, engine.CurrentEntry?.Id);

        Assert.True(engine.Advance("host", hostOverride: true).Ok);
        Assert.Equal(b.Id, engine.CurrentEntry?.Id);
        Assert.Equal(MapStatus.Completed, a.Status);
        Assert.Equal(SessionState.Traveling, engine.State);
    }

    [Fact]
    public void AfterRewardsAdvanceCompletesCurrentAndMovesThroughAdvancingQueue()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        engine.AddMap("Zoey", 28, "Br'aaxskin Map", Fixtures.Heritage(10, 10), "me");
        engine.Advance("me");
        foreach (var s in new[] { SessionState.GatheringAtTreasure, SessionState.TreasureCombat, SessionState.RecordingRewards })
            engine.TransitionTo(s, "", "me");
        engine.Advance("me");
        Assert.Equal(MapStatus.Completed, a.Status);
        Assert.Equal(1, engine.CompletedCount);
        var last = engine.Data.Transitions.TakeLast(2).ToList();
        Assert.Equal(SessionState.AdvancingQueue, last[0].To);
        Assert.Equal(SessionState.Traveling, last[1].To);
        Assert.All(last, t => Assert.False(t.IsOverride));
    }

    [Fact]
    public void SkippingAnUnstartedMapMarksItSkipped()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", null, "me");
        engine.AddMap("Zoey", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        engine.Advance("me"); // a is current, waiting for location
        engine.Advance("me"); // give up on a
        Assert.Equal(MapStatus.Skipped, a.Status);
        Assert.Equal(0, engine.CompletedCount);
    }

    [Fact]
    public void EmptyQueueReturnsToPreparing()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        engine.Advance("me");
        engine.TransitionTo(SessionState.GatheringAtTreasure, "", "me");
        engine.TransitionTo(SessionState.TreasureCombat, "", "me");
        engine.TransitionTo(SessionState.RecordingRewards, "", "me");
        var r = engine.Advance("me");
        Assert.Equal("No more maps in the queue", r.Message);
        Assert.Null(engine.CurrentEntry);
        Assert.Equal(SessionState.Preparing, engine.State);
    }

    [Fact]
    public void StaleDestinationRevisionIsDetected()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        engine.AddMap("Zoey", 28, "Br'aaxskin Map", Fixtures.Heritage(10, 10), "me");
        engine.Advance("me");
        var drawnFor = engine.Data.DestinationRevision;
        Assert.True(engine.IsDestinationCurrent(drawnFor));

        // Host corrects the current map's location before anyone clicks Teleport.
        engine.SetLocation(a.Id, Fixtures.Heritage(30, 30), "host");
        Assert.False(engine.IsDestinationCurrent(drawnFor));

        drawnFor = engine.Data.DestinationRevision;
        engine.Advance("host");
        Assert.False(engine.IsDestinationCurrent(drawnFor));
    }

    [Fact]
    public void LocationChangeOnNonCurrentMapDoesNotBumpDestination()
    {
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        var b = engine.AddMap("Zoey", 28, "Br'aaxskin Map", null, "me");
        engine.Advance("me");
        var rev = engine.Data.DestinationRevision;
        engine.SetLocation(b.Id, Fixtures.Heritage(5, 5), "me");
        Assert.Equal(rev, engine.Data.DestinationRevision);
    }

    [Fact]
    public void MoveReordersAndRecomputesUpNext()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("A", 28, "m", null, "me");
        var b = engine.AddMap("B", 28, "m", null, "me");
        Assert.True(engine.MoveMap(1, 0, "me").Ok);
        Assert.Equal(b.Id, engine.Data.Queue[0].Id);
        Assert.Equal(MapStatus.UpNext, b.Status);
        Assert.Equal(MapStatus.Waiting, a.Status);
        Assert.False(engine.MoveMap(0, 5, "me").Ok);
    }

    [Fact]
    public void CurrentMapCannotBeRemovedWhileInsideIt()
    {
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("A", 28, "m", Fixtures.Heritage(), "me");
        engine.Advance("me");
        engine.ForceState(SessionState.TreasureCombat, "", "me");
        Assert.False(engine.RemoveMap(a.Id, "me").Ok);
    }

    [Fact]
    public void ZoneChangeAloneNeverAdvances()
    {
        // The engine has no zone input at all: only Advance() moves the queue. This pins that design.
        var (engine, _) = Fixtures.NewSession();
        var a = engine.AddMap("A", 28, "m", Fixtures.Heritage(), "me");
        engine.Advance("me");
        engine.TransitionTo(SessionState.GatheringAtTreasure, "arrived", "me");
        engine.TransitionTo(SessionState.Traveling, "left zone", "me");
        Assert.Equal(a.Id, engine.CurrentEntry?.Id);
        Assert.Equal(MapStatus.Traveling, a.Status);
    }
}
