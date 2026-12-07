using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Dungeon;

/// <summary>One player's door and portal record. Doors count only for the player who opened them, never the voters.</summary>
public sealed record LuckLine(
    string Key,
    string Name,
    int Successes,
    int Failures,
    int FinalChambers,
    /// <summary>Positive: doors in a row that opened; negative: in a row that didn't.</summary>
    int CurrentStreak,
    int LongestWinStreak,
    int LongestLoseStreak,
    int MapsCompleted,
    int Portals)
{
    public int Doors => Successes + Failures;
    public double? SuccessRate => Doors == 0 ? null : (double)Successes / Doors;
    public double? PortalRate => MapsCompleted == 0 ? null : (double)Portals / MapsCompleted;
}

public sealed record Award(string Title, string Name, string Key, string Detail);

/// <summary>
/// Lucky/Unlucky Kitty and friends. For fun only: nobody can influence the game's random numbers. Rates need a minimum
/// number of doors or maps, so one lucky door doesn't make anyone the luckiest kitty.
/// </summary>
public static class LuckStats
{
    public const int MinDoorsForRate = 3;
    public const int MinMapsForPortalRate = 3;
    public const string Disclaimer = "Just for fun: doors and portals are pure chance, and nobody can change the odds.";

    public static IReadOnlyList<LuckLine> Lines(SessionData d)
    {
        var lines = new List<LuckLine>();
        foreach (var p in d.Participants)
        {
            var doors = d.Decisions
                .Where(x => !x.Cancelled && x.SelectorKey == p.Key && x.Result != DecisionResult.Pending)
                .OrderBy(x => x.OutcomeUtc)
                .ToList();
            int streak = 0, bestWin = 0, bestLose = 0;
            foreach (var door in doors)
            {
                var win = door.Result == DecisionResult.Success;
                streak = win ? Math.Max(streak, 0) + 1 : Math.Min(streak, 0) - 1;
                bestWin = Math.Max(bestWin, streak);
                bestLose = Math.Max(bestLose, -streak);
            }
            var owned = d.Queue.Where(e => e.Owner == p.Name && e.Status == MapStatus.Completed).ToList();
            lines.Add(new LuckLine(p.Key, p.Name,
                doors.Count(x => x.Result == DecisionResult.Success),
                doors.Count(x => x.Result == DecisionResult.Failure),
                doors.Count(x => x.Result == DecisionResult.Success && x.FinalChamber),
                streak, bestWin, bestLose,
                owned.Count,
                owned.Count(e => e.Portal == PortalOutcome.PortalOpened)));
        }
        return lines;
    }

    /// <param name="excluded">Keys of players who left themselves out of rankings.</param>
    /// <param name="teasing">False: neutral titles.</param>
    public static IReadOnlyList<Award> Awards(IEnumerable<LuckLine> all, IReadOnlySet<string> excluded, bool teasing)
    {
        var lines = all.Where(l => !excluded.Contains(l.Key)).ToList();
        var awards = new List<Award>();
        string T(string teasingTitle, string neutral) => teasing ? teasingTitle : neutral;

        var rated = lines.Where(l => l.Doors >= MinDoorsForRate).ToList();
        var lucky = rated.Where(l => l.Successes > 0).OrderByDescending(l => l.SuccessRate).ThenByDescending(l => l.Doors).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (lucky is not null)
            awards.Add(new(T("Lucky Kitty", "Best door record"), lucky.Name, lucky.Key, $"{lucky.Successes}/{lucky.Doors} doors opened"));
        var unlucky = rated.Where(l => l.Failures > 0 && l.Key != lucky?.Key).OrderBy(l => l.SuccessRate).ThenByDescending(l => l.Doors).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (unlucky is not null)
            awards.Add(new(T("Unlucky Kitty", "Toughest door luck"), unlucky.Name, unlucky.Key, $"{unlucky.Successes}/{unlucky.Doors} doors opened"));

        var whisperer = lines.Where(l => l.Successes >= 2).OrderByDescending(l => l.Successes).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (whisperer is not null)
            awards.Add(new(T("Door Whisperer", "Most doors opened"), whisperer.Name, whisperer.Key, $"{whisperer.Successes} doors opened"));
        var disaster = lines.Where(l => l.Failures >= 2).OrderByDescending(l => l.Failures).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (disaster is not null)
            awards.Add(new(T("Door Disaster", "Most doors that didn't open"), disaster.Name, disaster.Key, $"{disaster.Failures} doors that didn't open"));

        var magnet = lines.Where(l => l.Portals >= 1).OrderByDescending(l => l.Portals).ThenByDescending(l => l.PortalRate).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (magnet is not null)
            awards.Add(new(T("Portal Magnet", "Most portals"), magnet.Name, magnet.Key, $"{magnet.Portals} portals from {magnet.MapsCompleted} maps"));
        var repellent = lines.Where(l => l.MapsCompleted >= MinMapsForPortalRate && l.Portals == 0).OrderByDescending(l => l.MapsCompleted).ThenBy(l => l.Key, StringComparer.Ordinal).FirstOrDefault();
        if (repellent is not null)
            awards.Add(new(T("Portal Repellent", "No portals yet"), repellent.Name, repellent.Key, $"0 portals from {repellent.MapsCompleted} maps"));
        return awards;
    }
}
