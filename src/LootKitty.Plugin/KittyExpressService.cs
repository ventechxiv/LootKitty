using LootKitty.Core.Diagnostics;
using LootKitty.Core.Notifications;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Travel;
using LootKitty.Core.Treasure;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

public sealed record PartyArrival(int InZone, int NearTreasure, int Total);

/// <summary>
/// Kitty Express: works out where the party goes next, which aetheryte to use and what the player can do about it.
/// Teleports and flags happen only from <see cref="Teleport"/>/<see cref="PlaceFlag"/>, which the UI calls on a click.
/// </summary>
internal sealed class KittyExpressService : IDisposable
{
    /// <summary>World units from the treasure that count as "near" for party members whose position is known.</summary>
    public const float NearTreasureDistance = 40f;

    private readonly SessionController sessions;
    private readonly TreasureCatalog catalog;
    private readonly IReadOnlyList<AetheryteInfo> aetherytes;
    private readonly IReadOnlyDictionary<uint, uint> zoneFallback;
    private readonly LootKittySettings settings;
    private readonly Action saveSettings;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IAetheryteList aetheryteList;
    private readonly IPartyList party;
    private readonly Notifier notices;
    private readonly DebugLog log;

    private Dictionary<uint, UnlockedAetheryte> unlocked = [];
    private DateTime nextRefresh;
    private (int Revision, uint Territory, DateTime Until)? pendingTeleport;
    private int notifiedRevision = -1;
    private Guid notifiedSession;

    public KittyExpressService(SessionController sessions, TreasureCatalog catalog, IReadOnlyList<AetheryteInfo> aetherytes, IReadOnlyDictionary<uint, uint> zoneFallback,
        LootKittySettings settings, Action saveSettings, IFramework framework, IClientState clientState, ICondition condition,
        IAetheryteList aetheryteList, IPartyList party, Notifier notices, DebugLog log)
    {
        this.sessions = sessions;
        this.catalog = catalog;
        this.aetherytes = aetherytes;
        this.zoneFallback = zoneFallback;
        this.settings = settings;
        this.saveSettings = saveSettings;
        this.framework = framework;
        this.clientState = clientState;
        this.condition = condition;
        this.aetheryteList = aetheryteList;
        this.party = party;
        this.notices = notices;
        this.log = log;
        framework.Update += OnUpdate;
        clientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        clientState.TerritoryChanged -= OnTerritoryChanged;
    }

    public int AetheryteCount => aetherytes.Count;

    /// <summary>The map the party is on its way to: the current map, while it isn't finished.</summary>
    public QueueEntry? Destination => sessions.Engine?.CurrentEntry is { IsFinished: false } e ? e : null;

    public AetheryteAdvice? Aetheryte(TreasureLocation? location)
    {
        if (location is null) return null;
        uint? overrideId = settings.AetheryteOverrides.TryGetValue(location.TerritoryId, out var o) ? o : null;
        return AetheryteResolver.Resolve(location, aetherytes, unlocked, zoneFallback, overrideId);
    }

    public void SetOverride(uint territoryId, uint? aetheryteId)
    {
        if (aetheryteId is { } id) settings.AetheryteOverrides[territoryId] = id;
        else settings.AetheryteOverrides.Remove(territoryId);
        saveSettings();
    }

    public IEnumerable<AetheryteInfo> UnlockedAetherytes =>
        aetherytes.Where(a => unlocked.ContainsKey(a.AetheryteId)).OrderBy(a => a.Name);

