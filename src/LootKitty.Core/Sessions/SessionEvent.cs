namespace LootKitty.Core.Sessions;

public enum SessionEventKind
{
    SessionStarted,
    SessionEnded,
    StateChanged,
    MapAdded,
    MapRemoved,
    MapMoved,
    MapStatusChanged,
    MapLocationSet,
    DestinationChanged,
    ParticipantAdded,
    ParticipantRemoved,
    ParticipantMoved,
    QueueModeChanged,
    SessionImported,
    MemberJoined,
    MemberLeft,
    HostChanged,
    LostKittyIncident,
    DecisionOpened,
    VoteCast,
    DecisionClosed,
    DecisionCancelled,
    DecisionOutcome,
    LootRecorded,
    LootCorrected,
    ExpenseRecorded,
    ExpenseCorrected,
}

/// <summary>
/// Something that happened in a session. <see cref="EventId"/> is unique per event (deduplication); <see cref="Sequence"/>
/// increases per <see cref="Origin"/> (ordering). In local mode the origin is this client; in Phase 3 the relay assigns
/// the authoritative sequence.
/// </summary>
public sealed record SessionEvent(
    Guid EventId,
    string Origin,
    long Sequence,
    SessionEventKind Kind,
    string Actor,
    DateTimeOffset Utc,
    string Detail);

public enum EventAcceptance
{
    Accepted,
    Duplicate,
    Stale,
}

/// <summary>
/// Rejects duplicate and out-of-date events so the same coffer, vote or loot drop is never counted twice even if several
/// clients report it. Remembers a bounded window of event ids.
/// </summary>
public sealed class EventLedger
{
    private readonly int capacity;
    private readonly HashSet<Guid> seen = [];
    private readonly Queue<Guid> order = new();
    private readonly Dictionary<string, long> lastSequence = new(StringComparer.Ordinal);

    public EventLedger(int capacity = 4096)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    public IReadOnlyDictionary<string, long> LastSequences => lastSequence;

    public EventAcceptance TryAccept(SessionEvent e)
    {
        if (seen.Contains(e.EventId)) return EventAcceptance.Duplicate;
        if (lastSequence.TryGetValue(e.Origin, out var last) && e.Sequence <= last) return EventAcceptance.Stale;

        lastSequence[e.Origin] = e.Sequence;
        seen.Add(e.EventId);
        order.Enqueue(e.EventId);
        while (order.Count > capacity) seen.Remove(order.Dequeue());
        return EventAcceptance.Accepted;
    }

    /// <summary>Restores ordering state after a reload, so old events replayed by a reconnect are recognised as stale.</summary>
    public void Restore(IEnumerable<SessionEvent> history)
    {
        foreach (var e in history) TryAccept(e);
    }
}
