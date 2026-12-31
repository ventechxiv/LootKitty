using LootKitty.Core.About;

namespace LootKitty.Core.Tests;

public sealed class ReleaseNotesTests
{
    private const string Sample = """
        # Changelog

        ## 0.1.0.13 — testing build (2026-12-09)

        - **Watching on Linux:** a viewer heard the sound
          but saw no picture (A84).
          - Nested detail.
        - Second item (A76, A77) and ports (TCP 7881, UDP 7882).

        ## 0.1.0.12 — testing build (2026-12-09)
        - Room codes on Linux (A78–A80).

        ## Unreleased (Phase 2)
        - Not shipped yet.

        ## 0.1.0.11
        - Notice.

        ## 0.1.0.0 — unreleased (Phase 1)
        - Old development notes.
        """;

    [Fact]
    public void Parse_reads_released_sections_and_skips_unreleased_ones()
    {
        var all = ReleaseNotes.Parse(Sample);

        Assert.Equal([new Version(0, 1, 0, 13), new Version(0, 1, 0, 12), new Version(0, 1, 0, 11)], all.Select(e => e.Version));
        Assert.Equal("testing build (2026-12-09)", all[0].Date);
        Assert.Null(all[2].Date);
        Assert.DoesNotContain(all, e => e.Lines.Any(l => l.Contains("Not shipped", StringComparison.Ordinal) || l.Contains("Old development", StringComparison.Ordinal)));
    }

    [Fact]
    public void Wrapped_lines_join_their_bullet_and_nested_bullets_stay_separate()
    {
        var lines = ReleaseNotes.Parse(Sample)[0].Lines;

        Assert.Equal(
            ["- **Watching on Linux:** a viewer heard the sound but saw no picture (A84).", "  - Nested detail.", "- Second item (A76, A77) and ports (TCP 7881, UDP 7882)."],
            lines);
    }

    [Fact]
    public void Format_removes_markup_and_audit_tags_but_keeps_other_brackets()
    {
        Assert.Equal((true, 0, "Watching on Linux: a viewer heard the sound but saw no picture."),
            ReleaseNotes.Format("- **Watching on Linux:** a viewer heard the sound but saw no picture (A84)."));
        Assert.Equal((true, 1, "Nested detail."), ReleaseNotes.Format("  - Nested detail."));
        Assert.Equal((true, 0, "Second item and ports (TCP 7881, UDP 7882)."),
            ReleaseNotes.Format("- Second item (A76, A77) and ports (TCP 7881, UDP 7882)."));
        Assert.Equal((true, 0, "Room codes on Linux."), ReleaseNotes.Format("- Room codes on Linux (A78–A80)."));
        Assert.Equal((false, 0, "Run /cinema changelog."), ReleaseNotes.Format("Run `/cinema changelog`."));
        Assert.Equal("Opens on Watch (before, nothing joined).", ReleaseNotes.Format("Opens on Watch (before, nothing joined; A78).").Text);
        Assert.Equal("Exits with the game (it still exits; ok).", ReleaseNotes.Format("Exits with the game (it still exits; ok, AUDIT A62).").Text);
        Assert.Equal("A warning (see Troubleshooting).", ReleaseNotes.Format("A warning (A75; see Troubleshooting).").Text);
        Assert.Equal("Checked.", ReleaseNotes.Format("Checked (docs/AUDIT.md A20–A24).").Text);
        Assert.Equal("Fixed.", ReleaseNotes.Format("Fixed (AUDIT A18).").Text);
        Assert.Equal("Still open.", ReleaseNotes.Format("Still open (A49, open).").Text);
        Assert.Equal("222 unit tests.", ReleaseNotes.Format("- 222 unit tests. Audit A59–A60.").Text);
    }

    [Fact]
    public void NewSince_shows_every_version_after_the_last_one_seen()
    {
        var all = ReleaseNotes.Parse(Sample);
        var shown = ReleaseNotes.NewSince(all, new Version(0, 1, 0, 11), new Version(0, 1, 0, 13));
        Assert.Equal([new Version(0, 1, 0, 13), new Version(0, 1, 0, 12)], shown.Select(e => e.Version));
    }

    [Fact]
    public void NewSince_shows_nothing_once_seen_and_only_the_current_version_the_first_time()
    {
        var all = ReleaseNotes.Parse(Sample);
        Assert.Empty(ReleaseNotes.NewSince(all, new Version(0, 1, 0, 13), new Version(0, 1, 0, 13)));
        Assert.Empty(ReleaseNotes.NewSince(all, new Version(0, 1, 0, 14), new Version(0, 1, 0, 13)));
        Assert.Equal([new Version(0, 1, 0, 12)], ReleaseNotes.NewSince(all, null, new Version(0, 1, 0, 12)).Select(e => e.Version));
        Assert.Empty(ReleaseNotes.NewSince(all, new Version(0, 1, 0), new Version(0, 1, 0, 0)));
    }

    [Fact]
    public void Embedded_changelog_is_shipped_and_lists_this_version()
    {
        var all = ReleaseNotes.LoadEmbedded();

        Assert.NotEmpty(all);
        Assert.Equal(all.Count, all.Select(e => ReleaseNotes.Normalize(e.Version)).Distinct().Count());
        Assert.Contains(all, e => e.Version == new Version(0, 5, 2, 0));
        Assert.DoesNotContain(all, e => e.Lines.Any(l => l.Contains("â€", StringComparison.Ordinal)));
        // Every shown line is free of audit tags once formatted.
        Assert.DoesNotContain(all.SelectMany(e => e.Lines), l => System.Text.RegularExpressions.Regex.IsMatch(ReleaseNotes.Format(l).Text, @"\bA\d{1,3}\b"));
    }
}
