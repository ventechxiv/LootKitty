using LootKitty.Core.Queue;

namespace LootKitty.Core.Sessions;

public sealed record SnapshotParticipant(string Name, string World);

/// <summary>
/// The shared part of a session, sent by the host once (<c>session.import</c>) when a local session becomes a multiplayer
/// one. History (transitions, local events) stays on the host's PC.
/// </summary>
public sealed record SessionSnapshot(
    Guid SessionId,
    string Name,
    DateTimeOffset StartedUtc,
    SessionState State,
    QueueMode Mode,
    Guid? CurrentEntryId,
    int DestinationRevision,
    List<SnapshotParticipant> Participants,
    List<QueueEntry> Queue)
{
    public static SessionSnapshot From(SessionData d) => new(
        d.SessionId, d.Name, d.StartedUtc, d.State, d.Mode, d.CurrentEntryId, d.DestinationRevision,
        d.Participants.Select(p => new SnapshotParticipant(p.Name, p.World)).ToList(),
        d.Queue.ToList());
}
