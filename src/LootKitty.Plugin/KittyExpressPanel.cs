using System.Numerics;
using LootKitty.Core.Queue;
using LootKitty.Core.Travel;
using Dalamud.Bindings.ImGui;

namespace LootKitty.Plugin;

/// <summary>Kitty Express UI, drawn in full on its tab and compact on the Dashboard.</summary>
internal sealed class KittyExpressPanel(SessionController sessions, KittyExpressService express, LostKittyService lostKitty, Action showPartyTab)
{
    private string actionMessage = "";

    public void Draw(bool compact)
    {
        var engine = sessions.Engine;
        if (engine is not { IsActive: true })
        {
            Theme.Hint("Start a session on the Dashboard to board the Kitty Express.");
            return;
        }

        if (express.Destination is not { } dest)
        {
            DrawNoDestination(engine);
            return;
        }

        var revision = engine.Data.DestinationRevision;
        var position = engine.Data.Queue.IndexOf(dest) + 1;
        ImGui.TextColored(Theme.Dim, $"Map {position} of {engine.Data.Queue.Count}");
        if (dest.Location is not { } loc)
        {
            Theme.Heading($"{dest.Owner}'s {dest.MapType}");
            Theme.Hint($"Location not known yet. {dest.Owner} can open the map from Key Items (it fills in automatically on their LootKitty), or the host can set the spot on the Map Queue tab: choose the owner, map type, zone and spot under Add a map.");
            return;
        }

        var aeth = express.Aetheryte(loc);
        var advice = express.Advise(loc);

        ImGui.SetWindowFontScale(compact ? 1.1f : 1.35f);
        ImGui.TextColored(Theme.Gold, loc.ZoneName);
        ImGui.SetWindowFontScale(1f);
        ImGui.TextUnformatted($"Map owner: {dest.Owner} · {dest.MapType}");
        ImGui.TextUnformatted($"{loc.CoordinateText}");
        ImGui.SameLine();
        ImGui.TextColored(loc.Confidence == LocationConfidence.Confirmed ? Theme.Green : Theme.Dim,
            loc.Confidence switch { LocationConfidence.Confirmed => "(confirmed)", LocationConfidence.Manual => "(set by hand)", _ => "(likely)" });
        if (aeth?.Recommended is { } rec)
        {
            ImGui.TextUnformatted($"Aetheryte: {rec.Aetheryte.Name}");
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, AetheryteDetail(rec));
        }
        if (aeth is { Note.Length: > 0 }) Theme.Hint(aeth.Note);

        ImGui.Spacing();
        DrawActions(loc, aeth, advice, revision, compact);
        if (actionMessage.Length > 0) ImGui.TextColored(Theme.Pink, actionMessage);

