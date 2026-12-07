using LootKitty.Core.Dungeon;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class DoorDemocracyTests
{
    private const string Nyx = "Nyxxie@Lamia", Zoey = "Zoey@Lamia", Lily = "Lily@Lamia", Kupo = "Kupo@Lamia";

    /// <summary>Four players, Zoey's map current and inside its dungeon.</summary>
    private static (SessionEngine Engine, ManualClock Clock, Guid Map) InDungeon()
    {
        var (e, clock) = Fixtures.NewSession();
        foreach (var n in new[] { "Zoey", "Lily", "Kupo" }) e.AddParticipant(n, "Lamia", hasPlugin: true, Nyx);
        var map = e.AddMap("Zoey", 28, "Br'aaxskin", Fixtures.Heritage(), Nyx).Id;
        Assert.True(e.Advance(Nyx).Ok);
        e.ForceState(SessionState.InsideTreasureDungeon, "test", Nyx);
        return (e, clock, map);
    }

    private static Guid Open(SessionEngine e, VotingMode mode, int seconds = 30, int floor = 1, IReadOnlyList<string>? choices = null)
    {
        var id = Guid.NewGuid();
        Assert.True(e.OpenDecision(id, floor, choices ?? Voting.TwoDoors, mode, seconds, Nyx).Ok);
        return id;
    }

    private static VoteTally Tally(SessionEngine e, Guid id, ManualClock c) => Voting.Tally(e.Data.Decisions.Single(d => d.Id == id), c.Now);

    [Fact]
    public void Majority_counts_percentages_who_voted_and_time_left()
    {
        var (e, clock, _) = InDungeon();
        var id = Open(e, VotingMode.Majority);
        Assert.Equal(SessionState.DungeonDecision, e.State);
        e.CastVote(id, 0, Nyx);
        e.CastVote(id, 1, Zoey);
        e.CastVote(id, 1, Lily);
        clock.Advance(TimeSpan.FromSeconds(10));
        var t = Tally(e, id, clock);
        Assert.Equal([1, 2], t.Counts);
        Assert.Equal(66.7, Math.Round(t.Percent(1), 1));
        Assert.Equal([Lily, Nyx, Zoey], t.Voted);
        Assert.Equal(TimeSpan.FromSeconds(20), t.Remaining);
        Assert.False(t.Closed);
        Assert.Equal(1, t.Winner);
    }

    [Fact]
    public void Votes_can_change_until_the_timer_ends_then_are_refused()
    {
        var (e, clock, _) = InDungeon();
        var id = Open(e, VotingMode.Majority, seconds: 20);
        e.CastVote(id, 0, Zoey);
        Assert.True(e.CastVote(id, 1, Zoey).Ok);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.False(e.CastVote(id, 0, Zoey).Ok);
        var t = Tally(e, id, clock);
        Assert.True(t.Closed);
        Assert.Equal(1, t.Winner);
        Assert.False(e.CastVote(id, 0, "Stranger@Lamia").Ok);
    }

    [Fact]
    public void Host_can_close_early()
    {
        var (e, clock, _) = InDungeon();
        var id = Open(e, VotingMode.Majority, seconds: 60);
        e.CastVote(id, 0, Zoey);
        Assert.True(e.CloseDecision(id, Nyx).Ok);
        Assert.False(e.CastVote(id, 1, Lily).Ok);
        Assert.True(Tally(e, id, clock).Closed);
    }

    [Fact]
    public void A_tie_has_no_winner_in_majority_but_a_stable_random_one_with_the_tie_breaker()
    {
        var (e, clock, _) = InDungeon();
        var majority = Open(e, VotingMode.Majority);
        e.CastVote(majority, 0, Zoey);
        e.CastVote(majority, 1, Lily);
        Assert.Null(Tally(e, majority, clock).Winner);
        e.CancelDecision(majority, Nyx);

        var random = Open(e, VotingMode.RandomTieBreaker);
        e.CastVote(random, 0, Zoey);
        e.CastVote(random, 1, Lily);
        var t = Tally(e, random, clock);
        Assert.Equal(Voting.TieBreak(random, 2), t.Winner);
        Assert.Equal("Tie broken at random", t.Reason);
        Assert.Equal(t.Winner, Tally(e, random, clock).Winner);
    }

    [Fact]
    public void Tie_breaker_spreads_over_the_options()
    {
        var seen = Enumerable.Range(0, 200).Select(_ => Voting.TieBreak(Guid.NewGuid(), 3)).ToHashSet();
        Assert.Equal([0, 1, 2], seen.Order());
    }

    [Theory]
    [InlineData(VotingMode.MapOwnerDecides, Zoey)]
    [InlineData(VotingMode.HostDecides, Nyx)]
    public void Decider_modes_follow_the_decider_or_fall_back_to_majority(VotingMode mode, string decider)
    {
        var (e, clock, _) = InDungeon();
        var id = Open(e, mode);
        Assert.Equal(decider, e.Data.Decisions.Single().DeciderKey);
        var others = new[] { Nyx, Zoey, Lily, Kupo }.Where(k => k != decider).ToList();
        foreach (var k in others) e.CastVote(id, 1, k);
        Assert.Equal(1, Tally(e, id, clock).Winner);
        Assert.Contains("didn't vote", Tally(e, id, clock).Reason);
        e.CastVote(id, 0, decider);
        Assert.Equal(0, Tally(e, id, clock).Winner);
        Assert.Contains("decided", Tally(e, id, clock).Reason);
    }

    [Fact]
    public void Door_captain_rotates_through_the_party()
    {
        var (e, _, _) = InDungeon();
        var captains = new List<string?>();
        for (var i = 0; i < 5; i++)
        {
            var id = Open(e, VotingMode.RotatingCaptain, floor: i + 1);
            captains.Add(e.Data.Decisions.Single(d => d.Id == id).DeciderKey);
            e.RecordOutcome(id, 0, DecisionResult.Success, null, false, Nyx);
        }
        Assert.Equal([Nyx, Zoey, Lily, Kupo, Nyx], captains);
    }

    [Fact]
    public void Only_one_vote_at_a_time_and_choices_are_checked()
    {
        var (e, _, _) = InDungeon();
        Open(e, VotingMode.Majority);
        Assert.False(e.OpenDecision(Guid.NewGuid(), 1, Voting.TwoDoors, VotingMode.Majority, 30, Nyx).Ok);
        var (e2, _, _) = InDungeon();
        Assert.False(e2.OpenDecision(Guid.NewGuid(), 1, ["Only"], VotingMode.Majority, 30, Nyx).Ok);
        Assert.False(e2.OpenDecision(Guid.NewGuid(), 1, Voting.TwoDoors, VotingMode.Majority, 999, Nyx).Ok);
        Assert.True(e2.OpenDecision(Guid.NewGuid(), 1, Voting.ThreeDoors, VotingMode.Majority, 0, Nyx).Ok);
    }

    [Fact]
    public void Outcome_is_separate_from_the_vote_and_moves_the_state()
    {
        var (e, clock, _) = InDungeon();
        var id = Open(e, VotingMode.Majority);
        e.CastVote(id, 0, Nyx);
        e.CastVote(id, 0, Zoey);
        // The party went right anyway, Lily opened it, and it worked.
        Assert.True(e.RecordOutcome(id, 1, DecisionResult.Success, Lily, false, Nyx).Ok);
        var d = e.Data.Decisions.Single();
        Assert.Equal(0, Voting.Tally(d, clock.Now).Winner);
        Assert.Equal((1, Lily), (d.ActualChoice!.Value, d.SelectorKey));
        Assert.Equal(SessionState.InsideTreasureDungeon, e.State);
        Assert.Null(e.ActiveDecision);

        var next = Open(e, VotingMode.Majority, floor: 2);
        Assert.True(e.RecordOutcome(next, 0, DecisionResult.Failure, null, false, Nyx).Ok);
        Assert.Equal(SessionState.RecordingRewards, e.State);
        Assert.False(e.RecordOutcome(next, 0, DecisionResult.Failure, "Stranger@Lamia", false, Nyx).Ok);
    }

    [Fact]
    public void Cancelling_returns_to_the_dungeon()
    {
        var (e, _, _) = InDungeon();
        var id = Open(e, VotingMode.Majority);
        Assert.True(e.CancelDecision(id, Nyx).Ok);
        Assert.Equal(SessionState.InsideTreasureDungeon, e.State);
        Assert.False(e.CastVote(id, 0, Zoey).Ok);
    }

    [Fact]
    public void Luck_goes_to_the_door_opener_only_with_streaks_and_final_chambers()
    {
        var (e, _, _) = InDungeon();
        void Door(DecisionResult r, string? selector, bool final = false)
        {
            var id = Open(e, VotingMode.Majority, floor: e.Data.Decisions.Count + 1);
            foreach (var k in new[] { Nyx, Zoey, Lily, Kupo }) e.CastVote(id, 0, k);
            e.RecordOutcome(id, 0, r, selector, final, Nyx);
            if (e.State == SessionState.RecordingRewards) e.ForceState(SessionState.InsideTreasureDungeon, "test", Nyx);
        }
        Door(DecisionResult.Success, Zoey);
        Door(DecisionResult.Success, Zoey);
        Door(DecisionResult.Success, Zoey, final: true);
        Door(DecisionResult.Failure, Lily);
        Door(DecisionResult.Failure, Lily);
        Door(DecisionResult.Success, Lily);
        Door(DecisionResult.Failure, null); // unattributed: nobody's luck

        var lines = LuckStats.Lines(e.Data).ToDictionary(l => l.Key);
        Assert.Equal((3, 0, 1, 3, 3), (lines[Zoey].Successes, lines[Zoey].Failures, lines[Zoey].FinalChambers, lines[Zoey].CurrentStreak, lines[Zoey].LongestWinStreak));
        Assert.Equal((1, 2, 2, 1), (lines[Lily].Successes, lines[Lily].Failures, lines[Lily].LongestLoseStreak, lines[Lily].CurrentStreak));
        Assert.Equal(0, lines[Nyx].Doors); // voted every time, opened nothing
        Assert.Equal(0, lines[Kupo].Doors);

        var awards = LuckStats.Awards(lines.Values, new HashSet<string>(), teasing: true).ToDictionary(a => a.Title);
        Assert.Equal("Zoey", awards["Lucky Kitty"].Name);
        Assert.Equal("Lily", awards["Unlucky Kitty"].Name);
        Assert.Equal("Zoey", awards["Door Whisperer"].Name);
        Assert.Equal("Lily", awards["Door Disaster"].Name);

        var neutral = LuckStats.Awards(lines.Values, new HashSet<string> { Lily }, teasing: false).Select(a => a.Title).ToList();
        Assert.Contains("Best door record", neutral);
        Assert.DoesNotContain("Toughest door luck", neutral); // Lily left herself out
    }

    [Fact]
    public void One_lucky_door_is_not_enough_for_a_rate_award()
    {
        var (e, _, _) = InDungeon();
        var id = Open(e, VotingMode.Majority);
        e.RecordOutcome(id, 0, DecisionResult.Success, Kupo, false, Nyx);
        var awards = LuckStats.Awards(LuckStats.Lines(e.Data), new HashSet<string>(), true);
        Assert.DoesNotContain(awards, a => a.Title is "Lucky Kitty" or "Unlucky Kitty" or "Door Whisperer");
    }

    [Fact]
    public void Portal_magnet_and_repellent_count_owned_maps()
    {
        var (e, _) = Fixtures.NewSession();
        e.AddParticipant("Zoey", "Lamia", hasPlugin: true, Nyx);
        for (var i = 0; i < 3; i++)
        {
            var zoeys = e.AddMap("Zoey", 28, "x", null, Nyx);
            if (i == 0) e.SetMapStatus(zoeys.Id, MapStatus.PortalOpened, Nyx);
            e.SetMapStatus(zoeys.Id, MapStatus.Completed, Nyx);
            e.SetMapStatus(e.AddMap("Nyxxie", 28, "x", null, Nyx).Id, MapStatus.Completed, Nyx);
        }
        var awards = LuckStats.Awards(LuckStats.Lines(e.Data), new HashSet<string>(), true).ToDictionary(a => a.Title);
        Assert.Equal("Zoey", awards["Portal Magnet"].Name);
        Assert.Equal("Nyxxie", awards["Portal Repellent"].Name);
    }
}
