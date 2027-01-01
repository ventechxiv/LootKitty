using LootKitty.Core.Diagnostics;
using LootKitty.Core.Treasure;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace LootKitty.Plugin;

public sealed record ProbeLine(string Area, string Finding, bool IsGood);

/// <summary>
/// Phase 1 in-game checks: reads (never writes) each live source the later phases depend on and reports what it
/// returned, so we can confirm behaviour in a real client before building on it. Framework thread only.
/// All struct members used here were verified by reflection against the installed FFXIVClientStructs (2026-12-06).
/// </summary>
internal sealed unsafe class CapabilityProbe(
    TreasureCatalog catalog,
    IClientState clientState,
    IPlayerState playerState,
    IPartyList party,
    IAetheryteList aetherytes,
    IObjectTable objects,
    ICondition condition,
    DebugLog log,
    IPluginLog pluginLog,
    string probeLogPath)
{
    public IReadOnlyList<ProbeLine> Last { get; private set; } = [];
    public DateTimeOffset? LastRunUtc { get; private set; }

    public IReadOnlyList<ProbeLine> Run()
    {
        var lines = new List<ProbeLine>();
        void Add(string area, string finding, bool good)
        {
            lines.Add(new ProbeLine(area, finding, good));
            log.Add(DebugCategory.Capability, $"{area}: {finding}");
        }

        if (!clientState.IsLoggedIn)
        {
            Add("Client", "Not logged in: live checks skipped", false);
            return Finish(lines);
        }

        Add("Catalog", $"{catalog.RankCount} map types, {catalog.SpotCount} spots, {catalog.Problems.Count} problems", catalog.SpotCount > 0);
        Add("Player", $"{playerState.CharacterName} · territory {clientState.TerritoryType} · map {clientState.MapId} · instance {clientState.Instance}", playerState.IsLoaded);

        ProbeKeyItems(Add);
        ProbeMap(Add);
        ProbeWindows(Add);
        ProbeTreasureObjects(Add);
        ProbeParty(Add);

        Add("Aetherytes", $"{aetherytes.Length} unlocked destinations listed" +
            (aetherytes.Length > 0 ? $"; e.g. {aetherytes[0]?.AetheryteData.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText()} {aetherytes[0]?.GilCost} gil" : ""),
            aetherytes.Length > 0);

        var flags = new[] { ConditionFlag.InCombat, ConditionFlag.BoundByDuty, ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent, ConditionFlag.WatchingCutscene };
        Add("Conditions", string.Join(", ", flags.Select(f => $"{f}={condition[f]}")), true);
        return Finish(lines);
    }

    public string AsText() =>
        $"=== Probe {LastRunUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss} ===" + Environment.NewLine +
        string.Join(Environment.NewLine, Last.Select(l => $"{(l.IsGood ? "[ok]" : "[--]")} {l.Area}: {l.Finding}"));

    private IReadOnlyList<ProbeLine> Finish(List<ProbeLine> lines)
    {
        Last = lines;
        LastRunUtc = Steady.Clock.GetUtcNow();
        var text = AsText();
        // Keep every run: appended to probe-log.txt in the plugin's config folder and to dalamud.log.
        try
        {
            File.AppendAllText(probeLogPath, text + Environment.NewLine);
        }
        catch (IOException ex)
        {
            pluginLog.Warning(ex, "Could not write probe log");
        }
        pluginLog.Information("Capability probe:\n{Text}", text);
        return lines;
    }

    /// <summary>Is a deciphered map (TreasureHuntRank.KeyItemName) present in the key item container?</summary>
    private void ProbeKeyItems(Action<string, string, bool> add)
    {
        heldRank = 0;
        var inv = InventoryManager.Instance();
        if (inv == null)
        {
            add("Deciphered map", "InventoryManager unavailable", false);
            return;
        }
        var container = inv->GetInventoryContainer(InventoryType.KeyItems);
        if (container == null || !container->IsLoaded)
        {
            add("Deciphered map", "Key item container not loaded", false);
            return;
        }
        var found = new List<string>();
        for (var i = 0; i < container->Size; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot == null) continue;
            var id = slot->GetItemId();
            if (id == 0) continue;
            if (catalog.RankForKeyItem(id) is { } rank) heldRank = rank.RankId;
            if (catalog.RankForKeyItem(id) is { } rank2) found.Add($"{rank2.KeyItemName} (key item {id}, rank {rank2.RankId}) ×{slot->GetQuantity()}");
        }
        add("Deciphered map", found.Count == 0
            ? $"No deciphered map among {container->Size} key item slots (decipher one, then re-run)"
            : string.Join("; ", found), found.Count > 0);
    }

    /// <summary>What AgentMap holds: flag and the markers of the map currently shown (open your deciphered map, then re-run).</summary>
    private void ProbeMap(Action<string, string, bool> add)
    {
        var map = AgentMap.Instance();
        if (map == null)
        {
            add("Map agent", "AgentMap unavailable", false);
            return;
        }
        add("Map agent", $"current terr {map->CurrentTerritoryId}/map {map->CurrentMapId}, selected terr {map->SelectedTerritoryId}/map {map->SelectedMapId}, flags {map->FlagMarkerCount}, markers {map->MapMarkerCount}, temp {map->TempMapMarkerCount}", true);
        if (map->FlagMarkerCount > 0)
        {
            var f = map->FlagMapMarkers[0];
            // 2026-12-06: FlagMarkerCount stayed 1 with no flag visible in game, so this slot is not proof a flag is set.
            add("Map flag", $"slot 0 (may be stale): terr {f.TerritoryId} map {f.MapId} at {f.XFloat:0.0},{f.YFloat:0.0} icon {f.MapMarker.IconId}", false);
        }
        HeldRankCandidates(add, map->SelectedTerritoryId);
        var temp = map->TempMapMarkers;
        for (var i = 0; i < map->TempMapMarkerCount && i < temp.Length; i++)
        {
            var t = temp[i];
            add("Temp marker", $"#{i} icon {t.MapMarker.IconId} at {t.MapMarker.X},{t.MapMarker.Y} type {t.Type} \"{t.TooltipText}\"", true);
        }
        var markers = map->MapMarkers;
        var icons = new List<string>();
        for (var i = 0; i < map->MapMarkerCount && i < markers.Length; i++)
            icons.Add($"{markers[i].MapMarker.IconId}@{markers[i].MapMarker.X},{markers[i].MapMarker.Y}");
        if (icons.Count > 0) add("Map markers", string.Join(" ", icons.Take(40)), true);
        var ev = map->EventMarkers;
        for (var i = 0; i < (int)ev.LongCount && i < 30; i++)
        {
            var m = ev[i];
            add("Event marker", $"icon {m.IconId} terr {m.TerritoryTypeId} map {m.MapId} pos {m.Position.X:0},{m.Position.Z:0} level {m.LevelId} type {m.MarkerType}", true);
        }
    }

    private uint heldRank;

    /// <summary>Spots of the held map type in the zone the map agent switched to when the deciphered map was opened.</summary>
    private void HeldRankCandidates(Action<string, string, bool> add, uint territory)
    {
        if (heldRank == 0) return;
        var spots = catalog.Spots(heldRank, territory);
        add("Candidates", spots.Count == 0
            ? $"Selected zone {territory} has no spots for rank {heldRank}"
            : $"Rank {heldRank} in zone {territory}: " + string.Join(" · ", spots.Select(s => $"#{s.SpotIndex} ({s.MapX:0.0},{s.MapY:0.0}) world {s.WorldX:0},{s.WorldZ:0}")), spots.Count > 0);
    }

    // Addon names already known not to be the treasure map, to keep the dump short.
    private static readonly string[] NoisyAddons = ["_", "NamePlate", "ChatLog", "Tooltip", "ScreenInfo", "Dalamud"];

    /// <summary>
    /// Lists visible game windows, and dumps the node layout of the deciphered-map window so we can find where the red X
    /// is drawn. The window's name is not known yet, so any visible window whose name mentions Treasure/Hunt/Map is dumped.
    /// Read-only. Structs verified by reflection 2026-12-06: RaptureAtkUnitManager.AllLoadedUnitsList, AtkUnitBase.NameString
    /// / IsVisible / UldManager.NodeList, AtkResNode.Type/NodeId/X/Y/Width/Height/ScreenX/ScreenY/IsVisible().
    /// </summary>
    private void ProbeWindows(Action<string, string, bool> add)
    {
        var mgr = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if (mgr == null)
        {
            add("Windows", "RaptureAtkUnitManager unavailable", false);
            return;
        }
        var visible = new List<string>();
        var list = mgr->AllLoadedUnitsList;
        var entries = list.Entries;
        for (var i = 0; i < list.Count && i < entries.Length; i++)
        {
            var unit = entries[i].Value;
            if (unit == null || !unit->IsVisible) continue;
            var name = unit->NameString;
            if (NoisyAddons.Any(n => name.StartsWith(n, StringComparison.Ordinal))) continue;
            visible.Add(name);
            if (!(name.Contains("Treasure", StringComparison.OrdinalIgnoreCase) || name.Contains("Hunt", StringComparison.OrdinalIgnoreCase)
                  || name.Contains("Map", StringComparison.OrdinalIgnoreCase)) || name is "AreaMap") continue;

            add("Window", $"{name}: pos {unit->X},{unit->Y}, {unit->UldManager.NodeListCount} nodes", true);
            for (var n = 0; n < unit->UldManager.NodeListCount; n++)
            {
                var node = unit->UldManager.NodeList[n];
                if (node == null || !node->IsVisible()) continue;
                add("  node", $"{name} id {node->NodeId} {node->Type} xy {node->X:0},{node->Y:0} size {node->Width}x{node->Height} screen {node->ScreenX:0},{node->ScreenY:0}{DescribeImage(node)}", true);
            }
        }
        add("Windows", "Visible: " + string.Join(", ", visible), true);

        if (TreasureMapWindowReader.Read() is { } reading)
        {
            var r = heldRank == 0 ? null : TreasureMapWindowResolver.Resolve(catalog, heldRank, reading);
            add("Spot from map", $"{reading.TexturePath} crop {reading.U},{reading.V} {reading.Width}x{reading.Height} → " +
                (r is null ? "no deciphered map held" :
                    $"world {r.WorldX:0},{r.WorldZ:0}: {r.Reason} [{r.Confidence}]" +
                    (r.Spot is { } s ? $" = {s.ZoneName} ({s.MapX:0.0},{s.MapY:0.0})" : "")),
                r?.Confidence == LootKitty.Core.Queue.LocationConfidence.Confirmed);
        }
    }

    /// <summary>
    /// For image nodes: which texture and which part (U/V crop) is drawn. If the TreasureMap window shows a crop of the zone
    /// map, the crop's U/V gives the treasure position. Structs verified 2026-12-06: AtkImageNode.PartsList/PartId,
    /// AtkUldPart.U/V/Width/Height/UldAsset, AtkUldAsset.AtkTexture, AtkTexture.Resource/TextureType,
    /// AtkTextureResource.IconId/TexFileResourceHandle, ResourceHandle.FileName, Kernel.Texture.ActualWidth/Height.
    /// </summary>
    private static string DescribeImage(FFXIVClientStructs.FFXIV.Component.GUI.AtkResNode* node)
    {
        if (node->Type != FFXIVClientStructs.FFXIV.Component.GUI.NodeType.Image) return "";
        var img = (FFXIVClientStructs.FFXIV.Component.GUI.AtkImageNode*)node;
        var parts = img->PartsList;
        if (parts == null || parts->Parts == null || img->PartId >= parts->PartCount) return $" part {img->PartId} (no parts list)";
        var part = parts->Parts[img->PartId];
        var text = $" part {img->PartId}/{parts->PartCount} uv {part.U},{part.V} {part.Width}x{part.Height}";
        var asset = part.UldAsset;
        if (asset == null) return text + " (no asset)";
        var tex = asset->AtkTexture;
        text += $" texType {tex.TextureType}";
        var res = tex.Resource;
        if (res != null)
        {
            text += $" icon {res->IconId}";
            if (res->TexFileResourceHandle != null) text += $" file {res->TexFileResourceHandle->FileName.ToString()}";
            if (res->KernelTextureObject != null) text += $" tex {res->KernelTextureObject->ActualWidth}x{res->KernelTextureObject->ActualHeight}";
        }
        if (tex.KernelTexture != null) text += $" kernel {tex.KernelTexture->ActualWidth}x{tex.KernelTexture->ActualHeight}";
        return text;
    }

    /// <summary>Treasure coffers nearby and the TreasureSpot they match (any rank in this territory).</summary>
    private void ProbeTreasureObjects(Action<string, string, bool> add)
    {
        var count = 0;
        foreach (var o in objects)
        {
            if (o is null || o.ObjectKind != ObjectKind.Treasure) continue;
            count++;
            var p = o.Position;
            var matches = catalog.PlayableRanks
                .Select(r => catalog.NearestSpot(r.RankId, clientState.TerritoryType, p.X, p.Z, 5f))
                .Where(s => s is not null)
                .Select(s => $"{catalog.Rank(s!.RankId)?.ShortName} spot {s.SpotIndex} ({s.MapX:0.0},{s.MapY:0.0})")
                .ToList();
            add("Coffer", $"\"{o.Name}\" base {o.BaseId} at {p.X:0.0},{p.Y:0.0},{p.Z:0.0}; within 5y of: {(matches.Count == 0 ? "no spot" : string.Join(", ", matches))}", matches.Count > 0);
        }
        if (count == 0) add("Coffer", "No treasure objects loaded nearby", false);
    }

    private void ProbeParty(Action<string, string, bool> add)
    {
        if (party.Length == 0)
        {
            add("Party", "Not in a party (or solo)", false);
            return;
        }
        for (var i = 0; i < party.Length; i++)
        {
            var m = party[i];
            if (m is null) continue;
            var zone = m.Territory.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText() ?? "?";
            add("Party", $"{m.Name}@{m.World.ValueNullable?.Name.ExtractText()} · territory {m.Territory.RowId} ({zone}) · pos {m.Position.X:0},{m.Position.Z:0}", m.Territory.RowId != 0);
        }
    }
}
