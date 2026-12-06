using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class SessionStateTests
{
    [Fact]
    public void NewSessionStartsInPreparingWithLocalPlayer()
    {
        var (engine, _) = Fixtures.NewSession();
        Assert.Equal(SessionState.Preparing, engine.State);
        var me = Assert.Single(engine.Data.Participants);
        Assert.True(me.IsLocalPlayer);
        Assert.True(me.HasPlugin);
        Assert.Single(engine.Data.Transitions);
        Assert.Equal(SessionState.Idle, engine.Data.Transitions[0].From);
    }

    [Fact]
    public void InvalidTransitionIsRejectedAndStateUnchanged()
    {
        var (engine, _) = Fixtures.NewSession();
        var r = engine.TransitionTo(SessionState.InsideTreasureDungeon, "test", "me");
        Assert.False(r.Ok);
        Assert.Equal(SessionState.Preparing, engine.State);
        Assert.Single(engine.Data.Transitions);
    }

    [Fact]
    public void FullMapLoopFollowsRules()
    {
        var (engine, _) = Fixtures.NewSession();
        SessionState[] path =
        [
            SessionState.Traveling, SessionState.GatheringAtTreasure, SessionState.TreasureCombat, SessionState.PortalDecision,
            SessionState.InsideTreasureDungeon, SessionState.DungeonDecision, SessionState.InsideTreasureDungeon,
            SessionState.RecordingRewards, SessionState.AdvancingQueue, SessionState.Traveling,
        ];
        foreach (var s in path) Assert.True(engine.TransitionTo(s, "loop", "me").Ok, $"→ {s}");
        Assert.All(engine.Data.Transitions, t => Assert.False(t.IsOverride));
    }

    [Fact]
    public void ForceStateIsRecordedAsOverride()
    {
        var (engine, _) = Fixtures.NewSession();
        Assert.True(engine.ForceState(SessionState.InsideTreasureDungeon, "host fix", "host").Ok);
        Assert.Equal(SessionState.InsideTreasureDungeon, engine.State);
        Assert.True(engine.Data.Transitions[^1].IsOverride);
    }

    [Fact]
    public void EndingMidDungeonCompletesAsOverrideAndSetsEndTime()
    {
        var (engine, clock) = Fixtures.NewSession();
        engine.ForceState(SessionState.InsideTreasureDungeon, "x", "me");
        clock.Advance(TimeSpan.FromHours(2));
        engine.End("me");
        Assert.Equal(SessionState.SessionCompleted, engine.State);
        Assert.Equal(TimeSpan.FromHours(2), engine.Data.Duration(clock.GetUtcNow()));
        Assert.False(engine.IsActive);
    }

    [Fact]
    public void EveryStateHasAWayOut()
    {
        foreach (var s in Enum.GetValues<SessionState>())
            Assert.NotEmpty(SessionStateRules.NextStates(s));
    }

    [Fact]
    public void ParticipantsCappedAtEight()
    {
        var (engine, _) = Fixtures.NewSession();
        for (var i = 0; i < 7; i++) Assert.True(engine.AddParticipant($"P{i}", "Lamia", false, "me").Ok);
        Assert.False(engine.AddParticipant("P8", "Lamia", false, "me").Ok);
        Assert.False(engine.AddParticipant("P0", "Lamia", false, "me").Ok);
    }

    [Fact]
    public void LocalPlayerCannotBeRemoved()
    {
        var (engine, _) = Fixtures.NewSession();
        Assert.False(engine.RemoveParticipant(engine.Data.Participants[0].Key, "me").Ok);
    }
}
