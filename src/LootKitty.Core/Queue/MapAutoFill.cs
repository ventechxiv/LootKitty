using LootKitty.Core.Sessions;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Queue;

public enum AutoFillAction
{
    /// <summary>Nothing to do (already queued, or no session).</summary>
    None,
    Added,
    LocationSet,
    /// <summary>A manual or "likely" location was replaced by one confirmed from the game.</summary>
    LocationCorrected,
}

/// <param name="Entry">The queue entry concerned, if it is already in the queue (an added map in a multiplayer session appears when the relay confirms it).</param>
public sealed record AutoFillResult(AutoFillAction Action, QueueEntry? Entry, string Message);

/// <summary>
/// The deciphered map the player holds, and whether it was dealt with: a map the player removed or skipped must not come
/// back every second. A map first recognised only by its type may turn out to be the next one of that type once it is
/// opened (the one in the queue isn't marked done yet): that one may still be added.
/// </summary>
public sealed class HeldMap
{
    private uint rank;
    // By reference, not id: a shared session keeps the id of the local session it came from, but its queue has never seen the map.
    private SessionData? data;
    private SessionData? shown;
    private Guid? byType;
    private Guid? entry;
    private bool unwanted;
    private readonly HashSet<Guid> used = [];

    /// <summary>Queued maps whose key item is gone (dug up, usually): a map held now is never one of these.</summary>
    public IReadOnlySet<Guid> Used => used;

    /// <summary>Call first, with what is held now (null: nothing).</summary>
    /// <param name="expected">The session with our waiting changes, if different.</param>
    public void See(SessionData d, TreasureRank? held, SessionData? expected = null)
    {
        shown = expected ?? d;
        // Taken out or skipped by the player, then the session was shared: it is the same session, so it stays out.
        unwanted = data is not null && data.SessionId == d.SessionId && held?.RankId == rank
            && (unwanted || (entry is { } x && (data.RemovedMapIds.Contains(x) || data.Queue.Any(q => q.Id == x && q.Status == MapStatus.Skipped))));
        if (data is not null && !ReferenceEquals(d, data))
        {
            // Sharing keeps the maps and their ids. After rejoining, a new map can get the id of one only this PC had: forget those.
            used.IntersectWith(shown.Queue.Select(e => e.Id));
            if (shown.Queue.All(e => e.Id != entry)) entry = null;
        }
        if (entry is { } e && (held is null || held.RankId != rank))
        {
            used.Add(e);
            entry = null;
        }
        if (held is null || held.RankId != rank || (!ReferenceEquals(d, data) && !unwanted)) (rank, byType) = (0, null);
        data = d;
    }

    /// <summary>Without a running session: only notices that the map is gone, so the next one isn't taken for it later.</summary>
    public void SeeOutside(TreasureRank? held)
    {
        if (held is not null && held.RankId == rank) return;
        if (entry is { } e) used.Add(e);
        (rank, byType, entry, unwanted) = (0, null, null, false);
    }

    public bool AllowAdd(TreasureLocation? location) =>
        rank == 0 || (byType is { } id && location is not null && shown!.Queue.Any(e => e.Id == id && e.Status != MapStatus.Skipped));

    public void Done(TreasureRank held, AutoFillResult result)
    {
        if (rank == 0) byType = result.Action == AutoFillAction.None ? result.Entry?.Id : null;
        else if (result.Action == AutoFillAction.Added) byType = null;
        rank = held.RankId;
        if (result.Entry is { } e) (entry, unwanted) = (e.Id, false);
    }
}

/// <summary>
/// Keeps the local player's own map in the queue without manual entry. Called repeatedly (about once a second) with what
/// the game currently shows; it is idempotent, so repeated calls with the same input change nothing.
///
/// Inputs: the deciphered map the player holds (key item → rank) and, once they open it, the spot read from the
/// TreasureMap window. A player holds at most one deciphered map at a time, so an unfinished queue entry for the same
/// owner and map type is treated as that map.
/// </summary>
public static class MapAutoFill
{
    /// <param name="allowAdd">False once this holding has already been handled (added, or removed by the player): then only
    /// existing entries are updated, so a map the player removed or skipped is not added back every second.</param>
    public static AutoFillResult OnMapHeld(SessionEngine engine, string owner, TreasureRank rank, TreasureLocation? location, string actor, bool allowAdd = true) =>
        OnMapHeld(engine.Data, new LocalSessionActions(engine, () => actor), owner, rank, location, allowAdd);