    public PlayerTravelState Player => new(
        clientState.TerritoryType,
        condition[ConditionFlag.InCombat],
        condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51],
        condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95],
        condition[ConditionFlag.Casting] || condition[ConditionFlag.Casting87],
        condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene]);

    public TravelAdvice Advise(TreasureLocation? location) =>
        TravelAdvisor.Advise(location, Aetheryte(location), Player, sessions.Engine?.State ?? SessionState.Idle);

    /// <summary>
    /// Party members in the destination zone, from the game's own party list (works for members without LootKitty).
    /// "Near" uses positions the client has for members in the same zone; Phase 4 adds synced, labelled data.
    /// </summary>
    public PartyArrival Arrival(TreasureLocation location)
    {
        if (party.Length == 0)
        {
            var here = clientState.TerritoryType == location.TerritoryId ? 1 : 0;
            return new(here, 0, 1);
        }
        int inZone = 0, near = 0;
        for (var i = 0; i < party.Length; i++)
        {
            var m = party[i];
            if (m is null || m.Territory.RowId != location.TerritoryId) continue;
            inZone++;
            if (location.WorldX is { } x && location.WorldZ is { } z)
            {
                var dx = m.Position.X - x;
                var dz = m.Position.Z - z;
                if (MathF.Sqrt(dx * dx + dz * dz) <= NearTreasureDistance) near++;
            }
        }
        return new(inZone, near, party.Length);
    }

    /// <summary>A Kitty Express teleport was accepted by the game: listed fee and the map it is for (for the teleport cost).</summary>
    public event Action<long, Guid?>? TeleportStarted;

    /// <summary>Teleport for the destination the button was drawn for. Refuses if the destination changed since.</summary>
    public string Teleport(int drawnForRevision, AetheryteInfo target)
    {
        var engine = sessions.Engine;
        if (engine is null || !engine.IsDestinationCurrent(drawnForRevision))
            return "The destination changed. Check the new one and click again.";
        if (Destination?.Location is not { } loc) return "No destination.";
        // Check the restrictions against the aetheryte actually clicked (it may be an alternative to the recommended one).
        var targetAdvice = new AetheryteAdvice(new AetheryteOption(target, 0, unlocked.ContainsKey(target.AetheryteId), null, true, false), [], "");
        var advice = TravelAdvisor.Advise(loc, targetAdvice, Player, engine.State);
        if (!advice.CanTeleport) return advice.TeleportBlockedReason;

        if (!GameActions.Teleport(target.AetheryteId)) return "The game didn't accept the teleport.";
        // Long enough for the cast and the loading screen; after a cancelled cast it must not flag some later arrival.
        pendingTeleport = (drawnForRevision, loc.TerritoryId, Steady.Now + TimeSpan.FromMinutes(1));
        TeleportStarted?.Invoke(unlocked.TryGetValue(target.AetheryteId, out var fee) ? fee.ListedGilCost : 0, Destination?.Id);
        log.Add(DebugCategory.Destination, $"Teleport requested to {target.Name} for revision {drawnForRevision}");
        return "";
    }

    public string PlaceFlag(TreasureLocation location)
    {
        if (!GameActions.PlaceFlag(location, catalog)) return "Couldn't place the flag.";
        log.Add(DebugCategory.Destination, $"Flag placed: {location.ZoneName} {location.CoordinateText}");
        return "";
    }

    public string OpenMap(TreasureLocation location) => GameActions.OpenMap(location, catalog) ? "" : "Couldn't open the map.";

    private void OnTerritoryChanged(uint territory) => Guard.Run(log, "KittyExpressService zone change", () => OnTerritoryChangedCore(territory));

    private void OnTerritoryChangedCore(uint territory)
    {
        if (pendingTeleport is not { } p) return;
        pendingTeleport = null;
        if (Steady.Now > p.Until) return;
        var engine = sessions.Engine;
        // Only flag after the destination territory is confirmed, and only if it is still the same destination.
        if (territory != p.Territory || engine is null || !engine.IsDestinationCurrent(p.Revision))
        {
            log.Add(DebugCategory.Destination, $"Arrived in {territory}; teleport was for {p.Territory} rev {p.Revision}: no auto flag");
            return;
        }
        if (settings.AutoFlagAfterTeleport && Destination?.Location is { } loc)
        {
            // TerritoryChanged fires as loading starts; place the flag once the zone is ready.
            pendingFlag = (p.Revision, loc);
        }
    }

    private (int Revision, TreasureLocation Location)? pendingFlag;

    private void OnUpdate(IFramework f) => Guard.Run(log, "KittyExpressService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        var now = Steady.Now;
        if (now >= nextRefresh)
        {
            nextRefresh = now + TimeSpan.FromSeconds(3);
            RefreshUnlocked();
        }

        var player = Player;
        if (pendingFlag is { } f && !player.BetweenAreas && clientState.TerritoryType == f.Location.TerritoryId)
        {
            pendingFlag = null;
            if (sessions.Engine?.IsDestinationCurrent(f.Revision) == true)
            {
                PlaceFlag(f.Location);
                Notify("arrived-flag", settings.PlayfulMessages ? "Welcome to the treasure zone, kitty! Flag placed." : "Arrived. Treasure flag placed.");
            }
        }

        FollowUp(now);
        AnnounceDestination(player);
    }

    private (Guid Map, DateTime Until)? followedUp;

    /// <summary>Host: a current map whose spot was unknown got one, so the party is on its way (see <see cref="QueueFollowUp"/>).</summary>
    private void FollowUp(DateTime now)
    {
        // With the changes still on their way: they may be about this very map.
        if (sessions.Expected is not { IsActive: true } engine || sessions.Actions is not { } actions) return;
        // Over the relay the change takes a moment to come back: don't send it again every frame.
        if (followedUp is { } f && f.Map == engine.Data.CurrentEntryId && now < f.Until) return;
        if (QueueFollowUp.StartTravel(engine.Data, actions) is { } map) followedUp = (map, now + TimeSpan.FromSeconds(15));
    }

    private void AnnounceDestination(PlayerTravelState player)
    {
        var engine = sessions.Engine;
        if (engine is not { IsActive: true })
        {
            notifiedRevision = -1;
            return;
        }
        if (engine.Data.SessionId != notifiedSession)
        {
            notifiedSession = engine.Data.SessionId;
            notifiedRevision = engine.Data.DestinationRevision; // don't announce on load/restore
            return;
        }
        if (engine.Data.DestinationRevision == notifiedRevision) return;
        // Don't prompt players still inside the previous map, loading or in a cutscene; announce once they're free.
        if (player.BetweenAreas || player.InCutscene || player.BoundByDuty || SessionStateRules.IsInsideTreasureContent(engine.State)) return;
        notifiedRevision = engine.Data.DestinationRevision;
        if (!settings.KittyExpressNotices) return;

        var playful = settings.PlayfulMessages;
        if (Destination is not { } dest)
        {
            if (engine.Data.Queue.Count > 0 && engine.RemainingCount == 0) Notify("finished", KittyMessages.QueueFinished(playful));
            return;
        }
        if (dest.Location is not { } loc)
        {
            Notify("waiting", KittyMessages.WaitingForLocation(playful, dest.Owner));
            return;
        }
        Notify("next", player.TerritoryId == loc.TerritoryId
            ? KittyMessages.AlreadyInZone(playful)
            : KittyMessages.NextDestination(playful, dest.Owner, loc.ZoneName));
    }

    private void Notify(string key, string message)
    {
        log.Add(DebugCategory.Destination, "Notice: " + message);
        notices.Post(key, message, TimeSpan.FromSeconds(10));
    }

    private void RefreshUnlocked()
    {
        if (!clientState.IsLoggedIn) return;
        var fresh = new Dictionary<uint, UnlockedAetheryte>();
        foreach (var e in aetheryteList)
        {
            if (e is null) continue;
            // Housing entries share this list (seen in game 2026-12-06: "Estate Hall (Private)"); keep real aetherytes only.
            if (e.IsSharedHouse || e.IsApartment || e.Ward != 0 || e.Plot != 0) continue;
            if (e.AetheryteData.ValueNullable is not { IsAetheryte: true }) continue;
            fresh.TryAdd(e.AetheryteId, new UnlockedAetheryte(e.AetheryteId, e.GilCost));
        }
        unlocked = fresh;
    }
}
