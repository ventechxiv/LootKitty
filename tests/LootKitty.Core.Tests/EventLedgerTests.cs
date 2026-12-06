using LootKitty.Core.Sessions;

namespace LootKitty.Core.Tests;

public class EventLedgerTests
{
    private static SessionEvent Ev(string origin, long seq, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), origin, seq, SessionEventKind.MapStatusChanged, "a", Fixtures.T0, "");

    [Fact]
    public void DuplicateEventIdIsRejected()
    {
        var ledger = new EventLedger();
        var e = Ev("relay", 1);
        Assert.Equal(EventAcceptance.Accepted, ledger.TryAccept(e));
        Assert.Equal(EventAcceptance.Duplicate, ledger.TryAccept(e));
    }

    [Fact]
    public void OlderSequenceFromSameOriginIsStale()
    {
        var ledger = new EventLedger();
        Assert.Equal(EventAcceptance.Accepted, ledger.TryAccept(Ev("relay", 5)));
        Assert.Equal(EventAcceptance.Stale, ledger.TryAccept(Ev("relay", 4)));
        Assert.Equal(EventAcceptance.Stale, ledger.TryAccept(Ev("relay", 5)));
        Assert.Equal(EventAcceptance.Accepted, ledger.TryAccept(Ev("relay", 6)));
    }

    [Fact]
    public void OriginsAreIndependent()
    {
        var ledger = new EventLedger();
        Assert.Equal(EventAcceptance.Accepted, ledger.TryAccept(Ev("a", 10)));
        Assert.Equal(EventAcceptance.Accepted, ledger.TryAccept(Ev("b", 1)));
    }

    [Fact]
    public void CapacityBoundsMemoryButSequenceStillBlocksReplays()
    {
        var ledger = new EventLedger(capacity: 2);
        var first = Ev("r", 1);
        ledger.TryAccept(first);
        ledger.TryAccept(Ev("r", 2));
        ledger.TryAccept(Ev("r", 3));
        // The id has been forgotten, but its sequence is old, so it still cannot be counted twice.
        Assert.Equal(EventAcceptance.Stale, ledger.TryAccept(first));
    }

    [Fact]
    public void RestoredSessionTreatsReplayedEventsAsAlreadySeen()
    {
        var (engine, clock) = Fixtures.NewSession(origin: "client-1");
        engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", null, "me");
        var replay = engine.Data.Events[^1];

        var reloaded = new SessionEngine(engine.Data, "client-1", clock, new Diagnostics.DebugLog(clock));
        Assert.Equal(EventAcceptance.Duplicate, reloaded.AcceptRemote(replay));
    }

    [Fact]
    public void RemoteEventsAreStoredOnceUnderDuplication()
    {
        var (engine, _) = Fixtures.NewSession();
        var before = engine.Data.Events.Count;
        var e = Ev("relay", 1);
        for (var i = 0; i < 5; i++) engine.AcceptRemote(e);
        Assert.Equal(before + 1, engine.Data.Events.Count);
    }
}
