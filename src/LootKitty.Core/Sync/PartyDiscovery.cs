using System.Security.Cryptography;
using System.Text;

namespace LootKitty.Core.Sync;

/// <summary>A party as LootKitty sees it: who leads it and who is in it. Built from the game's party list.</summary>
public sealed record PartyInfo(string LeaderName, string LeaderWorld, IReadOnlyList<(string Name, string World)> Members)
{
    public bool IsParty => Members.Count > 1;

    /// <summary>Directory key: the same for every member of the party, and no name leaves the PC.</summary>
    public string Key => PartyDiscovery.PartyKey(LeaderName, LeaderWorld);

    /// <summary>Roster for the directory: who may get the session code.</summary>
    public IReadOnlyList<string> Roster => Members.Select(m => PartyDiscovery.MemberHash(m.Name, m.World)).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>Changes whenever the leader or anyone in the party changes.</summary>
    public string Signature => Key + "|" + string.Join(",", Roster);
}

/// <summary>
/// Finding the party's session without a code (docs/protocol.md, "Finding the party's session"): the host registers the
/// session under the party key with the roster; members look it up with their own hash.
/// </summary>
public static class PartyDiscovery
{
    public static string PartyKey(string leaderName, string leaderWorld) => Hash($"lootkitty-party-v1|{leaderName}@{leaderWorld}");

    public static string MemberHash(string name, string world) => Hash($"lootkitty-member-v1|{name}@{world}");

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    /// <summary>Host refreshes its entry this often (entries expire after 15 minutes).</summary>
    public static readonly TimeSpan RegisterRefresh = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long to wait between lookups while in a party without a session: quickly right after the party changed or a
    /// session was started (that's when the leader starts one), then rarely, to stay within the relay's free quota.
    /// </summary>
    public static TimeSpan LookupDelay(TimeSpan sincePartyChanged) =>
        sincePartyChanged < TimeSpan.FromMinutes(5) ? TimeSpan.FromSeconds(20)
        : sincePartyChanged < TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(1)
        : TimeSpan.FromMinutes(3);
}
