using LootKitty.Core.Dungeon;
using LootKitty.Core.Economy;
using LootKitty.Core.Persistence;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using Dalamud.Bindings.ImGui;

namespace LootKitty.Plugin;

/// <summary>
/// Leaderboards from this PC's sessions: the current one (shared with the party) and finished ones in history. There is
/// no public or global board. Rates show their sample size and need a minimum number of maps or doors.
/// </summary>
internal sealed class LeaderboardsPanel(SessionController sessions, SessionRepository repository, EconomyService economy, LootKittySettings settings)
{
    private int period;
    private int category;
    private int mapType;
    private int player;
    private List<SessionData>? history;
    private int historyVersion = -1;

    public void Draw()
    {
        if (historyVersion != sessions.HistoryVersion) history = null;
        historyVersion = sessions.HistoryVersion;
        history ??= repository.ListHistory(Steady.Clock).Select(s => repository.LoadHistory(s.FilePath)).OfType<SessionData>().ToList();
        var periods = Enum.GetValues<BoardPeriod>();
        var categories = Enum.GetValues<BoardCategory>()
            .Where(c => c != BoardCategory.LostKittyIncidents || (settings.LostKittyEnabled && settings.TrackLostKittyStats)).ToArray();
        category = Math.Clamp(category, 0, categories.Length - 1);

        ImGui.SetNextItemWidth(140);
        ImGui.Combo("##period", ref period, periods.Select(Leaderboards.Label).ToArray(), periods.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(240);
        ImGui.Combo("##category", ref category, categories.Select(Leaderboards.Label).ToArray(), categories.Length);
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh")) historyVersion = -1; // read again on the next frame; this one still uses it

        var now = DateTimeOffset.Now;
        var chosen = (BoardPeriod)period;
        var current = sessions.Engine?.Data;
        var pool = chosen == BoardPeriod.CurrentSession
            ? (current is null ? [] : [current])
            // History can hold an earlier part of the running session: the running one counts.
            : history!.Where(s => !s.IsSimulated && s.SessionId != current?.SessionId && Leaderboards.InPeriod(s, chosen, now))
                .Concat(current is { IsSimulated: false } c && Leaderboards.InPeriod(c, chosen, now) ? [c] : [])
                .ToList();

        var types = new[] { "All map types" }.Concat(pool.SelectMany(s => s.Queue.Select(e => e.MapType)).Where(t => t.Length > 0).Distinct().Order()).ToArray();
        mapType = Math.Clamp(mapType, 0, types.Length - 1);
        var players = new[] { "Everyone" }.Concat(pool.SelectMany(s => s.Everyone().Select(p => p.Key)).Distinct().Order()).ToArray();
        player = Math.Clamp(player, 0, players.Length - 1);
        ImGui.SetNextItemWidth(200);
        ImGui.Combo("##maptype", ref mapType, types, types.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        ImGui.Combo("##player", ref player, players.Select(p => p.Split('@')[0] + (p.Contains('@') ? " @ " + p.Split('@')[1] : "")).ToArray(), players.Length);

        if (pool.Count == 0)
        {
            Theme.Hint(chosen == BoardPeriod.CurrentSession ? "No session running." : "No finished sessions in this period yet.");
            return;
        }
        var cat = categories[category];
        if (Leaderboards.UsesPrices(cat))
            economy.Want(pool.SelectMany(s => s.Loot.Concat(s.PrivateLoot)).Where(r => r.Trade == ItemTrade.Marketable && r.SoldFor is null).Select(r => r.ItemId));

        // Others who left themselves out are noted per session (EconomyService), and left out of that session.
        var excluded = new HashSet<string>();
        if (settings.ExcludeMeFromRankings)
        {
            excluded.Add(sessions.LocalKey);
            excluded.UnionWith(pool.SelectMany(s => s.MyKeys()));
        }
        var filter = new BoardFilter(mapType == 0 ? null : types[mapType], player == 0 ? null : players[player]);
        var rows = Leaderboards.Build(pool, cat, filter, economy.Price, excluded, Steady.Clock.GetUtcNow());

        ImGui.Spacing();
        Theme.Heading($"{Leaderboards.Label(cat)} · {Leaderboards.Label(chosen)} ({pool.Count} session{(pool.Count == 1 ? "" : "s")})");
        if (rows.Count == 0)
        {
            Theme.Hint(cat is BoardCategory.PortalRate or BoardCategory.DoorRate
                ? $"Rates need at least {Leaderboards.MinSampleForRate} maps or doors per player."
                : "Nobody on this board yet.");
        }
        else if (ImGui.BeginTable("##board", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            foreach (var h in new[] { "#", "Player", "Value", "Sample" }) ImGui.TableSetupColumn(h);
            ImGui.TableHeadersRow();
            foreach (var r in rows.Take(25))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextColored(r.Rank == 1 ? Theme.Gold : Theme.Text, $"{r.Rank}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(r.Name);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(r.Display);
                ImGui.TableNextColumn();
                ImGui.TextColored(Theme.Dim, r.Sample > 0 ? $"{r.Sample}" : "–");
            }
            ImGui.EndTable();
        }
        ImGui.Spacing();
        if (Leaderboards.UsesPrices(cat)) Theme.Hint($"Values are estimates ({economy.PriceNote}), today's prices for past loot.");
        Theme.Hint("From the sessions on this PC only. No public board. Players who left themselves out of rankings never appear.");
        if (cat is BoardCategory.DoorRate or BoardCategory.DoorSuccesses or BoardCategory.DoorFailures or BoardCategory.LongestWinStreak or BoardCategory.LongestLoseStreak or BoardCategory.PortalRate)
            Theme.Hint(LuckStats.Disclaimer);
    }
}
