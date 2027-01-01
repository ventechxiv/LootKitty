using LootKitty.Core.Queue;

namespace LootKitty.Core.Sessions;

public sealed class Participant
{
    public string Name { get; set; } = "";
    public string World { get; set; } = "";
    public bool IsLocalPlayer { get; set; }
    /// <summary>False for party members without LootKitty: they take part manually and are never shown as "disconnected".</summary>
    public bool HasPlugin { get; set; }
    /// <summary>Relay member id when this player is in a multiplayer session with LootKitty; null for players added by hand.</summary>
    public string? MemberId { get; set; }
    public DateTimeOffset JoinedUtc { get; set; }

    public string Key => $"{Name}@{World}";
}

public sealed record StateTransition(
    SessionState From,
    SessionState To,
    string Reason,
    string Actor,
    DateTimeOffset Utc,
    bool IsOverride);

/// <summary>
/// The persisted session. Plain data so it serialises as-is; all changes go through <see cref="SessionEngine"/>.
/// </summary>
public sealed class SessionData
{
    public const int CurrentSchema = 1;

    public int SchemaVersion { get; set; } = CurrentSchema;
    public Guid SessionId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Map night";
    /// <summary>Simulated/demo sessions are labelled everywhere and never feed lifetime statistics.</summary>
    public bool IsSimulated { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public SessionState State { get; set; } = SessionState.Idle;
    public List<Participant> Participants { get; set; } = [];
    public List<QueueEntry> Queue { get; set; } = [];
    /// <summary>Queue entry the party is currently doing or travelling to.</summary>
    public Guid? CurrentEntryId { get; set; }
    public QueueMode Mode { get; set; } = QueueMode.ManualOrder;
    /// <summary>Bumped on every destination change. A teleport button drawn for an older revision must not act.</summary>
    public int DestinationRevision { get; set; }
    public List<StateTransition> Transitions { get; set; } = [];
    public List<SessionEvent> Events { get; set; } = [];
    public long LastLocalSequence { get; set; }
    /// <summary>Member id of the session host in a multiplayer session (from <c>host.change</c> events); null in local mode.</summary>
    public string? HostMemberId { get; set; }
    /// <summary>Connection details of a multiplayer session; null in local mode.</summary>
    public SyncInfo? Sync { get; set; }
    /// <summary>True once the host shared the session (<c>session.import</c>); before that a joined session is empty.</summary>
    public bool Imported { get; set; }
    /// <summary>Lost Kitty statistics: wrong turns and reunions, one per (player, destination, kind).</summary>
    public List<LostKittyRecord> LostKittyIncidents { get; set; } = [];
    /// <summary>Door Democracy: every decision point of the session, with its votes and what actually happened.</summary>
    public List<LootKitty.Core.Dungeon.DoorDecision> Decisions { get; set; } = [];
    /// <summary>Loot and gil received, shared with the session (local sessions keep everything here).</summary>
    public List<LootKitty.Core.Economy.LootRecord> Loot { get; set; } = [];
    /// <summary>Map purchases, teleport fees and other costs, shared with the session.</summary>
    public List<LootKitty.Core.Economy.ExpenseRecord> Expenses { get; set; } = [];
    /// <summary>
    /// This PC only: the player's own loot and costs in a multiplayer session while "Share my loot" is off. Never sent, never
    /// part of the shared state; published (and moved to <see cref="Loot"/>) if the player turns sharing on.
    /// </summary>
    public List<LootKitty.Core.Economy.LootRecord> PrivateLoot { get; set; } = [];
    public List<LootKitty.Core.Economy.ExpenseRecord> PrivateExpenses { get; set; } = [];
    /// <summary>This PC's note of players who left themselves out of rankings (from their status), so history boards respect it.</summary>
    public List<string> UnrankedKeys { get; set; } = [];
    /// <summary>This PC's characters in a finished session, also when they had left it before the end.</summary>
    public List<string> OwnerKeys { get; set; } = [];
    public IEnumerable<string> MyKeys() => Participants.Where(p => p.IsLocalPlayer).Select(p => p.Key).Union(OwnerKeys);
    /// <summary>Ids of maps taken out of the queue. The relay never accepts an id twice, so they can't be used again.</summary>
    public List<Guid> RemovedMapIds { get; set; } = [];
    /// <summary>Players with LootKitty who left: what they did still counts in statistics and the recap.</summary>
    public List<SnapshotParticipant> FormerMembers { get; set; } = [];

    /// <summary>Everyone who took part: the players now, then those who left.</summary>
    public IEnumerable<SnapshotParticipant> Everyone() =>
        Participants.Select(p => new SnapshotParticipant(p.Name, p.World)).Concat(FormerMembers).Distinct();

    public TimeSpan Duration(DateTimeOffset now) => (EndedUtc ?? now) - StartedUtc;
}

public sealed record LostKittyRecord(string Key, string Name, LootKitty.Core.LostKitty.IncidentKind Kind, int Revision, DateTimeOffset Utc, double DelaySeconds);

/// <summary>This client's connection to a multiplayer session. Saved with the session so a reload reconnects as the same member.</summary>
public sealed class SyncInfo
{
    public string RelayUrl { get; set; } = "";
    public string Code { get; set; } = "";
    public string? MemberId { get; set; }
    /// <summary>Reconnect secret from the relay's <c>welcome</c>. Only meaningful for this session.</summary>
    public string? Token { get; set; }
    /// <summary>Last relay event applied to this copy of the session.</summary>
    public long LastSeq { get; set; }
    /// <summary>When that event happened (the relay's time).</summary>
    public DateTimeOffset? LastEventUtc { get; set; }
    /// <summary>Changes the relay hasn't confirmed yet, so a reload while offline doesn't lose them.</summary>
    public List<SavedCommand> Pending { get; set; } = [];
    /// <summary>Host: the session still to be shared, until it has been sent.</summary>
    public SessionSnapshot? Import { get; set; }
}

/// <param name="Utc">When it was done: it may only count much later (the relay was out of reach).</param>
public sealed record SavedCommand(string CommandId, string Op, string Frame, DateTimeOffset? Utc = null);
