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
    private string lastSeen = "";
    // Rank of the deciphered map already handled this holding; cleared when the key item goes away (map used or
    // discarded). Stops a removed or skipped map from being added back every second.
    private uint handledRank;
    // The session object the above applies to. Compared by reference, not id: a shared session keeps the id of the
    // local session it came from, but it is a new queue that has never seen the map.
    private object? handledData;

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
        var now = DateTime.UtcNow;
        if (now < nextCheck) return;
        nextCheck = now + Interval;

        if (!settings.AutoAddMyMaps || !clientState.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) return;
        var engine = sessions.Engine;
        if (engine is not { IsActive: true }) return;
        var me = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer);
        if (me is null) return;

        try
        {
            var rank = HeldMapReader.Read(catalog);
            if (rank is null || rank.RankId != handledRank || !ReferenceEquals(engine.Data, handledData)) handledRank = 0;
            handledData = engine.Data;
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

            var result = MapAutoFill.OnMapHeld(engine.Data, sessions.Actions!, me.Name, rank, location, allowAdd: handledRank == 0);
            handledRank = rank.RankId;
            if (result.Action == AutoFillAction.None) return;
            log.Add(DebugCategory.MapDetection, $"{result.Action}: {result.Message}");
            sessions.LastMessage = result.Message;
            notices.Post("autofill:" + result.Action, result.Message, TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            // A game update changed something we read: stop guessing, keep the plugin running.
            Status = "Map detection unavailable (see debug log).";
            log.Add(DebugCategory.MapDetection, "Detection failed: " + ex.Message);
            settings.AutoAddMyMaps = false;
        }
    }

    private void Trace(string message)
    {
        if (message == lastSeen) return;
        lastSeen = message;
        log.Add(DebugCategory.MapDetection, message);
    }
}
