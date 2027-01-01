using LootKitty.Core.Dungeon;
using LootKitty.Core.Economy;
using LootKitty.Core.Notifications;
using LootKitty.Core.Overlay;
using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

/// <summary>Phase 7: overlay modes, the notice queue, arrival notices, price retries, history deletion.</summary>
public class Phase7Tests
{
    private const string Nyx = "Nyxxie@Lamia";

    [Fact]
    public void Overlay_follows_the_night_travel_treasure_vote_result_then_rewards()
    {
        var (e, clock) = Fixtures.NewSession();
        e.AddParticipant("Zoey", "Lamia", hasPlugin: true, Nyx);
        var map = e.AddMap("Zoey", 28, "Br'aaxskin", Fixtures.Heritage(), Nyx).Id;
        e.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(30, 30), Nyx);
        Assert.True(e.Advance(Nyx).Ok);
        Assert.Equal(OverlayMode.Travel, OverlayModes.For(e.Data, clock.Now));

        e.ForceState(SessionState.InsideTreasureDungeon, "test", Nyx);
        Assert.Equal(OverlayMode.Treasure, OverlayModes.For(e.Data, clock.Now));

        var vote = Guid.NewGuid();
        Assert.True(e.OpenDecision(vote, 1, Voting.TwoDoors, VotingMode.Majority, 30, Nyx).Ok);
        Assert.Equal(OverlayMode.Vote, OverlayModes.For(e.Data, clock.Now));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(OverlayMode.Vote, OverlayModes.For(e.Data, clock.Now)); // the result stays a minute
        clock.Advance(OverlayModes.VoteResultTime);
        Assert.Equal(OverlayMode.Treasure, OverlayModes.For(e.Data, clock.Now)); // the vote has nothing more to show, recorded or not
        Assert.True(e.RecordOutcome(vote, 1, DecisionResult.Success, Nyx, false, Nyx).Ok);
        Assert.Equal(OverlayMode.Treasure, OverlayModes.For(e.Data, clock.Now));

        e.SetMapStatus(map, MapStatus.Completed, Nyx);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(OverlayMode.AfterMap, OverlayModes.For(e.Data, clock.Now));
        Assert.Equal(map, OverlayModes.RewardsMap(e.Data, clock.Now)?.Id);
        clock.Advance(OverlayModes.AfterMapTime);
        Assert.NotEqual(OverlayMode.AfterMap, OverlayModes.For(e.Data, clock.Now));
        Assert.Null(OverlayModes.LastFinished(e.Data, clock.Now));
    }

    [Fact]
    public void Overlay_has_nothing_to_show_without_a_session()
    {
        var (e, clock) = Fixtures.NewSession();
        Assert.True(e.End(Nyx).Ok);
        Assert.Equal(OverlayMode.NoSession, OverlayModes.For(e.Data, clock.Now));
    }

    [Fact]
    public void Notice_queue_spaces_lines_drops_repeats_and_the_oldest_backlog()
    {
        var clock = new ManualClock(Fixtures.T0);
        var q = new NoticeQueue(clock, TimeSpan.FromSeconds(2), maxQueued: 3);
        Assert.True(q.Enqueue("a", "A"));
        Assert.False(q.Enqueue("a", "A again")); // within its cooldown
        Assert.Equal("A", q.Next());
        Assert.Null(q.Next()); // empty

        Assert.True(q.Enqueue("b", "B"));
        Assert.Null(q.Next()); // two seconds haven't passed since A
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("B", q.Next());

        // A loading screen's worth: only the newest three survive.
        foreach (var k in new[] { "1", "2", "3", "4", "5" }) q.Enqueue(k, k);
        Assert.Equal(3, q.Waiting);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("3", q.Next());

        clock.Advance(NoticeQueue.DefaultCooldown);
        Assert.True(q.Enqueue("a", "A later"));
        Assert.True(q.Enqueue("x", "X", TimeSpan.Zero));
        Assert.True(q.Enqueue("x", "X", TimeSpan.Zero)); // no cooldown asked for
    }

    [Fact]
    public void Arrival_notices_once_per_destination_and_only_after_someone_waited()
    {
        var a = new ArrivalNotices();
        Assert.Null(a.Check(1, meAtTreasure: false, 0, 4, true));
        Assert.Contains("1/4", a.Check(1, true, 1, 4, true));
        Assert.Null(a.Check(1, true, 2, 4, true)); // said once
        Assert.Contains("All 4", a.Check(1, true, 4, 4, true));
        Assert.Null(a.Check(1, true, 4, 4, true));

        // Next map: everyone arrives at once, so nobody waited and nothing is said.
        Assert.Null(a.Check(2, true, 4, 4, false));
        // Solo: nothing to wait for.
        Assert.Null(new ArrivalNotices().Check(1, true, 1, 1, true));
        Assert.Equal("Waiting for the party: 2/3 at the treasure.", new ArrivalNotices().Check(5, true, 2, 3, false));
    }

    [Fact]
    public void Loot_summary_reads_naturally()
    {
        Assert.Equal("Loot recorded: 3,430 gil, 4 items (~12,000 gil) from Zoey · Br'aaxskin.",
            TrainMessages.LootSummary(false, "Zoey · Br'aaxskin", 3430, 4, 12000));
        Assert.Equal("Loot for the kitty: 1 item from a map.", TrainMessages.LootSummary(true, "a map", 0, 1, 0));
    }

    [Fact]
    public void Price_retries_back_off_and_respect_retry_after()
    {
        Assert.Equal(RetryDelay.First, RetryDelay.After(0));
        Assert.True(RetryDelay.After(2) > RetryDelay.After(1));
        Assert.Equal(RetryDelay.Max, RetryDelay.After(50));
        Assert.Equal(TimeSpan.FromSeconds(90), RetryDelay.After(1, TimeSpan.FromSeconds(90)));
        Assert.Equal(RetryDelay.Max, RetryDelay.After(1, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Deleting_history_keeps_the_running_session()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (done, _) = Fixtures.NewSession();
        repo.Archive(done.Data);
        var (running, _) = Fixtures.NewSession();
        repo.SaveCurrent(running.Data);

        Assert.Single(repo.ListHistory(TimeProvider.System));
        Assert.Equal(1, repo.DeleteHistory());
        Assert.Empty(repo.ListHistory(TimeProvider.System));
        Assert.Equal(running.Data.SessionId, repo.LoadCurrent().Value?.SessionId);
        Assert.Equal(0, repo.DeleteHistory());
    }
}
