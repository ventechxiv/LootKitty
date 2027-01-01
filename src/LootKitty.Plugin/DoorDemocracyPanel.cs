using System.Numerics;
using LootKitty.Core.Dungeon;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using Dalamud.Bindings.ImGui;

namespace LootKitty.Plugin;

/// <summary>Door Democracy tab: vote, see the result, record what happened. Players always open the door themselves.</summary>
internal sealed class DoorDemocracyPanel(SessionController sessions, DungeonService dungeon, LootKittySettings settings, Action saveSettings)
{
    private int newChoiceCount = 2;
    private int newFloor;
    /// <summary>What the player picked in the outcome form; until then it follows the vote and the game's messages.</summary>
    private int? outcomeChoice;
    private string? outcomeSelector;
    private bool selectorPicked;
    private Guid outcomeFor;
    private string message = "";

    public void Draw()
    {
        if (sessions.Engine is not { IsActive: true } engine || sessions.Actions is not { } actions)
        {
            Theme.Hint("Start a session on the Dashboard first.");
            return;
        }
        var now = sessions.Now;
        var me = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key;
        var active = engine.ActiveDecision;

        if (active is not null) DrawVote(engine, actions, active, me, now);
        else DrawStart(engine, actions);
        if (message.Length > 0) ImGui.TextColored(Theme.Pink, message);

        ImGui.Separator();
        DrawHistory(engine);
        ImGui.Separator();
        DrawLuck(engine);
    }

    // ---- Dashboard -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The open vote on the Dashboard: a large heading and large vote buttons, so nobody has to switch tabs mid-dungeon.
    /// After it closes, the result stays for a minute. Recording what happened stays on the Door Democracy tab.
    /// </summary>
    public void DrawDashboard(SessionEngine engine, ISessionActions actions, float scale = 3f)
    {
        if (engine.ActiveDecision is not { } d) return;
        var now = sessions.Now;
        var t = Voting.Tally(d, now);
        if (t.Closed && now - (d.ClosedUtc ?? d.ClosesUtc) > TimeSpan.FromMinutes(1)) return;
        var me = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key;

        ImGui.SetWindowFontScale(scale);
        if (!t.Closed)
            ImGui.TextColored(Theme.Gold, $"Door vote! Chamber {d.Floor} · {Math.Ceiling(t.Remaining.TotalSeconds):0} s");
        else if (t.Winner is { } w)
            ImGui.TextColored(Theme.Gold, settings.PlayfulMessages ? $"The kitties have spoken: {d.Choices[w]}!" : $"Result: {d.Choices[w]}");
        else
            ImGui.TextColored(Theme.Dim, "No winner");
        ImGui.SetWindowFontScale(1f);
        if (Voting.HasDecider(d.Mode) && d.DeciderKey is { } k)
            ImGui.TextColored(Theme.Dim, $"{(d.Mode == VotingMode.RotatingCaptain ? "Door captain" : "Decides")}: {Voting.NameOf(k)}");
        if (!t.Closed && !settings.ReducedAnimation)
        {
            var total = (float)Math.Max(1, (d.ClosesUtc - d.OpenedUtc).TotalSeconds);
            ImGui.ProgressBar((float)t.Remaining.TotalSeconds / total, new Vector2(-1, 10), "");
        }

        d.Votes.TryGetValue(me ?? "", out var mine);
        var voted = me is not null && d.Votes.ContainsKey(me);
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = (ImGui.GetContentRegionAvail().X - spacing * (d.Choices.Count - 1)) / d.Choices.Count;
        ImGui.SetWindowFontScale(Math.Max(1f, scale * 2f / 3f));
        for (var i = 0; i < d.Choices.Count; i++)
        {
            if (i > 0) ImGui.SameLine();
            var isMine = voted && mine == i;
            var isWinner = t.Closed && t.Winner == i;
            if (isWinner || isMine) ImGui.PushStyleColor(ImGuiCol.Button, isWinner ? Theme.GoldDim : Theme.PanelHover);
            if (t.Closed) ImGui.BeginDisabled();
            var count = d.Mode == VotingMode.Anonymous && !t.Closed ? "" : $" ({t.Counts[i]})";
            if (ImGui.Button($"{d.Choices[i]}{count}{(isMine ? " · yours" : "")}##dashvote{i}", new Vector2(width, 22 * Math.Max(1f, scale * 2f / 3f) + 20)) && me is not null)
                Show(actions.CastVote(d.Id, i));
            if (t.Closed) ImGui.EndDisabled();
            if (isWinner || isMine) ImGui.PopStyleColor();
        }
        ImGui.SetWindowFontScale(1f);
        ImGui.TextColored(Theme.Dim, t.Closed
            ? "Open the door yourself, toebeans crossed."
            : $"{t.TotalVotes} voted · {(voted ? "you can change your vote until the timer ends" : "tap a door to vote")}");
        if (message.Length > 0) ImGui.TextColored(Theme.Pink, message);
    }

