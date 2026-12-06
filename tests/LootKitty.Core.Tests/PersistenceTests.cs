using System.Text.Json.Nodes;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;

namespace LootKitty.Core.Tests;

public class PersistenceTests
{
    [Fact]
    public void SessionRoundTripsThroughCurrentFile()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (engine, clock) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "Br'aaxskin Map", Fixtures.Heritage(), "me");
        engine.Advance("me");
        repo.SaveCurrent(engine.Data);

        var loaded = repo.LoadCurrent();
        Assert.Equal(LoadStatus.Loaded, loaded.Status);
        var d = loaded.Value!;
        Assert.Equal(engine.Data.SessionId, d.SessionId);
        Assert.Equal(SessionState.Traveling, d.State);
        Assert.Equal(a.Id, d.CurrentEntryId);
        Assert.Equal(LocationConfidence.Manual, d.Queue[0].Location!.Confidence);
        Assert.Equal(engine.Data.DestinationRevision, d.DestinationRevision);
        Assert.Equal(engine.Data.Transitions.Count, d.Transitions.Count);

        // Continues numbering after a reload instead of reusing sequence numbers.
        var resumed = new SessionEngine(d, "test", clock, new DebugLog(clock));
        var lastSeq = d.LastLocalSequence;
        resumed.AddMap("Zoey", 28, "m", null, "me");
        Assert.True(resumed.Data.Events[^1].Sequence > lastSeq);
    }

    [Fact]
    public void MissingFileMeansNoSession()
    {
        using var dir = new TempDir();
        var r = new SessionRepository(dir.Path).LoadCurrent();
        Assert.Equal(LoadStatus.Missing, r.Status);
        Assert.Null(r.Value);
    }

    [Fact]
    public void CorruptFileIsMovedAsideNotDeleted()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "current-session.json"), "{ not json");
        var r = new SessionRepository(dir.Path).LoadCurrent();
        Assert.Equal(LoadStatus.Corrupt, r.Status);
        Assert.Single(Directory.GetFiles(dir.Path, "current-session.json.corrupt-*"));
    }

    [Fact]
    public void NewerSchemaIsLeftUntouched()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, """{ "SchemaVersion": 99, "PlayfulMessages": false }""");
        var r = new SettingsStore(path).Load();
        Assert.Equal(LoadStatus.TooNew, r.Status);
        Assert.True(r.Value.PlayfulMessages); // defaults
        Assert.Contains("99", File.ReadAllText(path));
    }

    [Fact]
    public void MigrationsRunInOrder()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "doc.json");
        File.WriteAllText(path, """{ "SchemaVersion": 1, "Old": "x" }""");
        var migrations = new Dictionary<int, JsonFileStore.Migration>
        {
            [1] = d => { d["Mid"] = d["Old"]!.GetValue<string>() + "1"; d.Remove("Old"); },
            [2] = d => { d["New"] = d["Mid"]!.GetValue<string>() + "2"; d.Remove("Mid"); },
        };
        var r = JsonFileStore.Load(path, 3, migrations, () => new JsonObject());
        Assert.Equal(LoadStatus.Migrated, r.Status);
        Assert.Equal("x12", r.Value["New"]!.GetValue<string>());
    }

    [Fact]
    public void SettingsDefaultToPrivate()
    {
        var s = new LootKittySettings();
        Assert.False(s.MultiplayerConsent);
        Assert.False(s.SharePosition);
    }

    [Fact]
    public void ArchiveMovesSessionIntoHistory()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (engine, clock) = Fixtures.NewSession();
        var a = engine.AddMap("Nyxxie", 28, "m", Fixtures.Heritage(), "me");
        engine.Advance("me");
        engine.SetMapStatus(a.Id, MapStatus.PortalOpened, "me");
        engine.SetMapStatus(a.Id, MapStatus.Completed, "me");
        clock.Advance(TimeSpan.FromMinutes(90));
        engine.End("me");
        repo.SaveCurrent(engine.Data);
        repo.Archive(engine.Data);

        Assert.Equal(LoadStatus.Missing, repo.LoadCurrent().Status);
        var h = Assert.Single(repo.ListHistory(clock));
        Assert.Equal(1, h.MapsCompleted);
        Assert.Equal(1, h.PortalsOpened);
        Assert.Equal(TimeSpan.FromMinutes(90), h.Duration);
        Assert.NotNull(repo.LoadHistory(h.FilePath));
    }
}