        ImGui.Spacing();
        var board = lostKitty.Board;
        if (board.Total > 0)
        {
            ImGui.TextUnformatted($"Kitties at the treasure: {board.AtTreasure}/{board.Total}");
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, $"· in {loc.ZoneName}: {board.InZone}/{board.Total}");
            ImGui.ProgressBar((float)board.InZone / board.Total, new Vector2(compact ? 220 : -1, 6), "");
        }
        else
        {
            // Lost Kitty turned off: the game's party list only.
            var arrival = express.Arrival(loc);
            ImGui.TextUnformatted($"Kitties in {loc.ZoneName}: {arrival.InZone}/{arrival.Total}");
            ImGui.ProgressBar(arrival.Total == 0 ? 0 : (float)arrival.InZone / arrival.Total, new Vector2(compact ? 220 : -1, 6), "");
        }

        if (!compact) DrawAlternatives(loc, aeth, revision);
    }

    private void DrawNoDestination(LootKitty.Core.Sessions.SessionEngine engine)
    {
        if (engine.NextEligible() is { } next)
        {
            Theme.Heading("The Kitty Express is waiting at the platform");
            ImGui.TextUnformatted($"Up next: {next.Owner} · {next.MapType}{(next.Location is { } l ? $" · {l.ZoneName}" : "")}");
            if (ImGui.Button("All aboard! (start next map)")) sessions.Show(sessions.Actions!.Advance());
        }
        else
        {
            Theme.Hint(engine.Data.Queue.Count == 0 ? "No maps in the queue yet." : "Every map in the queue is done.");
        }
    }

    private void DrawActions(TreasureLocation loc, AetheryteAdvice? aeth, TravelAdvice advice, int revision, bool compact)
    {
        var target = aeth?.Recommended?.Aetheryte;
        var teleportLabel = advice.AlreadyInZone ? "Teleport anyway" : $"Kitty Express: Teleport{(target is null ? "" : " to " + target.Name)}";

        if (advice.Primary == PrimaryTravelAction.PlaceFlag && advice.AlreadyInZone)
        {
            ImGui.TextColored(Theme.Green, "You're already in the right zone.");
            FlagButton(loc, primary: true);
            ImGui.SameLine();
            TeleportButton(teleportLabel, target, advice, revision, primary: false);
        }
        else
        {
            TeleportButton(teleportLabel, target, advice, revision, primary: true);
            ImGui.SameLine();
            FlagButton(loc, primary: false);
        }
        if (!advice.CanTeleport && advice.TeleportBlockedReason.Length > 0)
            ImGui.TextColored(Theme.Dim, advice.TeleportBlockedReason);

        if (ImGui.SmallButton("Open map")) actionMessage = express.OpenMap(loc);
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy coordinates"))
        {
            ImGui.SetClipboardText($"{loc.ZoneName} ( {loc.MapX:0.0} , {loc.MapY:0.0} )");
            actionMessage = "Coordinates copied.";
        }
        if (!compact)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Party travel status")) showPartyTab();
        }
    }

    private void TeleportButton(string label, AetheryteInfo? target, TravelAdvice advice, int revision, bool primary)
    {
        var enabled = advice.CanTeleport && target is not null;
        if (!enabled) ImGui.BeginDisabled();
        if (primary) ImGui.PushStyleColor(ImGuiCol.Button, Theme.GoldDim);
        // The click carries the revision the button was drawn for; a changed destination makes it refuse.
        if (ImGui.Button(label + "##tp") && target is not null) actionMessage = express.Teleport(revision, target);
        if (primary) ImGui.PopStyleColor();
        if (!enabled) ImGui.EndDisabled();
    }

    private void FlagButton(TreasureLocation loc, bool primary)
    {
        if (primary) ImGui.PushStyleColor(ImGuiCol.Button, Theme.GoldDim);
        if (ImGui.Button("Place treasure flag")) actionMessage = express.PlaceFlag(loc);
        if (primary) ImGui.PopStyleColor();
    }

    private void DrawAlternatives(TreasureLocation loc, AetheryteAdvice? aeth, int revision)
    {
        ImGui.Separator();
        Theme.Heading("Aetheryte choice");
        Theme.Hint("Picked by straight-line distance on the map; the game has no data about cliffs or rivers. Choose another if you know a better route. Your choice is remembered for this zone.");
        if (aeth?.Recommended is { IsOverride: true })
        {
            ImGui.TextColored(Theme.Pink, "Using your choice for this zone.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Back to automatic")) express.SetOverride(loc.TerritoryId, null);
        }
        if (aeth is null) return;
        foreach (var o in aeth.Alternatives)
        {
            ImGui.TextUnformatted(o.Aetheryte.Name);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Dim, AetheryteDetail(o));
            if (!o.Unlocked) continue;
            ImGui.SameLine();
            if (ImGui.SmallButton($"Use this##{o.Aetheryte.AetheryteId}")) express.SetOverride(loc.TerritoryId, o.Aetheryte.AetheryteId);
            ImGui.SameLine();
            if (ImGui.SmallButton($"Teleport##{o.Aetheryte.AetheryteId}")) actionMessage = express.Teleport(revision, o.Aetheryte);
        }
    }

    private static string AetheryteDetail(AetheryteOption o)
    {
        var parts = new List<string>();
        if (!float.IsNaN(o.MapDistance)) parts.Add($"{o.MapDistance:0.0} map units away");
        else if (!o.SameZone) parts.Add("other zone");
        parts.Add(o.Unlocked ? (o.ListedGilCost is { } c ? $"{c:N0} gil listed" : "unlocked") : "not unlocked");
        return "· " + string.Join(" · ", parts);
    }
}
