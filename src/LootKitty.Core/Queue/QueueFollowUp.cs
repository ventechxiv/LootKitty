using LootKitty.Core.Sessions;

namespace LootKitty.Core.Queue;

/// <summary>
/// The party moved on to a map whose spot wasn't known. Once it is, they are on their way: without this the session kept
/// waiting for a location, nobody could count as lost, and the next "Next map" marked the map skipped instead of done.
/// Done by the host as normal changes, so every version of LootKitty in the session agrees.
/// </summary>
public static class QueueFollowUp
{
    /// <returns>The map that is now being travelled to, or null if there was nothing to do.</returns>
    public static Guid? StartTravel(SessionData d, ISessionActions actions)
    {
        if (d.State != SessionState.WaitingForMapLocation || !actions.CanHost) return null;
        if (d.Queue.FirstOrDefault(e => e.Id == d.CurrentEntryId) is not { IsFinished: false, Location: not null } current) return null;
        if (current.Status is MapStatus.Waiting or MapStatus.UpNext) actions.SetMapStatus(current.Id, MapStatus.Traveling);
        actions.SetState(SessionState.Traveling, false, "The map's location is known");
        return current.Id;
    }

    /// <summary>
    /// Ending the session: the map the party was on, if it isn't marked done. Nobody presses Next map after the last map of
    /// the night, and without this it never counted in the history. Null when there is none, or the party never set out for it.
    /// </summary>
    public static QueueEntry? LastMap(SessionData d) =>
        d.Queue.FirstOrDefault(e => e.Id == d.CurrentEntryId) is { IsFinished: false, Status: not (MapStatus.Waiting or MapStatus.UpNext) } e ? e : null;

    /// <summary>Whether that map was dug up, as far as can be told (the host can correct it): past the portal, or loot came from it.</summary>
    public static bool LooksDone(SessionData d, QueueEntry map, bool hasLoot) =>
        hasLoot || map.Portal == PortalOutcome.PortalOpened || map.Status is MapStatus.PortalOpened or MapStatus.InsideDungeon || d.State == SessionState.RecordingRewards;
}