    // ---- Voting ----------------------------------------------------------------------------------------------------

    private void DrawVote(SessionEngine engine, ISessionActions actions, DoorDecision d, string? me, DateTimeOffset now)
    {
        var t = Voting.Tally(d, now);
        Theme.Heading($"Chamber {d.Floor} · {Voting.Label(d.Mode)}");
        if (Voting.HasDecider(d.Mode))
            ImGui.TextColored(Theme.Dim, d.DeciderKey is { } k ? $"{(d.Mode == VotingMode.RotatingCaptain ? "Door captain" : "Decides")}: {Voting.NameOf(k)}" : "Nobody to decide: majority.");

        // Running counts would give an anonymous vote away: shown once it is closed, like on the Dashboard.
        var secret = d.Mode == VotingMode.Anonymous && !t.Closed;
        var total = (float)Math.Max(1, (d.ClosesUtc - d.OpenedUtc).TotalSeconds);
        if (!t.Closed)
        {
            if (!settings.ReducedAnimation) ImGui.ProgressBar((float)t.Remaining.TotalSeconds / total, new Vector2(-1, 8), "");
            ImGui.TextUnformatted($"{Math.Ceiling(t.Remaining.TotalSeconds):0} s left · {t.TotalVotes}/{engine.Data.Participants.Count(p => p.HasPlugin || p.MemberId is not null)} voted · you can change your vote until then");
        }

        d.Votes.TryGetValue(me ?? "", out var mine);
        var voted = me is not null && d.Votes.ContainsKey(me);
        for (var i = 0; i < d.Choices.Count; i++)
        {
            var isMine = voted && mine == i;
            var isWinner = t.Closed && t.Winner == i;
            if (isWinner || isMine) ImGui.PushStyleColor(ImGuiCol.Button, isWinner ? Theme.GoldDim : Theme.PanelHover);
            if (t.Closed) ImGui.BeginDisabled();
            if (ImGui.Button($"{d.Choices[i]}{(isMine ? " (your vote)" : "")}##vote{i}", new Vector2(170, 34)) && me is not null)
                Show(actions.CastVote(d.Id, i));
            if (t.Closed) ImGui.EndDisabled();
            if (isWinner || isMine) ImGui.PopStyleColor();
            if (secret) continue;
            ImGui.SameLine();
            ImGui.ProgressBar(t.TotalVotes == 0 ? 0 : t.Counts[i] / (float)t.TotalVotes, new Vector2(140, 0), $"{t.Counts[i]} · {t.Percent(i):0}%");
            if (d.Mode != VotingMode.Anonymous)
            {
                var names = d.Votes.Where(v => v.Value == i).Select(v => Voting.NameOf(v.Key)).Order().ToList();
                if (names.Count > 0)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Theme.Dim, string.Join(", ", names));
                }
            }
        }
        if (d.Mode == VotingMode.Anonymous && t.Voted.Count > 0)
            ImGui.TextColored(Theme.Dim, "Voted: " + string.Join(", ", t.Voted.Select(Voting.NameOf)));

        ImGui.Spacing();
        if (secret)
        {
            ImGui.TextColored(Theme.Dim, "Anonymous vote: the result shows when voting closes.");
        }
        else if (t.Winner is { } w)
        {
            var label = t.Closed ? (settings.PlayfulMessages ? $"The kitties have spoken: {d.Choices[w]}!" : $"Result: {d.Choices[w]}") : $"Leading: {d.Choices[w]}";
            ImGui.TextColored(t.Closed ? Theme.Gold : Theme.Text, label);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, $"({t.Reason})");
        }
        else
        {
            ImGui.TextColored(Theme.Dim, t.Reason);
        }
        if (t.Closed) Theme.Hint("Open the door yourself. LootKitty records which door was opened and what happened.");

        if (!actions.CanHost)
        {
            Theme.Hint("The host records what happened at the door (automatic where the game says so).");
            return;
        }
        ImGui.Spacing();
        if (!t.Closed)
        {
            if (ImGui.SmallButton("Close voting now")) Show(actions.CloseDecision(d.Id));
            ImGui.SameLine();
        }
        if (ImGui.SmallButton("Cancel vote")) Show(actions.CancelDecision(d.Id));
        DrawOutcomeForm(engine, actions, d, secret ? null : t.Winner);
    }

    private void DrawOutcomeForm(SessionEngine engine, ISessionActions actions, DoorDecision d, int? winner)
    {
        if (outcomeFor != d.Id)
        {
            outcomeFor = d.Id;
            outcomeChoice = null;
            outcomeSelector = null;
            selectorPicked = false;
        }
        var players = engine.Data.Participants;
        var choice = outcomeChoice ?? winner ?? -1;
        if (!selectorPicked && dungeon.RecentSelector is { } recent) outcomeSelector = recent; // kept: it is only remembered for two minutes
        var opener = players.FirstOrDefault(p => p.Key == outcomeSelector);

        ImGui.Spacing();
        Theme.Heading("What happened?");
        ImGui.SetNextItemWidth(160);
        if (ImGui.BeginCombo("Door opened##actual", choice >= 0 && choice < d.Choices.Count ? d.Choices[choice] : "Not sure"))
        {
            if (ImGui.Selectable("Not sure", choice < 0)) outcomeChoice = -1;
            for (var i = 0; i < d.Choices.Count; i++)
                if (ImGui.Selectable(d.Choices[i], choice == i)) outcomeChoice = i;
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        if (ImGui.BeginCombo("Opened by##selector", opener?.Name ?? "Unattributed"))
        {
            if (ImGui.Selectable("Unattributed", opener is null)) (outcomeSelector, selectorPicked) = (null, true);
            for (var i = 0; i < players.Count; i++)
                if (ImGui.Selectable($"{players[i].Name}##sel{i}", opener == players[i])) (outcomeSelector, selectorPicked) = (players[i].Key, true);
            ImGui.EndCombo();
        }
        int? actual = choice >= 0 ? choice : null;
        var selector = opener?.Key;
        if (ImGui.Button("It opened")) Show(actions.RecordOutcome(d.Id, actual, DecisionResult.Success, selector, false));
        ImGui.SameLine();
        if (ImGui.Button("It opened: final chamber")) Show(actions.RecordOutcome(d.Id, actual, DecisionResult.Success, selector, true));
        ImGui.SameLine();
        if (ImGui.Button("It didn't open")) Show(actions.RecordOutcome(d.Id, actual, DecisionResult.Failure, selector, false));
        Theme.Hint("Luck counts only for the player who opened the door, never for the voters. Leave \"Unattributed\" if unsure.");
    }

    private void DrawStart(SessionEngine engine, ISessionActions actions)
    {
        Theme.Heading("Door Democracy");
        if (!actions.CanHost)
        {
            Theme.Hint("When the party reaches a door, the host starts a vote and it appears here for everyone.");
            return;
        }
        if (!SessionStateRules.IsInsideTreasureContent(engine.State))
            Theme.Hint("Votes are for treasure dungeon doors (and any other choice the party wants to put to a vote).");

        var floor = newFloor > 0 ? newFloor : DungeonService.NextFloor(engine.Data);
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Chamber", ref floor)) newFloor = Math.Clamp(floor, 1, 20);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100);
        ImGui.SliderInt("Doors", ref newChoiceCount, 2, 3);

        var mode = settings.DefaultVotingMode;
        ImGui.SetNextItemWidth(240);
        if (ImGui.BeginCombo("Voting mode", Voting.Label(mode)))
        {
            foreach (var m in Enum.GetValues<VotingMode>())
                if (ImGui.Selectable(Voting.Label(m), m == mode))
                {
                    settings.DefaultVotingMode = m;
                    saveSettings();
                }
            ImGui.EndCombo();
        }
        var seconds = settings.VoteSeconds;
        ImGui.SetNextItemWidth(240);
        if (ImGui.SliderInt("Timer (seconds)", ref seconds, 10, 120))
        {
            settings.VoteSeconds = seconds;
            saveSettings();
        }
        if (ImGui.Button("Start the vote"))
        {
            var r = actions.OpenDecision(Guid.NewGuid(), Math.Clamp(floor, 1, 20), newChoiceCount == 3 ? Voting.ThreeDoors : Voting.TwoDoors, settings.DefaultVotingMode, settings.VoteSeconds);
            Show(r);
            if (r.Ok) newFloor = 0;
        }
        Theme.Hint(settings.AutoDetectDungeon
            ? "Without a vote, doors are still recorded from the game's messages (who touched the gate, whether it opened)."
            : "Automatic dungeon detection is off (Settings).");
    }

    // ---- History and luck -----------------------------------------------------------------------------------------

    private void DrawHistory(SessionEngine engine)
    {
        var done = engine.Data.Decisions.Where(d => !d.Cancelled && d.Result != DecisionResult.Pending).Reverse().Take(10).ToList();
        Theme.Heading("Doors this session");
        if (done.Count == 0)
        {
            Theme.Hint("No doors yet.");
            return;
        }
        if (!ImGui.BeginTable("##doors", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) return;
        foreach (var h in new[] { "Chamber", "Vote", "Opened", "By", "Result" }) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        var now = sessions.Now;
        foreach (var d in done)
        {
            var t = Voting.Tally(d, now);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{d.Floor}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(d.Votes.Count == 0 ? "no vote" : t.Winner is { } w ? d.Choices[w] : "tie");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(d.ActualChoice is { } a ? d.Choices[a] : "?");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(d.SelectorKey is { } s ? Voting.NameOf(s) : "unattributed");
            ImGui.TableNextColumn();
            ImGui.TextColored(d.Result == DecisionResult.Success ? Theme.Green : Theme.Red,
                d.Result == DecisionResult.Success ? (d.FinalChamber ? "Opened: final chamber" : "Opened") : "Didn't open");
        }
        ImGui.EndTable();
    }

    private void DrawLuck(SessionEngine engine)
    {
        Theme.Heading("Lucky Kitty & friends");
        var lines = LuckStats.Lines(engine.Data);
        var awards = LuckStats.Awards(lines, ExcludedKeys(sessions, settings), settings.TeasingTitles);
        if (awards.Count == 0) Theme.Hint($"Awards appear after a few doors (rates need at least {LuckStats.MinDoorsForRate} doors per player).");
        foreach (var a in awards)
        {
            ImGui.TextColored(Theme.Pink, a.Title + ":");
            ImGui.SameLine();
            ImGui.TextUnformatted($"{a.Name} ({a.Detail})");
        }
        var shown = lines.Where(l => l.Doors > 0 || l.MapsCompleted > 0).ToList();
        if (shown.Count > 0 && ImGui.BeginTable("##luck", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            foreach (var h in new[] { "Player", "Doors opened", "Success", "Streak (best)", "Portals / maps" }) ImGui.TableSetupColumn(h);
            ImGui.TableHeadersRow();
            foreach (var l in shown)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(l.Name);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{l.Successes}/{l.Doors}{(l.FinalChambers > 0 ? $" · {l.FinalChambers} final" : "")}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(l.SuccessRate is { } r ? $"{r:P0}" : "–");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{(l.CurrentStreak >= 0 ? "+" : "")}{l.CurrentStreak} ({l.LongestWinStreak}/-{l.LongestLoseStreak})");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{l.Portals}/{l.MapsCompleted}");
            }
            ImGui.EndTable();
        }
        Theme.Hint(LuckStats.Disclaimer);
    }

    /// <summary>Players who left themselves out of rankings: me (setting) and others (their status reports).</summary>
    public static IReadOnlySet<string> ExcludedKeys(SessionController sessions, LootKittySettings settings)
    {
        var set = new HashSet<string>();
        if (sessions.Engine is not { } engine) return set;
        foreach (var p in engine.Data.Participants)
        {
            if (p.IsLocalPlayer && settings.ExcludeMeFromRankings) set.Add(p.Key);
            if (p.MemberId is { } id && sessions.Sync?.Statuses.TryGetValue(id, out var s) == true && !s.Report.Ranked) set.Add(p.Key);
        }
        set.UnionWith(engine.Data.UnrankedKeys);
        return set;
    }

    private void Show(OperationResult r) => message = r.Message;
}
