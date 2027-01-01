using LootKitty.Core.Persistence;

namespace LootKitty.Core.Settings;

/// <summary>
/// User preferences. Privacy-sensitive options default to off: nothing leaves this PC until the player opts in.
/// </summary>
public sealed class LootKittySettings
{
    public const int CurrentSchema = 1;

    public int SchemaVersion { get; set; } = CurrentSchema;

    // Privacy
    /// <summary>Consent to use the relay. Off until the player accepts the one-time notice (or ticks it in Settings).</summary>
    public bool MultiplayerConsent { get; set; }
    /// <summary>Relay address (http/https). Empty: the one built into this version.</summary>
    public string RelayUrl { get; set; } = "";
    /// <summary>The offer to look for the party's session was answered with "Not now": don't bring it up again by itself.</summary>
    public bool PartyOfferDeclined { get; set; }
    /// <summary>Sessions a character left (character and code), so the automatic join leaves them out for a day, also after a restart.</summary>
    public Dictionary<string, DateTime> LeftSessions { get; set; } = [];
    /// <summary>In a party: starting a session makes it multiplayer, and party members join it without a code.</summary>
    public bool AutoPartySessions { get; set; } = true;
    /// <summary>Share position relative to the treasure with the session (Phase 4). Zone sharing is separate.</summary>
    public bool SharePosition { get; set; }
    public bool ShareZone { get; set; } = true;
    public bool ExcludeMeFromRankings { get; set; }
    public bool TrackLostKittyStats { get; set; } = true;

    // Fun
    public bool PlayfulMessages { get; set; } = true;
    public bool TeasingTitles { get; set; } = true;
    public bool LostKittyEnabled { get; set; } = true;

    // Maps
    /// <summary>Add my deciphered map to the queue and read its spot when I open it.</summary>
    public bool AutoAddMyMaps { get; set; } = true;
    /// <summary>Echo LootKitty notices in my own chat log (local only; never party chat).</summary>
    public bool ChatNotifications { get; set; } = true;

    // Door Democracy
    public LootKitty.Core.Dungeon.VotingMode DefaultVotingMode { get; set; } = LootKitty.Core.Dungeon.VotingMode.Majority;
    public int VoteSeconds { get; set; } = 30;
    /// <summary>Use the game's treasure dungeon messages (portal, gates, who touched the gate). Host records them.</summary>
    public bool AutoDetectDungeon { get; set; } = true;
    /// <summary>Local chat notice when a door vote opens and when it ends.</summary>
    public bool VoteNotices { get; set; } = true;

    // Loot and profit
    /// <summary>Record the loot and gil I receive at treasure maps (from my own inventory changes; stays on this PC unless shared).</summary>
    public bool TrackLoot { get; set; } = true;
    /// <summary>In a multiplayer session, share my loot, gil and costs with the party (party-wide profit). Off until I opt in.</summary>
    public bool ShareLoot { get; set; }
    /// <summary>Ask Universalis (universalis.app) for market prices of my loot. Sends item ids and my world or data center name.</summary>
    public bool UseUniversalis { get; set; }
    public LootKitty.Core.Economy.PriceMethod PriceMethod { get; set; } = LootKitty.Core.Economy.PriceMethod.RecentMedian;
    public LootKitty.Core.Economy.PriceScope PriceScope { get; set; } = LootKitty.Core.Economy.PriceScope.DataCenter;
    /// <summary>Prices I typed myself, per item id. Always win over market data.</summary>
    public Dictionary<uint, long> ManualPrices { get; set; } = [];
    /// <summary>Record the gil a Kitty Express teleport actually cost.</summary>
    public bool TrackTeleportCosts { get; set; } = true;
    /// <summary>Local notice when a map's loot was recorded ("+3,430 gil and 4 items").</summary>
    public bool LootNotices { get; set; } = true;
    /// <summary>Local notice when you reach the treasure before the others, and when the last kitty arrives.</summary>
    public bool ArrivalNotices { get; set; } = true;
    /// <summary>Funny lines in the recap (each based on something that happened).</summary>
    public bool RecapJokes { get; set; } = true;

    // Kitty Express
    /// <summary>After a Kitty Express teleport, place the treasure flag once the destination zone has loaded.</summary>
    public bool AutoFlagAfterTeleport { get; set; } = true;
    /// <summary>Local notice when the next destination changes (rate-limited).</summary>
    public bool KittyExpressNotices { get; set; } = true;
    /// <summary>Player-chosen aetheryte per territory, replacing the automatic pick.</summary>
    public Dictionary<uint, uint> AetheryteOverrides { get; set; } = [];

    // Overlay
    /// <summary>The compact overlay: what matters right now (travel, treasure, vote, rewards) without the main window.</summary>
    public bool ShowOverlay { get; set; }
    /// <summary>Locked: can't be moved or resized by accident.</summary>
    public bool OverlayLocked { get; set; }
    /// <summary>Background opacity, 0.2 to 1.</summary>
    public float OverlayOpacity { get; set; } = 0.85f;
    public bool OverlayHideInCombat { get; set; }
    public bool OverlayHideInCutscenes { get; set; } = true;
    /// <summary>Hide in duties other than treasure dungeons (e.g. a roulette while the session waits).</summary>
    public bool OverlayHideInOtherDuties { get; set; } = true;
    public bool OverlayHideWithoutSession { get; set; } = true;

    // Interface
    public bool ReducedAnimation { get; set; }
    public bool ShowDebugWindowOnStart { get; set; }
    public bool OpenOnLogin { get; set; }
    /// <summary>Last version whose "What's new" was shown.</summary>
    public string LastSeenChangelog { get; set; } = "";

    /// <summary>Allows starting simulated sessions for testing. Simulated sessions are labelled and never counted in lifetime stats.</summary>
    public bool DevelopmentMode { get; set; }
}

public sealed class SettingsStore(string path)
{
    private static readonly IReadOnlyDictionary<int, JsonFileStore.Migration> Migrations = new Dictionary<int, JsonFileStore.Migration>();

    private bool busy;

    public LoadResult<LootKittySettings> Load()
    {
        var r = JsonFileStore.Load(path, LootKittySettings.CurrentSchema, Migrations, () => new LootKittySettings());
        busy = r.Status is LoadStatus.Busy or LoadStatus.TooNew;
        return r;
    }

    public void Save(LootKittySettings settings)
    {
        // The player's own settings couldn't be read: keep them, don't replace them with defaults.
        if (busy) JsonFileStore.KeepAside(path);
        busy = false;
        JsonFileStore.Save(path, settings);
    }
}
