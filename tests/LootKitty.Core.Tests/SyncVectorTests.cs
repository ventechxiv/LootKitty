using System.Text.Json.Nodes;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

/// <summary>protocol/test-vectors.json: the same file the TypeScript relay is tested with.</summary>
public class SyncVectorTests
{
    private static readonly Lazy<JsonObject> Vectors = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "protocol", "test-vectors.json"))) dir = dir.Parent;
        if (dir is null) throw new FileNotFoundException("protocol/test-vectors.json not found above " + AppContext.BaseDirectory);
        return (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "protocol", "test-vectors.json")))!;
    });

    public static TheoryData<string> PermissionCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors.Value["permissions"]!["cases"]!.AsArray()) data.Add(c!["name"]!.GetValue<string>());
        return data;
    }

    public static TheoryData<string> ApplyCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors.Value["apply"]!.AsArray()) data.Add(c!["name"]!.GetValue<string>());
        return data;
    }

    [Fact]
    public void Session_codes_normalize_like_the_vectors()
    {
        foreach (var c in Vectors.Value["codes"]!["normalize"]!.AsArray())
            Assert.Equal(c!["expect"]?.GetValue<string>(), RelayApi.NormalizeCode(c["input"]!.GetValue<string>()));
    }

    [Fact]
    public void Status_reports_read_like_the_relay_passes_them_on()
    {
        foreach (var c in Vectors.Value["status"]!.AsArray())
        {
            var parsed = StatusReport.Parse(c!["input"]!.AsObject())!;
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(c["expect"], parsed.ToJson()), c["name"]!.GetValue<string>());
        }
    }

    [Theory]
    [MemberData(nameof(PermissionCases))]
    public void Relay_permission_rules_match_the_vectors(string name)
    {
        var p = Vectors.Value["permissions"]!;
        var room = p["room"]!;
        var c = p["cases"]!.AsArray().First(x => x!["name"]!.GetValue<string>() == name)!;
        var relay = new FakeRelay(new ManualClock(Fixtures.T0)) { HostId = room["host"]!.GetValue<string>(), Imported = room["imported"]!.GetValue<bool>() };
        foreach (var (id, m) in room["members"]!.AsObject())
            relay.Members.Add(new FakeRelay.Member { Id = id, Name = m!["name"]!.GetValue<string>(), World = m["world"]!.GetValue<string>(), Token = id });
        foreach (var (id, owner) in room["mapOwners"]!.AsObject()) relay.MapOwners[id] = owner!.GetValue<string>();
        foreach (var key in room["manualPlayers"]!.AsArray()) relay.ManualPlayers.Add(key!.GetValue<string>());

        var result = relay.Check(c["actor"]!.GetValue<string>(), c["op"]!.GetValue<string>(), c["args"]!.AsObject());
        Assert.Equal(c["expect"]!.GetValue<string>(), result ?? "ok");
    }

    [Theory]
    [MemberData(nameof(ApplyCases))]
    public void Clients_derive_the_vector_state(string name)
    {
        var v = Vectors.Value["apply"]!.AsArray().First(x => x!["name"]!.GetValue<string>() == name)!;
        var clock = new SyncClock(new ManualClock(Fixtures.T0));
        var engine = new SessionEngine(new SessionData { State = SessionState.Idle }, "test", clock, new DebugLog(clock));
        var me = v["me"]!.GetValue<string>();
        var failed = new List<long>();
        foreach (var e in v["events"]!.AsArray())
        {
            var ev = ProtocolEvent.Parse(e!.AsObject());
            if (!SessionOps.Apply(engine, clock, ev, me).Ok) failed.Add(ev.Seq);
        }

        var x = v["expect"]!;
        var d = engine.Data;
        Assert.Equal(x["host"]!.GetValue<string>(), d.HostMemberId);
        Assert.Equal(x["imported"]!.GetValue<bool>(), d.Imported);
        Assert.Equal(x["state"]!.GetValue<string>(), d.State.ToString());
        Assert.Equal(x["currentEntryId"]?.GetValue<string>(), d.CurrentEntryId?.ToString());
        Assert.Equal(x["destinationRevision"]!.GetValue<int>(), d.DestinationRevision);
        Assert.Equal(x["participants"]!.AsArray().Select(n => n!.GetValue<string>()), d.Participants.Select(p => p.Key + (p.MemberId is null ? "" : "#" + p.MemberId)));
        Assert.Equal(x["localPlayer"]?.GetValue<string>(), d.Participants.SingleOrDefault(p => p.IsLocalPlayer)?.Key);
        Assert.Equal(x["queue"]!.AsArray().Select(n => n!.GetValue<string>()), d.Queue.Select(q => $"{q.Id}:{q.Owner}:{q.Status}"));
        Assert.Equal(x["failed"]!.AsArray().Select(n => n!.GetValue<long>()), failed);
    }
}
