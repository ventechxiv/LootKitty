using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

public class PartyDiscoveryTests
{
    private static PartyInfo Party(params (string, string)[] members) => new(members[0].Item1, members[0].Item2, members);

    [Fact]
    public void Every_member_computes_the_same_key_and_roster_whatever_the_list_order()
    {
        var a = Party(("Nyxxie", "Lamia"), ("Zoey", "Lamia"), ("Lily", "Faerie"));
        var b = new PartyInfo("Nyxxie", "Lamia", [("Lily", "Faerie"), ("Nyxxie", "Lamia"), ("Zoey", "Lamia")]);
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(a.Roster, b.Roster);
        Assert.Equal(64, a.Key.Length);
        Assert.Contains(PartyDiscovery.MemberHash("Zoey", "Lamia"), a.Roster);
        Assert.DoesNotContain("Zoey", a.Key + string.Concat(a.Roster), StringComparison.Ordinal);
    }

    [Fact]
    public void Signature_changes_with_leader_or_members()
    {
        var a = Party(("Nyxxie", "Lamia"), ("Zoey", "Lamia"));
        Assert.NotEqual(a.Signature, Party(("Zoey", "Lamia"), ("Nyxxie", "Lamia")).Signature);
        Assert.NotEqual(a.Signature, Party(("Nyxxie", "Lamia"), ("Zoey", "Lamia"), ("Lily", "Faerie")).Signature);
        Assert.False(Party(("Nyxxie", "Lamia")).IsParty);
    }

    [Fact]
    public void Lookups_are_quick_after_a_party_change_then_slow_down()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), PartyDiscovery.LookupDelay(TimeSpan.FromMinutes(1)));
        Assert.Equal(TimeSpan.FromMinutes(1), PartyDiscovery.LookupDelay(TimeSpan.FromMinutes(10)));
        Assert.Equal(TimeSpan.FromMinutes(3), PartyDiscovery.LookupDelay(TimeSpan.FromHours(2)));
    }
}
