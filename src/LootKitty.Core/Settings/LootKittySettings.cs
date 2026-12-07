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

    // Kitty Express
    /// <summary>After a Kitty Express teleport, place the treasure flag once the destination zone has loaded.</summary>
    public bool AutoFlagAfterTeleport { get; set; } = true;
    /// <summary>Local notice when the next destination changes (rate-limited).</summary>
    public bool KittyExpressNotices { get; set; } = true;
    /// <summary>Player-chosen aetheryte per territory, replacing the automatic pick.</summary>
    public Dictionary<uint, uint> AetheryteOverrides { get; set; } = [];

    // Interface
    public bool ReducedAnimation { get; set; }
    public bool ShowDebugWindowOnStart { get; set; }
    public bool OpenOnLogin { get; set; }

    /// <summary>Allows starting simulated sessions for testing. Simulated sessions are labelled and never counted in lifetime stats.</summary>
    public bool DevelopmentMode { get; set; }
}

public sealed class SettingsStore(string path)
{
    private static readonly IReadOnlyDictionary<int, JsonFileStore.Migration> Migrations = new Dictionary<int, JsonFileStore.Migration>();

    public LoadResult<LootKittySettings> Load() => JsonFileStore.Load(path, LootKittySettings.CurrentSchema, Migrations, () => new LootKittySettings());

    public void Save(LootKittySettings settings) => JsonFileStore.Save(path, settings);
}
