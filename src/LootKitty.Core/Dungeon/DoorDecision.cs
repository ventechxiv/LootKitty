using System.Security.Cryptography;
using System.Text;

namespace LootKitty.Core.Dungeon;

/// <summary>How a Door Democracy vote picks its winner. The party still opens the door by hand.</summary>
public enum VotingMode
{
    /// <summary>Most votes wins; a tie has no winner (the party decides).</summary>
    Majority,
    /// <summary>Like <see cref="Majority"/>, but nobody sees who voted for what (only who has voted).</summary>
    Anonymous,
    /// <summary>The current map's owner decides; majority if they don't vote.</summary>
    MapOwnerDecides,
    /// <summary>Most votes wins; a tie is broken at random (the same pick on every client).</summary>
    RandomTieBreaker,
    /// <summary>The host decides; majority if they don't vote.</summary>
    HostDecides,
    /// <summary>The door captain decides; the captain role passes to the next player each decision.</summary>
    RotatingCaptain,
}

public enum DecisionResult
{
    /// <summary>Not recorded yet.</summary>
    Pending,
    /// <summary>The chosen door opened (next chamber).</summary>
    Success,
    /// <summary>The chosen door didn't open: the run ends.</summary>
    Failure,
}

/// <summary>
/// A decision point in a treasure dungeon (usually a door; any number of choices from 2 to 6, since dungeons differ).
/// The vote and what actually happened are separate: <see cref="ActualChoice"/> may differ from the winning vote, and
/// luck statistics go to <see cref="SelectorKey"/> (who opened the door), never to the voters.
/// </summary>
public sealed class DoorDecision
{
    public Guid Id { get; set; }
    /// <summary>The map whose dungeon this is (null if no current map).</summary>
    public Guid? MapId { get; set; }
    /// <summary>Chamber the door is in (1 = first door).</summary>
    public int Floor { get; set; }
    public List<string> Choices { get; set; } = [];
    public VotingMode Mode { get; set; }
    public DateTimeOffset OpenedUtc { get; set; }
    public DateTimeOffset ClosesUtc { get; set; }
    /// <summary>Set when the host closed the vote early (or an outcome was recorded first).</summary>
    public DateTimeOffset? ClosedUtc { get; set; }
    public bool Cancelled { get; set; }
    /// <summary>"Name@World" of whoever decides in the decider modes (map owner, host, captain).</summary>
    public string? DeciderKey { get; set; }
    /// <summary>Voter "Name@World" → choice index. Players can change their vote until it closes.</summary>
    public Dictionary<string, int> Votes { get; set; } = [];

    public int? ActualChoice { get; set; }
    public DecisionResult Result { get; set; }
    /// <summary>Who opened the door. Null: unattributed (then it counts for nobody's luck).</summary>
    public string? SelectorKey { get; set; }
    /// <summary>The door led to the final chamber.</summary>
    public bool FinalChamber { get; set; }
    public DateTimeOffset? OutcomeUtc { get; set; }

    public bool IsClosed(DateTimeOffset now) => Cancelled || ClosedUtc is not null || now >= ClosesUtc;
    /// <summary>Still waiting for votes or an outcome.</summary>
    public bool IsActive => !Cancelled && Result == DecisionResult.Pending;
}

public sealed record VoteTally(
    IReadOnlyList<int> Counts,
    int TotalVotes,
    IReadOnlyList<string> Voted,
    TimeSpan Remaining,
    bool Closed,
    /// <summary>Winning choice (or the one leading while open); null for no votes or an unbroken tie.</summary>
    int? Winner,
    string Reason)
{
    public double Percent(int choice) => TotalVotes == 0 ? 0 : 100.0 * Counts[choice] / TotalVotes;
}

public static class Voting
{
    public static readonly IReadOnlyList<string> TwoDoors = ["Left", "Right"];
    public static readonly IReadOnlyList<string> ThreeDoors = ["Left", "Right", "Middle"];
    public const int MaxChoices = 6;
    public const int MaxSeconds = 300;

    public static string Label(VotingMode m) => m switch
    {
        VotingMode.Majority => "Majority vote",
        VotingMode.Anonymous => "Anonymous vote",
        VotingMode.MapOwnerDecides => "Map owner decides",
        VotingMode.RandomTieBreaker => "Majority, random tie breaker",
        VotingMode.HostDecides => "Host decides",
        VotingMode.RotatingCaptain => "Rotating door captain",
        _ => m.ToString(),
    };

    public static bool HasDecider(VotingMode m) => m is VotingMode.MapOwnerDecides or VotingMode.HostDecides or VotingMode.RotatingCaptain;

    /// <summary>Counts and winner. Pure: every client gets the same answer from the same decision.</summary>
    public static VoteTally Tally(DoorDecision d, DateTimeOffset now)
    {
        var counts = new int[d.Choices.Count];
        foreach (var c in d.Votes.Values)
            if (c >= 0 && c < counts.Length) counts[c]++;
        var total = counts.Sum();
        var closed = d.IsClosed(now);
        var remaining = closed ? TimeSpan.Zero : d.ClosesUtc - now;
        var voted = d.Votes.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

        if (HasDecider(d.Mode) && d.DeciderKey is { } decider && d.Votes.TryGetValue(decider, out var pick) && pick >= 0 && pick < counts.Length)
            return new(counts, total, voted, remaining, closed, pick, $"{NameOf(decider)} decided");

        var (winner, reason) = MajorityWinner(d, counts, total);
        if (HasDecider(d.Mode) && total > 0)
            reason = d.DeciderKey is null ? reason + " (nobody to decide)" : $"{NameOf(d.DeciderKey)} didn't vote; {reason.ToLowerInvariant()}";
        return new(counts, total, voted, remaining, closed, winner, reason);
    }

    private static (int?, string) MajorityWinner(DoorDecision d, int[] counts, int total)
    {
        if (total == 0) return (null, "No votes");
        var top = counts.Max();
        var tied = Enumerable.Range(0, counts.Length).Where(i => counts[i] == top).ToList();
        if (tied.Count == 1) return (tied[0], "Most votes");
        if (d.Mode == VotingMode.RandomTieBreaker) return (tied[TieBreak(d.Id, tied.Count)], "Tie broken at random");
        return (null, "Tie: the party decides");
    }

    /// <summary>Same on every client: derived from the decision id.</summary>
    public static int TieBreak(Guid decisionId, int options)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("lootkitty-tie-v1|" + decisionId.ToString("D")));
        return (int)(BitConverter.ToUInt32(hash, 0) % (uint)options);
    }

    public static string NameOf(string key) => key.Split('@')[0];
}
