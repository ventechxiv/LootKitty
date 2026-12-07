using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Overlay;

/// <summary>What the compact overlay shows, from the shared session state.</summary>
public enum OverlayMode
{
    /// <summary>No active session.</summary>
    NoSession,
    /// <summary>Getting to the next map: destination, teleport and flag, arrivals, Lost Kitty.</summary>
    Travel,
    /// <summary>At the coffer or in the dungeon: current map, its status, session progress.</summary>
    Treasure,
    /// <summary>A door vote is open (or just ended): the voting panel.</summary>
    Vote,
    /// <summary>A map just finished: its rewards, the night's profit, and the next destination.</summary>
    AfterMap,
}

public static class OverlayModes
{
    /// <summary>How long the result of a vote and a finished map's rewards stay on the overlay.</summary>
    public static readonly TimeSpan VoteResultTime = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan AfterMapTime = TimeSpan.FromMinutes(3);

    public static OverlayMode For(SessionData d, DateTimeOffset now)
    {
        if (d.State is SessionState.Idle or SessionState.SessionCompleted) return OverlayMode.NoSession;
        var vote = d.Decisions.LastOrDefault(x => x.IsActive);
        if (vote is not null && (!vote.IsClosed(now) || now - (vote.ClosedUtc ?? vote.ClosesUtc) <= VoteResultTime)) return OverlayMode.Vote;
        if (d.State == SessionState.DungeonDecision) return OverlayMode.Vote;
        // Marking the map done doesn't change the state (that follows the zone), so a finished current map shows its rewards.
        var current = d.CurrentEntryId is { } id ? d.Queue.FirstOrDefault(e => e.Id == id) : null;
        var currentDone = current?.Status is MapStatus.Completed or MapStatus.Skipped;
        if (SessionStateRules.IsInsideTreasureContent(d.State) && !currentDone) return OverlayMode.Treasure;
        if (d.State == SessionState.RecordingRewards) return OverlayMode.AfterMap;
        return LastFinished(d, now) is not null ? OverlayMode.AfterMap : OverlayMode.Travel;
    }

    /// <summary>The map completed most recently, if within <see cref="AfterMapTime"/>.</summary>
    public static QueueEntry? LastFinished(SessionData d, DateTimeOffset now) =>
        d.Queue.Where(e => e.Status == MapStatus.Completed && e.CompletedUtc is { } c && now - c <= AfterMapTime)
            .OrderByDescending(e => e.CompletedUtc).FirstOrDefault();

    /// <summary>The map whose rewards the after-map view shows: the one just finished, else the current one.</summary>
    public static QueueEntry? RewardsMap(SessionData d, DateTimeOffset now) =>
        LastFinished(d, now) ?? (d.CurrentEntryId is { } id ? d.Queue.FirstOrDefault(e => e.Id == id) : null);
}
