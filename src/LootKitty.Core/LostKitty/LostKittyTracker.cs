using LootKitty.Core.Sessions;

namespace LootKitty.Core.LostKitty;

/// <summary>
/// Decides each member's <see cref="TravelStatus"/> and who is lost. Conservative on purpose: nobody is "lost" while
/// loading, teleporting, casting, fighting, in a cutscene or duty, still inside a treasure dungeon, disconnected, with
/// stale or missing data, or within the grace period after the destination changed. Lost detection runs only while the
/// party is travelling to or gathering at the treasure.
///
/// Pure: no game or network access. Call <see cref="Evaluate"/> about once a second with fresh observations.
/// </summary>
public sealed class LostKittyTracker(TimeProvider clock, LostKittyOptions? options = null)
{
    private sealed class MemberState
    {
        public DateTimeOffset? WrongZoneSince;
        public DateTimeOffset? WrongInstanceSince;
        /// <summary>When they first counted as lost for the current destination (for the reunion delay).</summary>
        public DateTimeOffset? LostSince;
        public DateTimeOffset? WrongSinceForReunion;
    }

    private readonly Dictionary<string, MemberState> members = new(StringComparer.Ordinal);
    private readonly HashSet<(string, int, IncidentKind)> raised = [];
    private int revision = int.MinValue;
    private Guid session;
    private DateTimeOffset destinationChangedUtc;
    private bool lostDetectionActive;

    public LostKittyOptions Options { get; } = options ?? new LostKittyOptions();

    public static bool LostDetectionApplies(SessionState s) => s is SessionState.Traveling or SessionState.GatheringAtTreasure;

    public TravelBoard Evaluate(TravelContext ctx, IReadOnlyList<MemberInput> input)
    {
        var now = clock.GetUtcNow();
        if (ctx.SessionId != session)
        {
            session = ctx.SessionId;
            raised.Clear();
            revision = int.MinValue;
        }
        if (ctx.DestinationRevision != revision)
        {
            revision = ctx.DestinationRevision;
            destinationChangedUtc = now;
            members.Clear();
        }
        var active = LostDetectionApplies(ctx.State) && ctx.Destination is not null;
        if (active && !lostDetectionActive) destinationChangedUtc = now; // the grace period starts when travel starts
        lostDetectionActive = active;

        var partyInstance = PartyInstance(ctx, input, now);
        var incidents = new List<LostKittyIncident>();
        var result = new List<MemberTravel>(input.Count);
        foreach (var m in input)
        {
            if (!members.TryGetValue(m.Key, out var st)) members[m.Key] = st = new MemberState();
            result.Add(EvaluateOne(ctx, m, st, partyInstance, active, now, incidents));
        }
        foreach (var gone in members.Keys.Except(input.Select(i => i.Key)).ToList()) members.Remove(gone);

        var atTreasure = result.Count(r => r.Status == TravelStatus.AtTreasureLocation);
        var inZone = result.Count(r => r.Status is TravelStatus.AtTreasureLocation or TravelStatus.TravelingToTreasure or TravelStatus.InCorrectZone);
        return new TravelBoard(result, atTreasure, inZone, result.Count, incidents);
    }

    private MemberTravel EvaluateOne(TravelContext ctx, MemberInput m, MemberState st, int? partyInstance, bool active, DateTimeOffset now, List<LostKittyIncident> incidents)
    {
        var o = m.Observation;
        MemberTravel Result(TravelStatus s, bool lost = false, TimeSpan? wrongFor = null) =>
            new(m.Key, m.Name, s, ColorOf(s, lost), lost, wrongFor, o?.Instance);
        MemberTravel Deferred(TravelStatus s)
        {
            // Anything that makes the location meaningless restarts the clocks: grace is counted from the end of it.
            st.WrongZoneSince = null;
            st.WrongInstanceSince = null;
            return Result(s);
        }

        if (!m.Tracked) return Deferred(TravelStatus.LocationUnknown);
        if (m.HasPlugin && !m.Online && o?.Source != ObservationSource.PartyList) return Deferred(TravelStatus.Disconnected);
        if (o is null) return Deferred(TravelStatus.LocationUnknown);
        if (o.Source != ObservationSource.Self && now - o.ObservedUtc > Options.StaleAfter) return Deferred(TravelStatus.SyncStale);
        if (o.Flags.HasFlag(TravelFlags.Loading)) return Deferred(TravelStatus.Loading);
        if (o.Flags.HasFlag(TravelFlags.Teleporting)) return Deferred(TravelStatus.Teleporting);
        if (o.Flags.HasFlag(TravelFlags.InTreasureDungeon) && !SessionStateRules.IsInsideTreasureContent(ctx.State))
            return Deferred(TravelStatus.StillInsideDungeon);

        var dest = ctx.Destination;
        if (dest is null || !active)
        {
            st.WrongZoneSince = st.WrongInstanceSince = null;
            if (dest is null) return Result(TravelStatus.Ready);
            if (o.TerritoryId == dest.TerritoryId) return InZoneStatus(o, Result);
            return Result(Busy(o) ? TravelStatus.Busy : TravelStatus.PreparingToTravel);
        }
        if (o.TerritoryId is not { } territory) return Deferred(TravelStatus.LocationUnknown);

        if (territory == dest.TerritoryId)
        {
            st.WrongZoneSince = null;
            if (partyInstance is { } pi && o.Instance is { } inst && inst != pi)
            {
                if (Busy(o)) return Deferred(TravelStatus.Busy);
                st.WrongInstanceSince ??= Max(now, destinationChangedUtc);
                var wrongFor = now - st.WrongInstanceSince.Value;
                var lost = wrongFor >= Options.WrongInstanceGrace;
                if (lost) MarkLost(ctx, m, st, IncidentKind.WrongInstance, now, incidents);
                return Result(TravelStatus.WrongInstance, lost, wrongFor);
            }
            st.WrongInstanceSince = null;
            Reunite(ctx, m, st, now, incidents);
            return InZoneStatus(o, Result);
        }

        st.WrongInstanceSince = null;
        if (Busy(o)) return Deferred(TravelStatus.Busy);
        st.WrongZoneSince ??= Max(now, destinationChangedUtc);
        var wrongZoneFor = now - st.WrongZoneSince.Value;
        if (wrongZoneFor < Options.WrongZoneGrace) return Result(TravelStatus.PreparingToTravel, false, wrongZoneFor);
        MarkLost(ctx, m, st, IncidentKind.WrongZone, now, incidents);
        return Result(TravelStatus.WrongZone, true, wrongZoneFor);
    }

