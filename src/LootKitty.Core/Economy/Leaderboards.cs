using LootKitty.Core.Dungeon;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Economy;

public enum BoardPeriod
{
    CurrentSession,
    Today,
    ThisWeek,
    ThisMonth,
    AllTime,
}

public enum BoardCategory
{
    MapsCompleted,
    PortalsGenerated,
    PortalRate,
    DoorSuccesses,
    DoorRate,
    DoorFailures,
    LongestWinStreak,
    LongestLoseStreak,
    FinalChambers,
    DirectGil,
    LootValue,
    EstimatedProfit,
    BestDrop,
    LostKittyIncidents,
}

/// <summary>One leaderboard row. <see cref="Sample"/> is what a rate is based on (maps or doors); shown next to every rate.</summary>
public sealed record BoardRow(int Rank, string Key, string Name, double Value, string Display, int Sample);

public sealed record BoardFilter(string? MapType = null, string? PlayerKey = null);

/// <summary>
/// Session and all-time leaderboards from the sessions on this PC (no public or global board). Players who left
/// themselves out of rankings never appear. Simulated sessions count only on the current-session board.
/// </summary>
public static class Leaderboards
{
    public const int MinSampleForRate = 3;

    public static string Label(BoardCategory c) => c switch
    {
        BoardCategory.MapsCompleted => "Most maps completed",
        BoardCategory.PortalsGenerated => "Most portals",
        BoardCategory.PortalRate => "Best portal rate",
        BoardCategory.DoorSuccesses => "Most doors opened",
        BoardCategory.DoorRate => "Best door success rate",
        BoardCategory.DoorFailures => "Most doors that didn't open",
        BoardCategory.LongestWinStreak => "Longest door winning streak",
        BoardCategory.LongestLoseStreak => "Longest door losing streak",
        BoardCategory.FinalChambers => "Most final chambers",
        BoardCategory.DirectGil => "Most direct gil",
        BoardCategory.LootValue => "Highest estimated loot value",
        BoardCategory.EstimatedProfit => "Highest estimated profit",
        BoardCategory.BestDrop => "Most valuable single drop",
        BoardCategory.LostKittyIncidents => "Most Lost Kitty incidents",
        _ => c.ToString(),
    };

    public static string Label(BoardPeriod p) => p switch
    {
        BoardPeriod.CurrentSession => "Current session",
        BoardPeriod.Today => "Today",
        BoardPeriod.ThisWeek => "This week",
        BoardPeriod.ThisMonth => "This month",
        _ => "All time",
    };

    public static bool UsesPrices(BoardCategory c) => c is BoardCategory.LootValue or BoardCategory.EstimatedProfit or BoardCategory.BestDrop;

    /// <summary>Whether a session started in the period (local time; weeks start on Monday).</summary>
    public static bool InPeriod(SessionData s, BoardPeriod p, DateTimeOffset nowLocal)
    {
        var start = s.StartedUtc.ToOffset(nowLocal.Offset);
        var today = nowLocal.Date;
        return p switch
        {
            BoardPeriod.Today => start.Date == today,
            BoardPeriod.ThisWeek => start.Date >= today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
            BoardPeriod.ThisMonth => start.Year == nowLocal.Year && start.Month == nowLocal.Month,
            _ => true,
        };
    }

    /// <summary>A copy of the session with only the maps (and their doors, loot and costs) of one map type.</summary>
    public static SessionData Filter(SessionData s, BoardFilter f)
    {
        if (f.MapType is null) return s;
        var ids = s.Queue.Where(e => e.MapType == f.MapType).Select(e => (Guid?)e.Id).ToHashSet();
        return new SessionData
        {
            SessionId = s.SessionId, Name = s.Name, StartedUtc = s.StartedUtc, EndedUtc = s.EndedUtc, IsSimulated = s.IsSimulated,
            Participants = s.Participants, FormerMembers = s.FormerMembers,
            Queue = s.Queue.Where(e => ids.Contains(e.Id)).ToList(),
            Decisions = s.Decisions.Where(d => ids.Contains(d.MapId)).ToList(),
            Loot = s.Loot.Concat(s.PrivateLoot).Where(r => ids.Contains(r.MapId)).ToList(),
            Expenses = s.Expenses.Concat(s.PrivateExpenses).Where(r => ids.Contains(r.MapId)).ToList(),
            LostKittyIncidents = s.LostKittyIncidents,
        };
    }

