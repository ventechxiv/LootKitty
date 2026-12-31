using System.Text.Json;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Sessions;
using LootKitty.Core.Sync;

namespace LootKitty.Core.Tests;

/// <summary>A simulated player with LootKitty, connected to a <see cref="FakeRelay"/>.</summary>
internal sealed class SimClient
{
    public SimClient(string name, string world, ManualClock clock, SessionSnapshot? import = null, SessionData? restored = null)
    {
        Name = name;
        World = world;
        Session = new SyncSession(restored ?? SyncSession.NewData("http://relay.test", "K7QX2MPA"), name, world, clock, new DebugLog(clock), import);
        Session.Notice += n => Notices.Add(n);
        Actions = new SyncedSessionActions(Session);
    }

    public string Name { get; }
    public string World { get; }
    public SyncSession Session { get; }
    public SyncedSessionActions Actions { get; }
    public FakeLink? Link { get; private set; }
    public List<string> Notices { get; } = [];
    /// <summary>Simulates a slow uplink: frames wait in <see cref="Held"/> until <see cref="ReleaseHeld"/>.</summary>
    public bool HoldOutgoing { get; set; }
    public List<string> Held { get; } = [];

    public void Connect(FakeRelay relay) => Link = relay.Connect(this);
    public void Disconnect() => Link?.Close();

    public void ReleaseHeld()
    {
        HoldOutgoing = false;
        var frames = Held.ToList();
        Held.Clear();
        foreach (var f in frames) Link?.ToRelay(f);
    }

    /// <summary>
    /// Delivers waiting frames. With <paramref name="chaos"/>: frames after the welcome are reordered and some duplicated
    /// (more hostile than a real WebSocket, which keeps order).
    /// </summary>
    public bool Deliver(Random? chaos)
    {
        if (Link is not { Open: true } link || link.Inbox.Count == 0) return false;
        var frames = link.Inbox.ToList();
        link.Inbox.Clear();
        if (chaos is not null)
        {
            var welcome = frames.FindIndex(f => f.Contains("\"type\":\"welcome\"", StringComparison.Ordinal));
            var start = welcome + 1;
            for (var i = frames.Count - 1; i > start; i--)
            {
                var j = chaos.Next(start, i + 1);
                (frames[i], frames[j]) = (frames[j], frames[i]);
            }
            for (var i = start; i < frames.Count; i++)
                if (chaos.NextDouble() < 0.2) frames.Insert(chaos.Next(i, frames.Count + 1), frames[i]);
        }
        foreach (var f in frames)
        {
            if (!link.Open) break;
            Session.OnMessage(f);
        }
        return true;
    }

    /// <summary>The shared part of the session, for comparing clients.</summary>
    public string Fingerprint() => SyncFingerprint.Of(Session.Data);
}

internal static class SyncFingerprint
{
    public static string Of(SessionData d) => JsonSerializer.Serialize(new
    {
        d.SessionId, d.Name, d.StartedUtc, d.State, d.Mode, d.CurrentEntryId, d.DestinationRevision, d.HostMemberId, d.Imported, d.EndedUtc,
        Participants = d.Participants.Select(p => new { p.Key, p.MemberId, p.HasPlugin, p.JoinedUtc }),
        d.LostKittyIncidents,
        d.Decisions,
        d.Loot,
        d.Expenses,
        Queue = d.Queue.Select(e => new { e.Id, e.Owner, e.RankId, e.MapType, e.Location, e.Status, e.Portal, e.AddedUtc, e.StartedUtc, e.CompletedUtc }),
    }, ProtocolJson.Options);
}

internal sealed class SimNetwork
{
    public SimNetwork(int seed = 0, bool chaos = false)
    {
        Clock = new ManualClock(Fixtures.T0);
        Relay = new FakeRelay(Clock);
        Chaos = chaos ? new Random(seed) : null;
    }

    public ManualClock Clock { get; }
    public FakeRelay Relay { get; }
    public Random? Chaos { get; }
    public List<SimClient> Clients { get; } = [];

    public SimClient Join(string name, string world = "Lamia", SessionSnapshot? import = null)
    {
        var c = new SimClient(name, world, Clock, import);
        Clients.Add(c);
        c.Connect(Relay);
        Settle();
        return c;
    }

    /// <summary>Delivers until nothing is in flight.</summary>
    public void Settle()
    {
        for (var round = 0; round < 1000; round++)
        {
            var any = false;
            foreach (var c in Clients.ToList()) any |= c.Deliver(Chaos);
            if (!any) return;
        }
        throw new InvalidOperationException("Network did not settle");
    }

    public void Tick(TimeSpan t)
    {
        Clock.Advance(t);
        Relay.Tick();
        foreach (var c in Clients) c.Session.Tick();
        Settle();
    }
}
