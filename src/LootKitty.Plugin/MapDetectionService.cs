using LootKitty.Core.Diagnostics;
using LootKitty.Core.Queue;
using LootKitty.Core.Settings;
using LootKitty.Core.Treasure;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

/// <summary>
/// Fills the queue with the local player's own map: adds it when they hold a deciphered map, and sets the exact spot when
/// they open it from Key Items. Read-only towards the game; checks about once a second. In a multiplayer session each player's own
/// LootKitty adds their map, so everyone's maps arrive through the relay.
/// </summary>
internal sealed class MapDetectionService : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly Notifier notices;
    private readonly SessionController sessions;
    private readonly TreasureCatalog catalog;
    private readonly LootKittySettings settings;
    private readonly DebugLog log;
    private DateTime nextCheck;
    /// <summary>Reading failed: off until the plugin is reloaded or the setting is turned off and on. The setting itself stays the player's.</summary>
    private bool broken;
    private string lastSeen = "";
    /// <summary>Per character: an alt's empty pockets don't mean the main's map was dug up.</summary>
    private readonly Dictionary<string, HeldMap> heldBy = [];
    private (object Data, Guid Map, TreasureLocation Location, DateTime Until)? sentSpot;

    public MapDetectionService(IFramework framework, IClientState clientState, ICondition condition, Notifier notices,
        SessionController sessions, TreasureCatalog catalog, LootKittySettings settings, DebugLog log)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.condition = condition;
        this.notices = notices;
        this.sessions = sessions;
        this.catalog = catalog;
        this.settings = settings;
        this.log = log;
        framework.Update += OnUpdate;
    }

    /// <summary>What detection currently sees, for the Map Queue tab.</summary>
    public string Status { get; private set; } = "";

    public void Dispose() => framework.Update -= OnUpdate;

    private void OnUpdate(IFramework f) => Guard.Run(log, "MapDetectionService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        var now = Steady.Now;
        if (now < nextCheck) return;
        nextCheck = now + Interval;

        if (!settings.AutoAddMyMaps)
        {
            broken = false;
            heldBy.Clear();
        }
        if (!settings.AutoAddMyMaps || broken || !sessions.Settled || !clientState.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) return;
        var engine = sessions.Engine;
        if (engine is not { IsActive: true } || !sessions.IsMine)
        {
            SeeOutside();
            if (engine is { IsActive: true }) Status = $"This session belongs to {engine.Data.Participants.First(p => p.IsLocalPlayer).Name}."; // on an alt: its maps aren't theirs
            return;
        }
        var me = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer);
        if (me is null) return;

        try
        {
            var rank = HeldMapReader.Read(catalog);
            if (!heldBy.TryGetValue(sessions.LocalKey, out var held)) heldBy[sessions.LocalKey] = held = new HeldMap();
            var expected = sessions.Expected!.Data;
            held.See(engine.Data, rank, expected);
            if (rank is null)
            {
                Status = "No deciphered map held.";
                return;
            }

            TreasureLocation? location = null;
            if (TreasureMapWindowReader.Read() is { } reading)
            {
                var r = TreasureMapWindowResolver.Resolve(catalog, rank.RankId, reading);
                location = r.Spot?.ToLocation(r.Confidence);
                Trace($"window {reading.TexturePath} {reading.U},{reading.V} → {r.Reason} [{r.Confidence}]");
            }
            Status = location is null
                ? $"Holding {rank.ShortName}. Open it from Key Items to read the spot."
                : $"Holding {rank.ShortName}: {location.ZoneName} {location.CoordinateText}";

            // Over the relay (or offline) the spot takes a while to show up in the queue: don't send it again every second.
            if (sentSpot is { } s)
            {
                var waiting = location == s.Location && ReferenceEquals(engine.Data, s.Data)
                    && engine.Data.Queue.FirstOrDefault(e => e.Id == s.Map) is { IsFinished: false } queued && queued.Location != s.Location
                    && (now < s.Until || sessions.Sync is { PendingCount: > 0 });
                if (waiting) return;
                sentSpot = null;
            }

            var result = MapAutoFill.OnMapHeld(expected, sessions.Actions!, me.Name, rank, location, held.AllowAdd(location), held.Used);
            held.Done(rank, result);
            if (result.Action == AutoFillAction.None) return;
            if (location is not null && result is { Action: AutoFillAction.LocationSet or AutoFillAction.LocationCorrected, Entry: { } entry })
                sentSpot = (engine.Data, entry.Id, location, now + TimeSpan.FromSeconds(15));
            log.Add(DebugCategory.MapDetection, $"{result.Action}: {result.Message}");
            sessions.LastMessage = result.Message;
            notices.Post("autofill:" + result.Action, result.Message, TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            // A game update changed something we read: stop guessing, keep the plugin running.
            Status = "Map detection unavailable (see debug log).";
            log.Add(DebugCategory.MapDetection, "Detection failed: " + ex.Message);
            broken = true;
        }
    }

    private void SeeOutside()
    {
        if (!heldBy.TryGetValue(sessions.LocalKey, out var held)) return;
        try
        {
            held.SeeOutside(HeldMapReader.Read(catalog));
        }
        catch (Exception ex)
        {
            log.Add(DebugCategory.MapDetection, "Detection failed: " + ex.Message);
            broken = true;
        }
    }

    private void Trace(string message)
    {
        if (message == lastSeen) return;
        lastSeen = message;
        log.Add(DebugCategory.MapDetection, message);
    }
}
