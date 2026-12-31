namespace LootKitty.Core.Sessions;

/// <summary>
/// The one shared session state. Kitty Express, Lost Kitty, Door Democracy and the profit tracker all read this; none of
/// them keeps its own state machine.
/// </summary>
public enum SessionState
{
    Idle,
    Preparing,
    WaitingForMapLocation,
    Traveling,
    GatheringAtTreasure,
    TreasureCombat,
    PortalDecision,
    InsideTreasureDungeon,
    DungeonDecision,
    RecordingRewards,
    AdvancingQueue,
    SessionCompleted,
}

public static class SessionStateRules
{
    private static readonly Dictionary<SessionState, SessionState[]> Allowed = new()
    {
        [SessionState.Idle] = [SessionState.Preparing],
        [SessionState.Preparing] = [SessionState.WaitingForMapLocation, SessionState.Traveling, SessionState.SessionCompleted],
        [SessionState.WaitingForMapLocation] = [SessionState.Traveling, SessionState.AdvancingQueue, SessionState.Preparing, SessionState.SessionCompleted],
        [SessionState.Traveling] = [SessionState.GatheringAtTreasure, SessionState.WaitingForMapLocation, SessionState.AdvancingQueue, SessionState.SessionCompleted],
        [SessionState.GatheringAtTreasure] = [SessionState.TreasureCombat, SessionState.Traveling, SessionState.AdvancingQueue, SessionState.SessionCompleted],
        // A wipe at the coffer goes back to gathering.
        [SessionState.TreasureCombat] = [SessionState.PortalDecision, SessionState.RecordingRewards, SessionState.GatheringAtTreasure, SessionState.SessionCompleted],
        [SessionState.PortalDecision] = [SessionState.InsideTreasureDungeon, SessionState.RecordingRewards],
        [SessionState.InsideTreasureDungeon] = [SessionState.DungeonDecision, SessionState.RecordingRewards],
        [SessionState.DungeonDecision] = [SessionState.InsideTreasureDungeon, SessionState.RecordingRewards],
        [SessionState.RecordingRewards] = [SessionState.AdvancingQueue, SessionState.SessionCompleted],
        // Empty queue after advancing: back to Preparing until someone adds a map.
        [SessionState.AdvancingQueue] = [SessionState.WaitingForMapLocation, SessionState.Traveling, SessionState.Preparing, SessionState.SessionCompleted],
        [SessionState.SessionCompleted] = [SessionState.Idle],
    };

    public static bool IsAllowed(SessionState from, SessionState to) => Allowed.TryGetValue(from, out var next) && next.Contains(to);

    public static IReadOnlyList<SessionState> NextStates(SessionState from) => Allowed.TryGetValue(from, out var next) ? next : [];

    /// <summary>True while the party is committed to the current map and the queue must not advance on its own.</summary>
    public static bool IsInsideTreasureContent(SessionState s) =>
        s is SessionState.TreasureCombat or SessionState.PortalDecision or SessionState.InsideTreasureDungeon or SessionState.DungeonDecision;

    /// <summary>
    /// Entering a treasure dungeon proves the party is there, whatever the state said: nothing records arriving or the
    /// fight by itself, so it is usually still Traveling.
    /// </summary>
    public static bool DungeonEntryApplies(SessionState s) =>
        s is SessionState.WaitingForMapLocation or SessionState.Traveling or SessionState.GatheringAtTreasure or SessionState.TreasureCombat or SessionState.PortalDecision;

    public static string Label(SessionState s) => s switch
    {
        SessionState.WaitingForMapLocation => "Waiting for map location",
        SessionState.GatheringAtTreasure => "Gathering at treasure",
        SessionState.TreasureCombat => "Treasure combat",
        SessionState.PortalDecision => "Portal decision",
        SessionState.InsideTreasureDungeon => "Inside treasure dungeon",
        SessionState.DungeonDecision => "Dungeon decision",
        SessionState.RecordingRewards => "Recording rewards",
        SessionState.AdvancingQueue => "Advancing queue",
        SessionState.SessionCompleted => "Session completed",
        _ => s.ToString(),
    };
}