    private sealed class Acc
    {
        public string Name = "";
        public int Maps, Portals, Successes, Failures, FinalChambers, WinStreak, LoseStreak, LostKitty;
        public long Gil, Value, Net, BestDrop;
    }

    /// <param name="excluded">Left out altogether. Who left themselves out of one session (<see cref="SessionData.UnrankedKeys"/>) isn't counted for that one.</param>
    /// <param name="sessions">Already chosen for the period (and including the current one where it belongs).</param>
    /// <param name="price">Used for value, profit and best drop.</param>
    public static IReadOnlyList<BoardRow> Build(IEnumerable<SessionData> sessions, BoardCategory category, BoardFilter filter,
        PriceLookup price, IReadOnlySet<string> excluded, DateTimeOffset now)
    {
        var acc = new Dictionary<string, Acc>();
        IReadOnlyCollection<string> unranked = [];
        Acc Get(string key, string name)
        {
            if (unranked.Contains(key)) return new Acc(); // left themselves out that night: nothing of it counts
            if (!acc.TryGetValue(key, out var a)) acc[key] = a = new Acc();
            if (name.Length > 0) a.Name = name;
            return a;
        }

        foreach (var raw in sessions)
        {
            var s = Filter(raw, filter);
            unranked = raw.UnrankedKeys;
            foreach (var line in LuckStats.Lines(s))
            {
                var a = Get(line.Key, line.Name);
                a.Maps += line.MapsCompleted;
                a.Portals += line.Portals;
                a.Successes += line.Successes;
                a.Failures += line.Failures;
                a.FinalChambers += line.FinalChambers;
                a.WinStreak = Math.Max(a.WinStreak, line.LongestWinStreak);
                a.LoseStreak = Math.Max(a.LoseStreak, line.LongestLoseStreak);
            }
            if (UsesPrices(category) || category == BoardCategory.DirectGil)
            {
                var report = ProfitCalculator.Build(s, s.Loot.Concat(s.PrivateLoot), s.Expenses.Concat(s.PrivateExpenses), price, now);
                foreach (var p in report.Players)
                {
                    var a = Get(p.Key, p.Label);
                    a.Gil += p.DirectGil;
                    a.Value += p.EstimatedValue + p.Sales;
                    a.Net += p.EstimatedNet;
                }
                // Not the report's top drops: those are only the session's ten best.
                foreach (var r in s.Loot.Concat(s.PrivateLoot).Where(r => !r.Removed && !r.IsGil))
                {
                    if (ProfitCalculator.Value(r, price).Value is not { } value) continue;
                    var a = Get(r.PlayerKey, "");
                    a.BestDrop = Math.Max(a.BestDrop, value);
                }
            }
            if (category == BoardCategory.LostKittyIncidents)
                foreach (var l in LostKittyStats.Summarize(s.LostKittyIncidents).Players)
                    Get(l.Key, l.Name).LostKitty += l.WrongTurns;
        }

        var rows = new List<(string Key, Acc A, double Value, string Display, int Sample)>();
        foreach (var (key, a) in acc)
        {
            if (excluded.Contains(key) || (filter.PlayerKey is { } only && only != key)) continue;
            var doors = a.Successes + a.Failures;
            (double, string, int)? v = category switch
            {
                BoardCategory.MapsCompleted => a.Maps > 0 ? (a.Maps, $"{a.Maps}", a.Maps) : null,
                BoardCategory.PortalsGenerated => a.Portals > 0 ? (a.Portals, $"{a.Portals} from {a.Maps} maps", a.Maps) : null,
                BoardCategory.PortalRate => a.Maps >= MinSampleForRate ? ((double)a.Portals / a.Maps, $"{100.0 * a.Portals / a.Maps:0}% ({a.Portals}/{a.Maps} maps)", a.Maps) : null,
                BoardCategory.DoorSuccesses => a.Successes > 0 ? (a.Successes, $"{a.Successes} of {doors}", doors) : null,
                BoardCategory.DoorRate => doors >= MinSampleForRate ? ((double)a.Successes / doors, $"{100.0 * a.Successes / doors:0}% ({a.Successes}/{doors} doors)", doors) : null,
                BoardCategory.DoorFailures => a.Failures > 0 ? (a.Failures, $"{a.Failures} of {doors}", doors) : null,
                BoardCategory.LongestWinStreak => a.WinStreak > 0 ? (a.WinStreak, $"{a.WinStreak} in a row", doors) : null,
                BoardCategory.LongestLoseStreak => a.LoseStreak > 0 ? (a.LoseStreak, $"{a.LoseStreak} in a row", doors) : null,
                BoardCategory.FinalChambers => a.FinalChambers > 0 ? (a.FinalChambers, $"{a.FinalChambers}", doors) : null,
                BoardCategory.DirectGil => a.Gil > 0 ? (a.Gil, ProfitCalculator.Gil(a.Gil), 0) : null,
                BoardCategory.LootValue => a.Value > 0 ? (a.Value, ProfitCalculator.Gil(a.Value), 0) : null,
                BoardCategory.EstimatedProfit => a.Net != 0 ? (a.Net, ProfitCalculator.Gil(a.Net), 0) : null,
                BoardCategory.BestDrop => a.BestDrop > 0 ? (a.BestDrop, ProfitCalculator.Gil(a.BestDrop), 0) : null,
                BoardCategory.LostKittyIncidents => a.LostKitty > 0 ? (a.LostKitty, $"{a.LostKitty}", 0) : null,
                _ => null,
            };
            if (v is { } x) rows.Add((key, a, x.Item1, x.Item2, x.Item3));
        }
        var ordered = rows.OrderByDescending(r => r.Value).ThenByDescending(r => r.Sample).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
        var result = new List<BoardRow>();
        for (var i = 0; i < ordered.Count; i++)
        {
            // Equal values share a rank.
            var rank = i > 0 && ordered[i].Value == ordered[i - 1].Value ? result[i - 1].Rank : i + 1;
            var r = ordered[i];
            result.Add(new BoardRow(rank, r.Key, r.A.Name.Length > 0 ? r.A.Name : r.Key.Split('@')[0], r.Value, r.Display, r.Sample));
        }
        return result;
    }
}

/// <summary>Money titles (Treasure Goblin, Gil Gremlin), from recorded loot. Only players with something recorded qualify.</summary>
public static class EconomyAwards
{
    public static IReadOnlyList<Award> Awards(ProfitReport report, IReadOnlySet<string> excluded, bool teasing)
    {
        var lines = report.Players.Where(p => !excluded.Contains(p.Key)).ToList();
        var awards = new List<Award>();
        var goblin = lines.Where(p => p.EstimatedValue + p.Sales > 0).OrderByDescending(p => p.EstimatedValue + p.Sales).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
        if (goblin is not null)
            awards.Add(new(teasing ? "Treasure Goblin" : "Most valuable loot", goblin.Label, goblin.Key, $"{ProfitCalculator.Gil(goblin.EstimatedValue + goblin.Sales)} of loot (estimated)"));
        var gremlin = lines.Where(p => p.DirectGil > 0).OrderByDescending(p => p.DirectGil).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
        if (gremlin is not null)
            awards.Add(new(teasing ? "Gil Gremlin" : "Most direct gil", gremlin.Label, gremlin.Key, ProfitCalculator.Gil(gremlin.DirectGil)));
        return awards;
    }
}