    private static MemberTravel InZoneStatus(TravelObservation o, Func<TravelStatus, bool, TimeSpan?, MemberTravel> result) => o.Distance switch
    {
        DistanceBucket.AtTreasure => result(TravelStatus.AtTreasureLocation, false, null),
        DistanceBucket.Near or DistanceBucket.Far => result(TravelStatus.TravelingToTreasure, false, null),
        _ => result(TravelStatus.InCorrectZone, false, null),
    };

    private static bool Busy(TravelObservation o) =>
        (o.Flags & (TravelFlags.Casting | TravelFlags.InCombat | TravelFlags.InCutscene | TravelFlags.BoundByDuty | TravelFlags.Occupied)) != 0;

    private void MarkLost(TravelContext ctx, MemberInput m, MemberState st, IncidentKind kind, DateTimeOffset now, List<LostKittyIncident> incidents)
    {
        var since = kind == IncidentKind.WrongZone ? st.WrongZoneSince!.Value : st.WrongInstanceSince!.Value;
        st.LostSince ??= now;
        st.WrongSinceForReunion ??= since;
        if (raised.Add((m.Key, ctx.DestinationRevision, kind)))
            incidents.Add(new LostKittyIncident(m.Key, m.Name, kind, ctx.DestinationRevision, now, now - since));
    }

    private void Reunite(TravelContext ctx, MemberInput m, MemberState st, DateTimeOffset now, List<LostKittyIncident> incidents)
    {
        if (st.LostSince is null) return;
        var delay = now - st.WrongSinceForReunion!.Value;
        st.LostSince = null;
        st.WrongSinceForReunion = null;
        if (raised.Add((m.Key, ctx.DestinationRevision, IncidentKind.Reunion)))
            incidents.Add(new LostKittyIncident(m.Key, m.Name, IncidentKind.Reunion, ctx.DestinationRevision, now, delay));
    }

    /// <summary>
    /// The instance most members in the destination zone are in (ties: the host's, then the lowest). Null when the zone
    /// has no instances or fewer than two members report one: one player alone can't be "in the wrong instance".
    /// </summary>
    private int? PartyInstance(TravelContext ctx, IReadOnlyList<MemberInput> input, DateTimeOffset now)
    {
        if (ctx.Destination is not { } dest) return null;
        var there = input
            .Where(m => m.Tracked && m.Observation is { } o && o.TerritoryId == dest.TerritoryId && o.Instance is > 0
                        && (o.Source == ObservationSource.Self || now - o.ObservedUtc <= Options.StaleAfter)
                        && !o.Flags.HasFlag(TravelFlags.Loading))
            .Select(m => (m.Key, Instance: m.Observation!.Instance!.Value))
            .ToList();
        if (there.Count < 2) return null;
        var groups = there.GroupBy(t => t.Instance).Select(g => (g.Key, Count: g.Count(), Host: g.Any(t => t.Key == ctx.HostKey))).ToList();
        var top = groups.Max(g => g.Count);
        return groups.Where(g => g.Count == top).OrderByDescending(g => g.Host).ThenBy(g => g.Key).First().Key;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    public static StatusColor ColorOf(TravelStatus s, bool lost) => s switch
    {
        TravelStatus.AtTreasureLocation => StatusColor.Green,
        TravelStatus.InCorrectZone or TravelStatus.TravelingToTreasure => StatusColor.Blue,
        TravelStatus.Ready or TravelStatus.PreparingToTravel or TravelStatus.Teleporting or TravelStatus.Loading or TravelStatus.Busy => StatusColor.Yellow,
        TravelStatus.WrongInstance => lost ? StatusColor.Red : StatusColor.Orange,
        TravelStatus.StillInsideDungeon => StatusColor.Orange,
        TravelStatus.WrongZone => StatusColor.Red,
        _ => StatusColor.Gray,
    };

    public static string Label(TravelStatus s) => s switch
    {
        TravelStatus.PreparingToTravel => "Preparing to travel",
        TravelStatus.InCorrectZone => "In the right zone",
        TravelStatus.TravelingToTreasure => "On the way to the treasure",
        TravelStatus.AtTreasureLocation => "At the treasure",
        TravelStatus.WrongZone => "Wrong zone",
        TravelStatus.WrongInstance => "Wrong instance",
        TravelStatus.StillInsideDungeon => "Still inside a dungeon",
        TravelStatus.LocationUnknown => "Location unknown",
        TravelStatus.SyncStale => "No recent update",
        _ => s.ToString(),
    };
}
