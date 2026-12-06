using LootKitty.Core.Sessions;

namespace LootKitty.Core.LostKitty;

public sealed record LostKittyLine(string Key, string Name, int WrongZones, int WrongInstances, int Reunions, TimeSpan LongestDelay)
{
    public int WrongTurns => WrongZones + WrongInstances;
}

public sealed record LostKittySummary(IReadOnlyList<LostKittyLine> Players, LostKittyLine? LostKittyOfTheNight);

/// <summary>The night's wrong turns per player, from the incidents the session recorded.</summary>
public static class LostKittyStats
{
    public static LostKittySummary Summarize(IEnumerable<LostKittyRecord> incidents)
    {
        var lines = incidents
            .GroupBy(i => i.Key)
            .Select(g => new LostKittyLine(
                g.Key,
                g.Last().Name,
                g.Count(i => i.Kind == IncidentKind.WrongZone),
                g.Count(i => i.Kind == IncidentKind.WrongInstance),
                g.Count(i => i.Kind == IncidentKind.Reunion),
                TimeSpan.FromSeconds(g.Select(i => i.DelaySeconds).DefaultIfEmpty(0).Max())))
            .OrderByDescending(l => l.WrongTurns).ThenByDescending(l => l.LongestDelay).ThenBy(l => l.Key, StringComparer.Ordinal)
            .ToList();
        var top = lines.FirstOrDefault(l => l.WrongTurns > 0);
        return new LostKittySummary(lines, top);
    }
}
