using System.Globalization;
using System.Text;
using LootKitty.Core.Dungeon;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Economy;

public sealed record RecapOptions(bool Teasing, bool Jokes, bool IncludeLostKitty, string PriceNote);

/// <summary>
/// The end-of-session summary, as plain text that pastes cleanly into Discord. Every line comes from what the session
/// recorded; jokes appear only when the events behind them happened, and can be turned off.
/// </summary>
public static class Recap
{
    private static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    public static IReadOnlyList<Award> AllAwards(SessionData d, ProfitReport report, IReadOnlySet<string> excluded, bool teasing, bool includeLostKitty)
    {
        var awards = LuckStats.Awards(LuckStats.Lines(d), excluded, teasing).ToList();
        awards.AddRange(EconomyAwards.Awards(report, excluded, teasing));
        if (includeLostKitty)
        {
            var lost = LostKittyStats.Summarize(d.LostKittyIncidents.Where(i => !excluded.Contains(i.Key))).LostKittyOfTheNight;
            if (lost is not null)
                awards.Add(new(teasing ? "Lost Kitty" : "Most wrong turns", lost.Name, lost.Key, $"{lost.WrongTurns} wrong turn{(lost.WrongTurns == 1 ? "" : "s")}"));
        }
        return awards;
    }

    /// <summary>Lines of fun, each backed by a recorded event. Deterministic for the same session.</summary>
    public static IReadOnlyList<string> Jokes(SessionData d, IReadOnlyList<Award> awards, bool includeLostKitty)
    {
        var jokes = new List<string>();
        var lines = LuckStats.Lines(d);
        if (includeLostKitty && LostKittyStats.Summarize(d.LostKittyIncidents).LostKittyOfTheNight is { } lost && awards.Any(a => a.Key == lost.Key && a.Detail.Contains("wrong turn")))
            jokes.Add(lost.WrongTurns >= 3
                ? $"{lost.Name} missed the Kitty Express {lost.WrongTurns} times and has been temporarily relieved of navigation privileges."
                : $"{lost.Name} took the scenic route {(lost.WrongTurns == 1 ? "once" : "twice")}.");
        var unlucky = awards.FirstOrDefault(a => a.Title is "Unlucky Kitty" or "Door Disaster");
        if (unlucky is not null && lines.FirstOrDefault(l => l.Key == unlucky.Key) is { Failures: >= 2 } u)
            jokes.Add($"{u.Name} found {u.Failures} doors that wouldn't budge. The doors have been asked to explain themselves.");
        var repellent = lines.Where(l => l.MapsCompleted >= LuckStats.MinMapsForPortalRate && l.Portals == 0 && awards.Any(a => a.Key == l.Key)).FirstOrDefault();
        if (repellent is not null)
            jokes.Add($"{repellent.Name}'s maps produced 0 portals from {repellent.MapsCompleted} tries. Science has no explanation.");
        var finals = d.Decisions.Count(x => !x.Cancelled && x.FinalChamber);
        if (finals > 0) jokes.Add(finals == 1 ? "The party reached the final chamber. Toebeans were crossed." : $"The party reached the final chamber {finals} times. Toebeans were crossed.");
        return jokes;
    }

    public static string Build(SessionData d, ProfitReport report, IReadOnlySet<string> excluded, RecapOptions o, DateTimeOffset nowLocal)
    {
        var sb = new StringBuilder();
        var started = d.StartedUtc.ToOffset(nowLocal.Offset);
        var duration = d.Duration(nowLocal.ToUniversalTime());
        sb.AppendLine("LOOTKITTY — MAP NIGHT RECAP");
        sb.AppendLine($"{d.Name} · {started:yyyy-MM-dd} · {(int)duration.TotalHours}h {duration.Minutes:00}m{(d.IsSimulated ? " · SIMULATED" : "")}");
        sb.AppendLine($"Players: {string.Join(", ", d.Everyone().Select(p => p.Name))}");
        sb.AppendLine();

        var completed = d.Queue.Count(e => e.Status == MapStatus.Completed);
        var portals = d.Queue.Count(e => e.Portal == PortalOutcome.PortalOpened);
        sb.AppendLine($"Maps completed: {completed}");
        sb.AppendLine($"Portals opened: {portals}{(completed > 0 ? $" ({100.0 * d.Queue.Count(e => e.Status == MapStatus.Completed && e.Portal == PortalOutcome.PortalOpened) / completed:0}% of completed maps)" : "")}");
        var doors = d.Decisions.Where(x => !x.Cancelled && x.Result != DecisionResult.Pending).ToList();
        if (doors.Count > 0)
            sb.AppendLine($"Doors: {doors.Count(x => x.Result == DecisionResult.Success)} opened, {doors.Count(x => x.Result == DecisionResult.Failure)} didn't");
        var finals = doors.Count(x => x.FinalChamber);
        sb.AppendLine($"Final chambers reached: {finals}");

        var t = report.Total;
        if (t.DirectGil + t.Sales + t.EstimatedValue + t.Costs > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Direct gil: {N(t.DirectGil)}");
            if (t.Sales > 0) sb.AppendLine($"Recorded sales: {N(t.Sales)}");
            sb.AppendLine($"Estimated loot value: {N(t.EstimatedValue)}{(o.PriceNote.Length > 0 ? $" ({o.PriceNote})" : "")}");
            if (t.Costs > 0) sb.AppendLine($"Costs: {N(t.Costs)} (maps {N(t.MapCosts)}, teleports {N(t.TeleportCosts)}{(t.OtherCosts > 0 ? $", other {N(t.OtherCosts)}" : "")})");
            sb.AppendLine($"Estimated net profit: {N(t.EstimatedNet)} gil");
            if (t.Unpriced > 0 || t.NotValued > 0)
                sb.AppendLine($"Not valued: {t.Unpriced} item{(t.Unpriced == 1 ? "" : "s")} without a price, {t.NotValued} untradable or not on the market board");
            if (report.TopDrops.FirstOrDefault() is { } best)
                sb.AppendLine($"Best drop: {best.Record.ItemName}{(best.Record.Hq ? " (HQ)" : "")} × {N(best.Record.Quantity)} ({N(best.Value)}) for {Name(d, best.Record.PlayerKey)}");
        }

        var awards = AllAwards(d, report, excluded, o.Teasing, o.IncludeLostKitty);
        if (awards.Count > 0)
        {
            sb.AppendLine();
            foreach (var a in awards) sb.AppendLine($"{a.Title}: {a.Name} ({a.Detail})");
        }
        if (o.Jokes)
        {
            var jokes = Jokes(d, awards, o.IncludeLostKitty);
            if (jokes.Count > 0) sb.AppendLine();
            foreach (var j in jokes) sb.AppendLine($"\"{j}\"");
        }
        if (awards.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(LuckStats.Disclaimer);
        }
        return sb.ToString().TrimEnd();
    }

    private static string Name(SessionData d, string key) => d.Participants.FirstOrDefault(p => p.Key == key)?.Name ?? key.Split('@')[0];
}