    public static AutoFillResult OnMapHeld(SessionData data, ISessionActions actions, string owner, TreasureRank rank, TreasureLocation? location, bool allowAdd = true, IReadOnlySet<Guid>? used = null)
    {
        if (data.State is SessionState.Idle or SessionState.SessionCompleted) return new(AutoFillAction.None, null, "");
        if (location is { Confidence: LocationConfidence.Unknown }) location = null;

        var mine = data.Queue
            .Where(e => !e.IsFinished && e.RankId == rank.RankId && string.Equals(e.Owner, owner, StringComparison.Ordinal) && used?.Contains(e.Id) != true)
            .OrderByDescending(e => e.Id == data.CurrentEntryId) // the one the party is waiting for, not just the first in the list
            .ToList();

        if (location is null)
        {
            if (mine.Count > 0 || !allowAdd) return new(AutoFillAction.None, mine.FirstOrDefault(), "");
            var added = Add(data, actions, owner, rank, null);
            return new(AutoFillAction.Added, added, $"Added {owner}'s {rank.ShortName}. Open it from Key Items to set the spot.");
        }

        if (mine.FirstOrDefault(e => SameSpot(e.Location, location)) is { } same)
        {
            // Same spot already queued; only upgrade "likely" to confirmed.
            if (same.Location!.Confidence == LocationConfidence.Candidate && location.Confidence == LocationConfidence.Confirmed)
            {
                actions.SetLocation(same.Id, location);
                return new(AutoFillAction.LocationSet, same, $"{owner}'s map confirmed: {location.ZoneName} {location.CoordinateText}");
            }
            return new(AutoFillAction.None, same, "");
        }

        if (mine.FirstOrDefault(e => e.Location is null) is { } open)
        {
            actions.SetLocation(open.Id, location);
            return new(AutoFillAction.LocationSet, open, $"{owner}'s map: {location.ZoneName} {location.CoordinateText}");
        }

        // A different spot is queued for this map. Game-confirmed beats a hand-picked or "likely" spot;
        // a different *confirmed* spot means an older map that was never finished, so this is a new map.
        if (location.Confidence == LocationConfidence.Confirmed
            && mine.FirstOrDefault(e => e.Location!.Confidence != LocationConfidence.Confirmed) is { } guessed)
        {
            actions.SetLocation(guessed.Id, location);
            return new(AutoFillAction.LocationCorrected, guessed, $"Corrected {owner}'s map to {location.ZoneName} {location.CoordinateText}");
        }
        if (mine.Count > 0 && location.Confidence != LocationConfidence.Confirmed)
            return new(AutoFillAction.None, mine[0], ""); // never let a guess add a duplicate
        if (!allowAdd) return new(AutoFillAction.None, mine.FirstOrDefault(), "");
        // Same physical map already finished (e.g. after a plugin reload): don't queue it again.
        if (data.Queue.Any(e => e.IsFinished && e.RankId == rank.RankId && e.Owner == owner && SameSpot(e.Location, location)))
            return new(AutoFillAction.None, null, "");

        var entry = Add(data, actions, owner, rank, location);
        return new(AutoFillAction.Added, entry, $"Added {owner}'s {rank.ShortName}: {location.ZoneName} {location.CoordinateText}");
    }

    private static QueueEntry? Add(SessionData data, ISessionActions actions, string owner, TreasureRank rank, TreasureLocation? location)
    {
        var id = MapId(data, owner, rank.RankId);
        actions.AddMap(id, owner, rank.RankId, rank.ShortName, location);
        return data.Queue.FirstOrDefault(e => e.Id == id);
    }

    /// <summary>
    /// Id for the owner's next map of this type: the same on every try, so a map added twice before the relay answered
    /// (or by a reload) is one map. Never the id of a map that is or was in the queue, so the owner's next map of the type
    /// is a new one (the relay refuses an id it has seen before, even after the map was removed).
    /// </summary>
    public static Guid MapId(SessionData data, string owner, uint rankId)
    {
        var finished = data.Queue.Count(e => e.IsFinished && e.RankId == rankId && e.Owner == owner);
        for (var n = finished; ; n++)
        {
            var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{data.SessionId:N}|{owner}|{rankId}|{n}"));
            var id = new Guid(bytes.AsSpan(0, 16));
            if (!data.RemovedMapIds.Contains(id) && data.Queue.All(e => e.Id != id)) return id;
        }
    }

    private static bool SameSpot(TreasureLocation? a, TreasureLocation b) =>
        a is not null && a.TerritoryId == b.TerritoryId && a.SpotIndex is not null && a.SpotIndex == b.SpotIndex;
}
