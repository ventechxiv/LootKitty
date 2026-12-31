using System.Text.RegularExpressions;

namespace LootKitty.Core.About;

/// <summary>One "## X.Y.Z.W — date" section of CHANGELOG.md.</summary>
public sealed record ReleaseNotesEntry(Version Version, string? Date, IReadOnlyList<string> Lines);

/// <summary>
/// The changelog shipped inside the plugin (CHANGELOG.md, embedded at build time), so players can read
/// what changed in game; the same design as Wardrobe's "What's new". Sections marked unreleased are never shown.
/// </summary>
public static partial class ReleaseNotes
{
    private const string ResourceName = "LootKitty.CHANGELOG.md";

    [GeneratedRegex(@"^##\s+v?(\d+(?:\.\d+){1,3})\s*(?:[—–-]\s*(.+?))?\s*$")]
    private static partial Regex Heading();

    // Audit references are for developers, not players. Three shapes appear in the changelog:
    // a bracket of only references ("(A84)", "(A76, A77)", "(AUDIT A18)", "(docs/AUDIT.md A20–A24)", "(A49, open)"),
    // references ending a bracket ("(…; A78)", "(…, AUDIT A61)") and starting one ("(A75; see Troubleshooting)").
    private const string Refs = @"(?:docs/AUDIT\.md\s+|AUDIT\s+)?A\d+(?:\s*(?:,|–|-|and)\s*A?\d+)*";

    [GeneratedRegex(@"\s*\(" + Refs + @"(?:,\s*open)?\)")]
    private static partial Regex AuditTag();

    [GeneratedRegex(@"[;,]\s*" + Refs + @"\)")]
    private static partial Regex AuditTagAtEnd();

    [GeneratedRegex(@"\(" + Refs + @";\s*")]
    private static partial Regex AuditTagAtStart();

    /// <summary>A sentence of its own: "Audit A59–A60."</summary>
    [GeneratedRegex(@"\s*\b[Aa]udit\s+A\d+(?:\s*(?:,|–|-|and)\s*A?\d+)*\.?")]
    private static partial Regex AuditSentence();

    /// <summary>Released sections, newest first as written in the file.</summary>
    public static IReadOnlyList<ReleaseNotesEntry> Parse(string markdown)
    {
        var entries = new List<ReleaseNotesEntry>();
        Version? version = null;
        string? date = null;
        var lines = new List<string>();

        void Flush()
        {
            if (version is not null && entries.All(e => Normalize(e.Version) != Normalize(version)))
            {
                while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                    lines.RemoveAt(lines.Count - 1);
                entries.Add(new ReleaseNotesEntry(version, date, lines.ToList()));
            }
            version = null;
            date = null;
            lines.Clear();
        }

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal) || raw.StartsWith("# ", StringComparison.Ordinal))
            {
                Flush();
                var m = Heading().Match(raw);
                var label = m.Success && m.Groups[2].Success ? m.Groups[2].Value : null;
                if (m.Success && Version.TryParse(m.Groups[1].Value, out var v)
                    && label?.Contains("unreleased", StringComparison.OrdinalIgnoreCase) != true)
                {
                    version = v;
                    date = label;
                }
                continue;
            }

            if (version is null || (lines.Count == 0 && raw.Trim().Length == 0)) continue;
            // A wrapped line (indented, not a new bullet) continues the line above it.
            var trimmed = raw.TrimStart();
            var continues = raw.Length > trimmed.Length && trimmed.Length > 0
                && !trimmed.StartsWith("- ", StringComparison.Ordinal) && !trimmed.StartsWith("* ", StringComparison.Ordinal)
                && lines.Count > 0 && lines[^1].Trim().Length > 0;
            if (continues) lines[^1] += " " + trimmed.TrimEnd();
            else lines.Add(raw.TrimEnd());
        }

        Flush();
        return entries;
    }

    /// <summary>
    /// The sections to show after an update: those newer than <paramref name="lastSeen"/> up to and including <paramref name="current"/>.
    /// With nothing recorded yet (first run of a version that has this feature) only the current version's notes are shown.
    /// Nothing is shown when the current version was already seen.
    /// </summary>
    public static IReadOnlyList<ReleaseNotesEntry> NewSince(IReadOnlyList<ReleaseNotesEntry> all, Version? lastSeen, Version current)
    {
        var cur = Normalize(current);
        var seen = lastSeen is null ? null : Normalize(lastSeen);
        if (seen is not null && seen >= cur)
            return [];
        return all.Where(e => Normalize(e.Version) <= cur && (seen is null ? Normalize(e.Version) == cur : Normalize(e.Version) > seen))
                  .OrderByDescending(e => Normalize(e.Version))
                  .ToList();
    }

    /// <summary>
    /// One Markdown line for display: whether it is a bullet, its indent depth, and its text without
    /// bold/code marks or audit references.
    /// </summary>
    public static (bool Bullet, int Depth, string Text) Format(string line)
    {
        var indent = line.Length - line.TrimStart().Length;
        var text = line.TrimStart();
        var bullet = text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal);
        if (bullet)
            text = text[2..];
        text = text.Replace("**", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal);
        text = AuditTag().Replace(text, string.Empty);
        text = AuditTagAtEnd().Replace(text, ")");
        text = AuditTagAtStart().Replace(text, "(");
        text = AuditSentence().Replace(text, string.Empty);
        return (bullet, indent / 2, text);
    }

    /// <summary>The changelog embedded in LootKitty.Core, or empty if it is missing.</summary>
    public static IReadOnlyList<ReleaseNotesEntry> LoadEmbedded()
    {
        using var stream = typeof(ReleaseNotes).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return [];
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Treats 0.1.10 and 0.1.10.0 as the same version.</summary>
    public static Version Normalize(Version v)
        => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
}
