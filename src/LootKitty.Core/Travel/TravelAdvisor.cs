using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Travel;

/// <summary>The local player's situation, read from the game each frame.</summary>
public sealed record PlayerTravelState(
    uint TerritoryId,
    bool InCombat,
    bool BetweenAreas,
    bool BoundByDuty,
    bool Casting,
    bool InCutscene);

public enum PrimaryTravelAction
{
    None,
    Teleport,
    PlaceFlag,
}

public sealed record TravelAdvice(
    PrimaryTravelAction Primary,
    bool AlreadyInZone,
    bool CanTeleport,
    /// <summary>Why the Teleport button is disabled, in plain words. Empty when it is enabled.</summary>
    string TeleportBlockedReason,
    string Headline);

/// <summary>
/// Decides what Kitty Express offers. Teleporting is only ever offered, never done; and it is not suggested when it
/// would not help (already in the right zone) or would interrupt the party (still inside the current map).
/// </summary>
public static class TravelAdvisor
{
    public static TravelAdvice Advise(TreasureLocation? destination, AetheryteAdvice? aetheryte, PlayerTravelState player, SessionState sessionState)
    {
        if (destination is null)
            return new(PrimaryTravelAction.None, false, false, "The next map's location isn't known yet.", "Waiting for the map's location");

        var inZone = player.TerritoryId == destination.TerritoryId;
        var blocked = BlockedReason(aetheryte, player, sessionState);

        if (inZone)
            return new(PrimaryTravelAction.PlaceFlag, true, blocked.Length == 0, blocked,
                "You're already in the right zone. Place the flag and head over.");

        return new(blocked.Length == 0 ? PrimaryTravelAction.Teleport : PrimaryTravelAction.PlaceFlag, false, blocked.Length == 0, blocked,
            $"Next stop: {destination.ZoneName}");
    }

    private static string BlockedReason(AetheryteAdvice? aetheryte, PlayerTravelState p, SessionState s)
    {
        if (SessionStateRules.IsInsideTreasureContent(s)) return "The party is still in the current map.";
        if (p.BetweenAreas) return "Loading…";
        if (p.InCombat) return "Can't teleport in combat.";
        if (p.InCutscene) return "Can't teleport during a cutscene.";
        if (p.BoundByDuty) return "Can't teleport from inside a duty or treasure event.";
        if (p.Casting) return "Already casting.";
        if (aetheryte?.Recommended is null) return "No aetheryte found for this zone.";
        if (!aetheryte.Recommended.Unlocked) return $"{aetheryte.Recommended.Aetheryte.Name} isn't unlocked.";
        return "";
    }
}
