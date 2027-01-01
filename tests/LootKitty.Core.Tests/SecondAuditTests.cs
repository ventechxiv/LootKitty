using LootKitty.Core.Diagnostics;
using LootKitty.Core.Dungeon;
using LootKitty.Core.Economy;
using LootKitty.Core.LostKitty;
using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

/// <summary>Fixes from the repeated audit of 2027-01-01 (docs/AUDIT.md, A17 and up).</summary>
public class SecondAuditTests
{
    private const string Host = "Nyxxie@Lamia";

    private static LootRecord Loot(string key) => new()
    {
        Id = Guid.NewGuid(), PlayerKey = key, ItemId = 40000, ItemName = "Gemdraught", Quantity = 1, Trade = ItemTrade.Marketable, Source = EconomySource.Detected,
    };

    private static (SimNetwork Net, SimClient Host, SimClient Zoey) Party()
    {
        var net = new SimNetwork();
        var (engine, _) = Fixtures.NewSession();
        var host = net.Join("Nyxxie", import: SessionSnapshot.From(engine.Data));
        return (net, host, net.Join("Zoey"));
    }

    /// <summary>The same PC after a plugin reload: everything goes through the saved file.</summary>
    private static SimClient Reload(SimNetwork net, SimClient c)
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        repo.SaveCurrent(c.Session.Data);
        c.Disconnect();
        net.Clients.Remove(c);
        var again = new SimClient(c.Name, c.World, net.Clock, restored: repo.LoadCurrent().Value);
        net.Clients.Add(again);
        return again;
    }

    // ---- Map ids ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_map_can_be_added_again_after_removing_it()
    {
        var (net, host, zoey) = Party();
        for (var i = 0; i < 3; i++)
        {
            var id = MapAutoFill.MapId(zoey.Session.Data, "Zoey", 28);
            Assert.Equal(id, MapAutoFill.MapId(zoey.Session.Data, "Zoey", 28));
            zoey.Actions.AddMap(id, "Zoey", 28, "Br'aaxskin", null);
            net.Settle();
            Assert.Equal(id, Assert.Single(host.Session.Data.Queue).Id);
            zoey.Actions.RemoveMap(id);
            net.Settle();
            Assert.Empty(host.Session.Data.Queue);
        }
        Assert.Empty(zoey.Notices);
    }

    [Fact]
    public void A_removed_map_id_is_still_known_after_a_reload_and_a_full_rebuild()
    {
        var (net, _, zoey) = Party();
        var id = MapAutoFill.MapId(zoey.Session.Data, "Zoey", 28);
        zoey.Actions.AddMap(id, "Zoey", 28, "Br'aaxskin", null);
        zoey.Actions.RemoveMap(id);
        net.Settle();
        zoey = Reload(net, zoey);
        Assert.NotEqual(id, MapAutoFill.MapId(zoey.Session.Data, "Zoey", 28));
        zoey.Session.Info.LastSeq = 0; // the relay then sends everything
        zoey.Connect(net.Relay);
        net.Settle();
        Assert.NotEqual(id, MapAutoFill.MapId(zoey.Session.Data, "Zoey", 28));
    }

    [Fact]
    public void A_second_unfinished_map_of_the_same_type_gets_its_own_id()
    {
        var (engine, _) = Fixtures.NewSession();
        var first = MapAutoFill.MapId(engine.Data, "Nyxxie", 28);
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), Host, first);
        Assert.NotEqual(first, MapAutoFill.MapId(engine.Data, "Nyxxie", 28));
    }

    // ---- Saving ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Loot_kept_on_this_pc_asks_to_be_saved_also_after_a_rebuild()
    {
        var (net, host, _) = Party();
        host.Session.Info.LastSeq = 0;
        host.Disconnect();
        host.Connect(net.Relay);
        net.Settle();
        var saves = 0;
        host.Session.Changed += () => saves++;
        host.Actions.RecordLoot(Loot(Host), share: false);
        Assert.Single(host.Session.Data.PrivateLoot);
        Assert.True(saves > 0);
    }

    [Fact]
    public void Changes_made_offline_survive_a_reload_and_arrive_once()
    {
        var (net, host, zoey) = Party();
        zoey.Disconnect();
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        zoey = Reload(net, zoey);
        Assert.Equal(2, zoey.Session.PendingCount);
        zoey.Connect(net.Relay);
        net.Settle();
        Assert.Equal(0, zoey.Session.PendingCount);
        Assert.Empty(zoey.Session.Info.Pending);
        Assert.Equal(2, host.Session.Data.Loot.Count);
        Assert.Equal(host.Fingerprint(), zoey.Fingerprint());
    }

    [Fact]
    public void A_session_not_yet_shared_survives_a_reload()
    {
        var net = new SimNetwork();
        var (engine, _) = Fixtures.NewSession();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), Host);
        var host = new SimClient("Nyxxie", "Lamia", net.Clock, SessionSnapshot.From(engine.Data));
        net.Clients.Add(host);
        Assert.True(host.Session.HasUnsharedSession);
        host = Reload(net, host);
        Assert.True(host.Session.HasUnsharedSession);
        host.Connect(net.Relay);
        net.Settle();
        Assert.Single(host.Session.Data.Queue);
        Assert.False(host.Session.HasUnsharedSession);
    }

    [Fact]
    public void Archiving_late_leaves_the_session_running_now_alone()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (old, _) = Fixtures.NewSession();
        var (running, _) = Fixtures.NewSession();
        repo.SaveCurrent(running.Data);
        repo.Archive(old.Data);
        Assert.Equal(running.Data.SessionId, repo.LoadCurrent().Value?.SessionId);
        repo.Archive(running.Data);
        Assert.Null(repo.LoadCurrent().Value);
    }

    [Fact]
    public void A_file_held_by_another_program_is_kept_not_replaced_by_defaults()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        new SettingsStore(path).Save(new LootKittySettings { VoteSeconds = 77 });
        var store = new SettingsStore(path);
        LoadResult<LootKittySettings> r;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) r = store.Load();
        Assert.Equal(LoadStatus.Busy, r.Status);
        store.Save(r.Value);
        var kept = Assert.Single(Directory.GetFiles(dir.Path, "*.unread-*"));
        Assert.Contains("77", File.ReadAllText(kept));
    }

    [Theory]
    [InlineData("\"one\"")]
    [InlineData("{}")]
    [InlineData("[1]")]
    public void A_schema_version_that_is_no_number_is_a_corrupt_file(string version)
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, $"{{\"SchemaVersion\": {version}}}");
        Assert.Equal(LoadStatus.Corrupt, new SettingsStore(path).Load().Status);
    }

    [Fact]
    public void Coming_back_to_a_session_keeps_the_loot_of_the_first_visit()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (net, host, zoey) = Party();
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: false);
        zoey.Actions.End();
        net.Settle();
        repo.Archive(zoey.Session.Data);
        var again = net.Join("Zoey");
        again.Actions.RecordLoot(Loot("Zoey@Lamia"), share: false);
        repo.Archive(again.Session.Data);
        repo.Archive(again.Session.Data); // a retry adds nothing twice
        var saved = repo.LoadHistory(Assert.Single(repo.ListHistory(net.Clock)).FilePath)!;
        Assert.Equal(2, saved.PrivateLoot.Count);
    }

    [Fact]
    public void Doors_and_old_maps_from_before_sharing_come_back_in_history()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (engine, clock) = Fixtures.NewSession();
        for (var i = 0; i < 300; i++)
        {
            var id = Guid.NewGuid();
            engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), Host, id);
            engine.SetMapStatus(id, MapStatus.Completed, Host);
        }
        engine.RecordLostKittyIncident(Host, "Nyxxie", IncidentKind.WrongZone, 1, 200, Host);
        var net = new SimNetwork();
        var import = SessionSnapshot.From(engine.Data);
        engine.End(Host);
        repo.Archive(engine.Data);

        var host = net.Join("Nyxxie", import: import);
        Assert.True(host.Session.Data.Imported);
        Assert.InRange(host.Session.Data.Queue.Count, 50, 299);
        Assert.InRange(net.Relay.Log.Max(e => e.ToJsonString().Length), 1, 64 * 1024);
        Assert.Contains(host.Notices, n => n.Contains("history"));
        repo.Archive(host.Session.Data);
        var saved = repo.LoadHistory(Assert.Single(repo.ListHistory(clock)).FilePath)!;
        Assert.Equal(300, saved.Queue.Count);
        Assert.Single(saved.LostKittyIncidents);
    }

    [Fact]
    public void Loot_that_never_reached_the_relay_is_kept_when_the_session_is_over()
    {
        var (_, _, zoey) = Party();
        zoey.Disconnect();
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        zoey.Session.KeepUnsentRecords();
        Assert.Single(zoey.Session.Engine.AllLoot);
        Assert.Equal(0, zoey.Session.PendingCount);
    }

    [Fact]
    public void Turning_loot_sharing_off_keeps_back_what_was_not_sent()
    {
        var (net, host, zoey) = Party();
        zoey.Disconnect();
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        zoey.Actions.SetMapStatus(Guid.NewGuid(), MapStatus.Completed);
        zoey.Session.KeepUnsentPrivate();
        Assert.Single(zoey.Session.Data.PrivateLoot);
        zoey.Connect(net.Relay);
        net.Settle();
        Assert.Empty(host.Session.Data.Loot);
        Assert.Single(zoey.Session.Data.PrivateLoot);
    }

    [Fact]
    public void A_correction_made_while_loot_is_being_shared_arrives_too()
    {
        var (net, host, zoey) = Party();
        var loot = Loot("Zoey@Lamia");
        zoey.Actions.RecordLoot(loot, share: false);
        zoey.Actions.PublishOnePrivate(); // on its way
        zoey.Actions.CorrectLoot(loot.Id, 7, null, false, null);
        net.Settle();
        Assert.Equal(7, Assert.Single(host.Session.Data.Loot).Quantity);
        Assert.Equal(host.Fingerprint(), zoey.Fingerprint());
        Assert.Empty(zoey.Session.Data.PrivateLoot);
    }

    [Fact]
    public void Another_characters_set_aside_copy_survives_and_is_merged_later()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (net, host, zoey) = Party();
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: false);
        repo.Park(zoey.Session.Data, "Zoey@Lamia");
        zoey.Disconnect();
        host.Actions.RecordLoot(Loot("Nyxxie@Lamia"), share: true);
        net.Settle();
        host.Actions.End();
        net.Settle();
        repo.Archive(host.Session.Data);

        var older = repo.TakeParked("Zoey@Lamia")!; // comes back after the session is over
        older.EndedUtc = net.Clock.GetUtcNow().AddDays(1);
        repo.Archive(older);
        var saved = repo.LoadHistory(Assert.Single(repo.ListHistory(net.Clock)).FilePath)!;
        Assert.Single(saved.Loot);
        Assert.Single(saved.PrivateLoot);
        Assert.Equal(host.Session.Data.EndedUtc, saved.EndedUtc); // the copy that saw the end counts
    }

    [Fact]
    public void Archiving_an_earlier_part_leaves_the_running_session_alone()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var (_, host, _) = Party();
        repo.SaveCurrent(host.Session.Data);
        repo.Archive(host.Session.Data, keepCurrent: true);
        Assert.NotNull(repo.LoadCurrent().Value);
        Assert.Equal(0, repo.DeleteHistory(host.Session.Data.SessionId, null));
        Assert.Equal(1, repo.DeleteHistory());
    }

    [Fact]
    public void Loot_the_host_enters_for_someone_else_is_sent_with_sharing_off()
    {
        var (net, host, zoey) = Party();
        host.Disconnect();
        host.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        host.Session.KeepUnsentPrivate();
        Assert.Equal(1, host.Session.PendingCount);
        host.Connect(net.Relay);
        net.Settle();
        Assert.Single(zoey.Session.Data.Loot);
    }

    [Fact]
    public void Loot_still_waiting_when_the_player_leaves_stays_in_their_history()
    {
        var (net, _, zoey) = Party();
        zoey.Actions.End(); // the leave goes first
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        net.Settle();
        Assert.Equal(SyncStatus.Closed, zoey.Session.Status);
        zoey.Session.KeepUnsentRecords();
        Assert.Single(zoey.Session.Engine.AllLoot);
    }

    [Fact]
    public void An_event_that_waited_for_a_loading_screen_does_not_shift_the_clock()
    {
        var (net, _, zoey) = Party();
        var e = net.Relay.Log[^1].DeepClone().AsObject();
        e["seq"] = zoey.Session.Info.LastSeq + 1;
        e["commandId"] = null;
        e["utc"] = net.Clock.GetUtcNow().ToString("O");
        net.Clock.Advance(TimeSpan.FromSeconds(8));
        zoey.Session.OnMessage(e.ToJsonString(), TimeSpan.FromSeconds(8));
        Assert.Equal(net.Clock.GetUtcNow(), zoey.Session.ServerNow);
    }

    [Fact]
    public void Refused_loot_stays_on_this_PC_and_is_not_sent_again()
    {
        var (_, _, zoey) = Party();
        zoey.Session.Outgoing = _ => { }; // answered by hand
        zoey.Actions.RecordLoot(Loot("Zoey@Lamia"), share: true);
        var id = Assert.Single(zoey.Session.Info.Pending).CommandId;
        zoey.Session.OnMessage($$"""{"type":"error","code":"quota","message":"full","commandId":"{{id}}"}""");
        Assert.Single(zoey.Session.Data.PrivateLoot);
        Assert.False(zoey.Actions.PublishOnePrivate());
        Assert.Equal(0, zoey.Session.PendingCount);
    }

    [Fact]
    public void Sharing_off_and_on_again_sends_the_loot_with_its_correction()
    {
        var (net, host, zoey) = Party();
        zoey.Disconnect();
        var loot = Loot("Zoey@Lamia");
        zoey.Actions.RecordLoot(loot, share: true);
        zoey.Session.KeepUnsentPrivate();
        zoey.Actions.CorrectLoot(loot.Id, 3, null, false, null);
        zoey.Connect(net.Relay);
        net.Settle();
        Assert.True(zoey.Actions.PublishOnePrivate());
        net.Settle();
        Assert.Equal(3, Assert.Single(host.Session.Data.Loot).Quantity);
        Assert.Empty(zoey.Session.Data.PrivateLoot);
    }

    [Fact]
    public void A_correction_wins_when_the_first_version_had_arrived_after_all()
    {
        var (net, host, zoey) = Party();
        var loot = Loot("Zoey@Lamia");
        zoey.Actions.RecordLoot(loot, share: true);
        zoey.Disconnect();
        net.Settle(); // the relay may have it; if so the answer is lost
        zoey.Session.KeepUnsentPrivate();
        zoey.Actions.CorrectLoot(loot.Id, 5, null, false, null);
        zoey.Connect(net.Relay);
        net.Settle();
        zoey.Actions.PublishOnePrivate();
        net.Settle();
        Assert.Equal(5, Assert.Single(host.Session.Data.Loot).Quantity);
        Assert.Equal(host.Fingerprint(), zoey.Fingerprint());
    }

    [Fact]
    public void A_session_shared_again_under_a_new_code_keeps_its_newer_part()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        SessionData Part(string code, long seq, MapStatus status, int endedMinute, Guid map) => new()
        {
            SessionId = Guid.Parse("5e551011-0000-4000-8000-000000000009"), StartedUtc = Fixtures.T0, EndedUtc = Fixtures.T0.AddMinutes(endedMinute),
            State = SessionState.SessionCompleted, Queue = [new QueueEntry { Id = map, Status = status }],
            Sync = new SyncInfo { RelayUrl = "r", Code = code, LastSeq = seq },
        };
        var m = Guid.NewGuid();
        repo.Archive(Part("X", 200, MapStatus.Waiting, 30, m));
        var path = repo.Archive(Part("Y", 50, MapStatus.Completed, 90, m));
        var saved = repo.LoadHistory(path)!;
        Assert.Equal(MapStatus.Completed, Assert.Single(saved.Queue).Status);
        Assert.Equal(Fixtures.T0.AddMinutes(90), saved.EndedUtc);
    }

    [Fact]
    public void A_session_found_gone_the_next_day_ended_when_it_last_did_something()
    {
        var (net, _, zoey) = Party();
        var last = net.Clock.GetUtcNow();
        zoey.Disconnect();
        net.Clock.Advance(TimeSpan.FromHours(20));
        zoey.Session.OnConnected();
        zoey.Session.OnMessage("""{"type":"error","code":"not_found","message":"gone","commandId":null}""");
        zoey.Session.EndCopy("Zoey@Lamia");
        Assert.InRange(zoey.Session.Data.EndedUtc!.Value, last.AddMinutes(-5), last);
    }

    [Fact]
    public void The_best_drop_board_has_everyone_not_just_the_ten_best_drops()
    {
        var (engine, clock) = Fixtures.NewSession();
        engine.AddParticipant("Zoey", "Lamia", false, Host);
        LootRecord Sold(string who, long gil) => new() { Id = Guid.NewGuid(), PlayerKey = who, ItemId = 5, ItemName = "Thing", Quantity = 1, SoldFor = gil, Trade = ItemTrade.Marketable };
        for (var i = 0; i < 12; i++) Assert.True(engine.AddLoot(Sold(Host, 1000 + i), Host).Ok);
        Assert.True(engine.AddLoot(Sold("Zoey@Lamia", 10), Host).Ok);
        var rows = Leaderboards.Build([engine.Data], BoardCategory.BestDrop, new BoardFilter(), (_, _) => null, new HashSet<string>(), clock.GetUtcNow());
        Assert.Equal(2, rows.Count);
        Assert.Equal(1011, rows[0].Value);
    }

    [Fact]
    public void A_portal_marked_by_mistake_can_be_taken_back()
    {
        var (engine, _) = Fixtures.NewSession();
        var id = Guid.NewGuid();
        engine.AddMap("Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(), Host, id);
        PortalOutcome Portal() => engine.Data.Queue.Single().Portal;
        engine.SetMapStatus(id, MapStatus.PortalOpened, Host);
        engine.SetMapStatus(id, MapStatus.InsideDungeon, Host);
        Assert.Equal(PortalOutcome.PortalOpened, Portal());
        engine.SetMapStatus(id, MapStatus.Traveling, Host);
        Assert.Equal(PortalOutcome.Unknown, Portal());
        engine.SetMapStatus(id, MapStatus.Completed, Host);
        Assert.Equal(PortalOutcome.Unknown, Portal());
    }

    [Fact]
    public void A_refused_command_while_joining_does_not_close_the_session()
    {
        var (_, _, zoey) = Party();
        zoey.Disconnect();
        zoey.Session.OnConnected();
        zoey.Session.OnMessage("""{"type":"error","code":"invalid","message":"Say hello first","commandId":"x"}""");
        Assert.Equal(SyncStatus.Joining, zoey.Session.Status);
    }

    [Theory]
    [InlineData(false, MapStatus.Completed)]
    [InlineData(true, MapStatus.Waiting)]
    public void A_map_set_back_by_hand_stays_unfinished_in_history(bool setBack, MapStatus expected)
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var map = Guid.NewGuid();
        SessionData Part(MapStatus status, int ended, bool completedOnce) => new()
        {
            SessionId = Guid.Parse("5e551011-0000-4000-8000-000000000009"), StartedUtc = Fixtures.T0, EndedUtc = Fixtures.T0.AddMinutes(ended),
            State = SessionState.SessionCompleted,
            Queue = [new QueueEntry { Id = map, Status = status, CompletedUtc = completedOnce ? Fixtures.T0 : null }],
        };
        repo.Archive(Part(MapStatus.Completed, 30, true));
        var path = repo.Archive(Part(MapStatus.Waiting, 90, setBack));
        Assert.Equal(expected, Assert.Single(repo.LoadHistory(path)!.Queue).Status);
    }

    [Fact]
    public void Leaving_the_rankings_for_one_night_leaves_the_other_nights_alone()
    {
        SessionData Night(params string[] unranked) => new()
        {
            SessionId = Guid.NewGuid(), StartedUtc = Fixtures.T0, Participants = [new Participant { Name = "Nyxxie", World = "Lamia" }],
            Loot = [new LootRecord { Id = Guid.NewGuid(), PlayerKey = Host, Trade = ItemTrade.Gil, Quantity = 100 }], UnrankedKeys = [.. unranked],
        };
        var rows = Leaderboards.Build([Night(), Night(Host)], BoardCategory.DirectGil, new BoardFilter(), (_, _) => null, new HashSet<string>(), Fixtures.T0);
        Assert.Equal(100, Assert.Single(rows).Value);
    }

    [Fact]
    public void Joining_two_parts_keeps_different_maps_apart_and_removed_players_out()
    {
        using var dir = new TempDir();
        var repo = new SessionRepository(dir.Path);
        var map = Guid.NewGuid();
        Participant Player(string name, string world, string? member = null) => new() { Name = name, World = world, MemberId = member };
        SessionData Part(int addedMinute, int endMinute, Participant[] players, string[] unranked) => new()
        {
            SessionId = Guid.Parse("5e551011-0000-4000-8000-000000000009"), StartedUtc = Fixtures.T0, EndedUtc = Fixtures.T0.AddMinutes(endMinute),
            State = SessionState.SessionCompleted, Participants = [.. players], UnrankedKeys = [.. unranked],
            Queue = [new QueueEntry { Id = map, Owner = "Bob", Status = MapStatus.Completed, AddedUtc = Fixtures.T0.AddMinutes(addedMinute), CompletedUtc = Fixtures.T0.AddMinutes(addedMinute + 5) }],
            PrivateLoot = [new LootRecord { Id = Guid.NewGuid(), PlayerKey = "Bob@Siren", MapId = map, Quantity = 1 }],
        };
        repo.Archive(Part(0, 10, [Player("Bob", ""), Player("Nyxxie", "Lamia", "m1")], [Host]));
        var second = Part(20, 40, [Player("Bob", "Siren", "m2"), Player("Nyxxie", "Lamia", "m1")], []);
        repo.Archive(second);
        var saved = repo.LoadHistory(repo.Archive(second))!; // tried again: nothing twice
        Assert.Equal(2, saved.Queue.Count);
        Assert.Equal(2, saved.PrivateLoot.Select(r => r.MapId).Distinct().Count());
        Assert.All(saved.PrivateLoot, r => Assert.Contains(saved.Queue, m => m.Id == r.MapId));
        Assert.DoesNotContain(saved.Everyone(), p => p.World == "");
        Assert.Empty(saved.UnrankedKeys);
    }

    [Fact]
    public void The_inventory_arriving_at_login_is_not_loot()
    {
        var t = Fixtures.T0;
        var login = new LoginSettle();
        login.Update(t, "", false);
        Assert.False(login.Settled);
        login.Update(t.AddSeconds(5), Host, false); // loading
        login.Update(t.AddSeconds(30), Host, true);
        Assert.False(login.Settled);
        login.Update(t.AddSeconds(39), Host, true);
        Assert.False(login.Settled);
        login.Update(t.AddSeconds(40), Host, true);
        Assert.True(login.Settled);
        login.Update(t.AddSeconds(50), Host, false); // zone change
        Assert.True(login.Settled);
        login.Update(t.AddSeconds(60), "Zoey@Lamia", true); // another character
        Assert.False(login.Settled);
        login.Update(t.AddSeconds(70), "Zoey@Lamia", true);
        Assert.True(login.Settled);
        login.Update(t.AddSeconds(71), "", false);
        Assert.False(login.Settled);
    }

    [Fact]
    public void A_second_map_of_the_same_type_is_queued_before_the_first_is_marked_done()
    {
        var (engine, _) = Fixtures.NewSession();
        var actions = new LocalSessionActions(engine, () => Host);
        var rank = new TreasureRank(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);
        TreasureLocation Spot(int i) => Fixtures.Heritage(i, i) with { SpotIndex = i, Confidence = LocationConfidence.Confirmed };
        var held = new HeldMap();
        AutoFillAction Tick(bool holding, TreasureLocation? at)
        {
            held.See(engine.Data, holding ? rank : null);
            if (!holding) return AutoFillAction.None;
            var r = MapAutoFill.OnMapHeld(engine.Data, actions, "Nyxxie", rank, at, held.AllowAdd(at), held.Used);
            held.Done(rank, r);
            return r.Action;
        }
        Assert.Equal(AutoFillAction.Added, Tick(true, null));
        Assert.Equal(AutoFillAction.LocationSet, Tick(true, Spot(1)));
        Tick(false, null); // dug up
        Assert.Equal(AutoFillAction.Added, Tick(true, null)); // the next one, not opened yet
        Assert.Equal(AutoFillAction.None, Tick(true, null));
        Assert.Equal(AutoFillAction.LocationSet, Tick(true, Spot(2)));
        Assert.Equal(1, engine.Data.Queue[0].Location!.SpotIndex); // the one already dug keeps its spot
        Assert.Equal(AutoFillAction.None, Tick(true, Spot(2)));
        Assert.Equal(2, engine.Data.Queue.Count);
        // Taken out by the player: it doesn't come back.
        actions.RemoveMap(engine.Data.Queue[1].Id);
        Assert.Equal(AutoFillAction.None, Tick(true, Spot(2)));
        Assert.Equal(AutoFillAction.None, Tick(true, null));

        // Sharing makes a new session object with the same maps: the one dug up stays known as dug up.
        var shared = new SessionData { SessionId = engine.Data.SessionId, State = SessionState.Preparing };
        shared.Queue.AddRange(engine.Data.Queue);
        Tick(false, null);
        held.See(shared, null);
        Assert.Contains(engine.Data.Queue[0].Id, held.Used);
        held.See(new SessionData(), null);
        Assert.Empty(held.Used);

        // After a plugin reload nobody knows the queued one was dug: the new one shows once it is opened.
        held = new HeldMap();
        Assert.Equal(AutoFillAction.None, Tick(true, null));
        Assert.Equal(AutoFillAction.Added, Tick(true, Spot(3)));
    }

    [Fact]
    public void Random_order_goes_to_the_map_it_announced()
    {
        for (var run = 0; run < 20; run++)
        {
            var (engine, _) = Fixtures.NewSession();
            engine.SetMode(QueueMode.RandomOrder, Host);
            var actions = new LocalSessionActions(engine, () => Host);
            for (var i = 0; i < 6; i++) actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(i, i));
            for (var i = 0; i < 6; i++)
            {
                var announced = engine.NextEligible()!.Id;
                actions.Advance(true);
                Assert.Equal(announced, engine.Data.CurrentEntryId);
            }
        }
    }

    [Fact]
    public void Loot_from_a_dungeon_stays_with_its_map_after_the_host_moved_on()
    {
        var t = Fixtures.T0;
        var tracker = new TreasureContextTracker(TimeSpan.FromMinutes(3));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        tracker.Update(t, first, true, false, false);
        Assert.Equal(first, tracker.Update(t.AddMinutes(1), second, true, false, false).MapId);
        Assert.Equal(first, tracker.Update(t.AddMinutes(5), null, true, false, false).MapId);
        Assert.Equal(first, tracker.Update(t.AddMinutes(6), second, false, false, false).MapId); // rolls after leaving
        Assert.Equal(second, tracker.Update(t.AddMinutes(7), second, true, false, false).MapId); // the next dungeon
    }

    [Fact]
    public void An_opened_map_fills_the_current_entry_before_others_of_its_type()
    {
        var (engine, _) = Fixtures.NewSession();
        var actions = new LocalSessionActions(engine, () => Host);
        var rank = new TreasureRank(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);
        actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", null);
        actions.Advance(true);
        var current = engine.Data.CurrentEntryId;
        actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", null);
        actions.MoveMap(engine.Data.Queue[1].Id, 0);
        Assert.NotEqual(current, engine.Data.Queue[0].Id);
        MapAutoFill.OnMapHeld(engine.Data, actions, "Nyxxie", rank, Fixtures.Heritage(1, 1) with { SpotIndex = 1, Confidence = LocationConfidence.Confirmed });
        Assert.NotNull(engine.CurrentEntry!.Location);
        Assert.Null(engine.Data.Queue[0].Location);
    }

    [Fact]
    public void The_last_map_of_the_night_can_be_counted_when_ending()
    {
        var (engine, _) = Fixtures.NewSession();
        var actions = new LocalSessionActions(engine, () => Host);
        actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", null);
        actions.Advance(true);
        Assert.Null(QueueFollowUp.LastMap(engine.Data)); // never set out
        actions.SetLocation(engine.Data.CurrentEntryId!.Value, Fixtures.Heritage(1, 1));
        QueueFollowUp.StartTravel(engine.Data, actions);
        var map = QueueFollowUp.LastMap(engine.Data)!;
        Assert.False(QueueFollowUp.LooksDone(engine.Data, map, false));
        Assert.True(QueueFollowUp.LooksDone(engine.Data, map, true));
        actions.SetMapStatus(map.Id, MapStatus.PortalOpened);
        Assert.True(QueueFollowUp.LooksDone(engine.Data, QueueFollowUp.LastMap(engine.Data)!, false));
        actions.SetMapStatus(map.Id, MapStatus.Completed);
        actions.End();
        Assert.Equal(1, engine.Data.Queue.Count(e => e.Status == MapStatus.Completed));
        Assert.Null(QueueFollowUp.LastMap(engine.Data));
    }

    [Fact]
    public void Leaving_before_the_host_ends_still_counts_the_map_just_played()
    {
        var (net, host, zoey) = Party();
        host.Actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(1, 1));
        host.Actions.Advance();
        net.Settle();
        var id = host.Session.Data.CurrentEntryId!.Value;
        host.Actions.SetMapStatus(id, MapStatus.PortalOpened);
        net.Settle();
        zoey.Session.EndCopy("Zoey@Lamia");
        Assert.Equal(MapStatus.Completed, zoey.Session.Data.Queue.Single().Status);
        Assert.Equal(MapStatus.PortalOpened, host.Session.Data.Queue.Single().Status);
    }

    [Fact]
    public void What_the_host_did_offline_counts_when_the_relay_deleted_the_session()
    {
        var (net, host, _) = Party();
        host.Actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(1, 1));
        net.Settle();
        host.Actions.Advance();
        net.Settle();
        var last = net.Clock.GetUtcNow();
        host.Disconnect();
        net.Clock.Advance(TimeSpan.FromHours(3)); // played on without the relay
        host.Actions.SetMapStatus(host.Session.Data.CurrentEntryId!.Value, MapStatus.Completed);
        host.Actions.End();
        net.Clock.Advance(TimeSpan.FromHours(20));
        host.Session.OnConnected();
        host.Session.OnMessage("""{"type":"error","code":"not_found","message":"gone","commandId":null}""");
        host.Session.KeepUnsentRecords();
        host.Session.EndCopy("Nyxxie@Lamia");
        Assert.Equal(MapStatus.Completed, host.Session.Data.Queue.Single().Status);
        Assert.InRange(host.Session.Data.EndedUtc!.Value, last.AddHours(3).AddMinutes(-5), last.AddHours(3));
    }

    [Fact]
    public void While_offline_recording_goes_by_what_was_done_already()
    {
        var (net, host, _) = Party();
        foreach (var i in (int[])[1, 2]) host.Actions.AddMap(Guid.NewGuid(), "Nyxxie", 28, "Br'aaxskin", Fixtures.Heritage(i, i));
        net.Settle();
        host.Actions.Advance();
        net.Settle();
        Assert.Same(host.Session.Engine, host.Session.Expected());
        var (first, second) = (host.Session.Data.Queue[0].Id, host.Session.Data.Queue[1].Id);
        host.Disconnect();
        host.Actions.Advance();
        Assert.Equal(first, host.Session.Data.CurrentEntryId);
        Assert.Equal(second, host.Session.Expected().Data.CurrentEntryId);
        Assert.Same(host.Session.Expected(), host.Session.Expected());
        // A map added offline can get its spot offline, and the next one of its type is another map.
        var id = MapAutoFill.MapId(host.Session.Expected().Data, "Nyxxie", 28);
        host.Actions.AddMap(id, "Nyxxie", 28, "Br'aaxskin", null);
        Assert.True(host.Actions.SetLocation(id, Fixtures.Heritage(3, 3)).Ok);
        Assert.NotEqual(id, MapAutoFill.MapId(host.Session.Expected().Data, "Nyxxie", 28));
        host.Actions.SetMapStatus(second, MapStatus.PortalOpened);
        net.Clock.Advance(TimeSpan.FromMinutes(5));
        // Leaving before the relay is back keeps all of it in this PC's copy.
        host.Session.KeepUnsentRecords();
        host.Session.EndCopy("Nyxxie@Lamia");
        Assert.Equal([MapStatus.Completed, MapStatus.Completed, MapStatus.UpNext], host.Session.Data.Queue.Select(e => e.Status));
        Assert.Equal(PortalOutcome.PortalOpened, host.Session.Data.Queue[1].Portal);
        Assert.NotNull(host.Session.Data.Queue[2].Location);
    }

    [Fact]
    public void A_map_finished_by_others_is_not_reopened_by_a_late_portal()
    {
        var (net, host, zoey) = Party();
        zoey.Actions.AddMap(Guid.NewGuid(), "Zoey", 28, "Br'aaxskin", Fixtures.Heritage(1, 1));
        net.Settle();
        host.Actions.Advance();
        net.Settle();
        var id = host.Session.Data.CurrentEntryId!.Value;
        zoey.Disconnect();
        zoey.Actions.SetMapStatus(id, MapStatus.PortalOpened);
        host.Actions.Advance();
        net.Settle();
        Assert.Equal(MapStatus.Completed, host.Session.Data.Queue.Single().Status);
        zoey.Connect(net.Relay);
        net.Settle();
        Assert.Equal(MapStatus.Completed, host.Session.Data.Queue.Single().Status);
        Assert.Equal(0, zoey.Session.PendingCount);
    }

    [Fact]
    public void A_held_map_taken_out_of_the_queue_stays_out_when_the_session_is_shared()
    {
        var (engine, _) = Fixtures.NewSession();
        var actions = new LocalSessionActions(engine, () => Host);
        var rank = new TreasureRank(28, "Timeworn Br'aaxskin Map", 1, 2003563, "Br'aaxskin Treasure Map", 8, true);
        var held = new HeldMap();
        held.See(engine.Data, rank);
        held.Done(rank, MapAutoFill.OnMapHeld(engine.Data, actions, "Nyxxie", rank, null, held.AllowAdd(null), held.Used));
        actions.RemoveMap(engine.Data.Queue.Single().Id);
        held.See(engine.Data, rank);
        held.Done(rank, MapAutoFill.OnMapHeld(engine.Data, actions, "Nyxxie", rank, null, held.AllowAdd(null), held.Used));
        held.See(new SessionData { SessionId = engine.Data.SessionId, State = SessionState.Preparing }, rank);
        Assert.False(held.AllowAdd(null));
        held.See(new SessionData { SessionId = engine.Data.SessionId, State = SessionState.Preparing }, rank); // sharing stopped and started again
        Assert.False(held.AllowAdd(null));
        held.SeeOutside(rank); // left the session, still holding it
        held.See(new SessionData { SessionId = engine.Data.SessionId, State = SessionState.Preparing }, rank);
        Assert.False(held.AllowAdd(null));
        held.SeeOutside(null); // dug up outside the session: the next one is wanted after rejoining
        held.See(new SessionData { SessionId = engine.Data.SessionId, State = SessionState.Preparing }, rank);
        Assert.True(held.AllowAdd(null));
        held.See(new SessionData { State = SessionState.Preparing }, rank); // another session wants it
        Assert.True(held.AllowAdd(null));
    }

    // ---- Players ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_player_who_left_still_counts_in_the_statistics()
    {
        var (net, host, zoey) = Party();
        var id = Guid.NewGuid();
        zoey.Actions.AddMap(id, "Zoey", 28, "Br'aaxskin", Fixtures.Heritage());
        net.Settle();
        host.Actions.Advance();
        host.Actions.SetMapStatus(id, MapStatus.Completed);
        net.Settle();
        zoey.Session.Send(Ops.MemberLeave, new System.Text.Json.Nodes.JsonObject { ["memberId"] = zoey.Session.MemberId });
        net.Settle();
        Assert.DoesNotContain(host.Session.Data.Participants, p => p.Name == "Zoey");
        Assert.Equal(1, Assert.Single(LuckStats.Lines(host.Session.Data), l => l.Name == "Zoey").MapsCompleted);
        net.Join("Zoey");
        Assert.Single(host.Session.Data.Everyone(), p => p.Name == "Zoey");
    }

    [Fact]
    public void Sharing_a_full_session_keeps_members_over_hand_added_players()
    {
        var (engine, _) = Fixtures.NewSession();
        for (var i = 0; i < 7; i++) engine.AddParticipant("Hand" + i, "Lamia", false, Host);
        var net = new SimNetwork();
        var host = new SimClient("Nyxxie", "Lamia", net.Clock, SessionSnapshot.From(engine.Data));
        net.Clients.Add(host);
        host.Connect(net.Relay); // joined, its session not shared yet
        net.Join("Zoey");
        Assert.Equal(8, host.Session.Data.Participants.Count);
        Assert.Contains(host.Session.Data.Participants, p => p.Name == "Zoey" && p.MemberId is not null);
    }

    [Fact]
    public void Adding_a_player_twice_is_refused_at_once()
    {
        var (net, host, _) = Party();
        Assert.True(host.Actions.AddParticipant("Moogle", "Lamia").Ok);
        net.Settle();
        Assert.False(host.Actions.AddParticipant(" Moogle ", "Lamia").Ok);
        Assert.False(host.Actions.AddParticipant("Zoey", "Lamia").Ok);
        Assert.Equal(0, host.Session.PendingCount);
    }

    // ---- Time ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-45)]
    [InlineData(45)]
    [InlineData(1)]
    public void Countdowns_follow_the_relays_clock(int pcAheadSeconds)
    {
        var (net, host, _) = Party();
        var pc = new ManualClock(net.Clock.Now + TimeSpan.FromSeconds(pcAheadSeconds));
        var late = new SyncSession(SyncSession.NewData("http://relay.test", "K7QX2MPA"), "Lily", "Lamia", pc, new DebugLog(pc));
        late.OnConnected();
        late.OnMessage(new System.Text.Json.Nodes.JsonObject { ["type"] = "welcome", ["memberId"] = "m9", ["reset"] = true, ["events"] = new System.Text.Json.Nodes.JsonArray() }.ToJsonString());
        // The older part of a long log arrives as normal events first: it says nothing about the time now.
        var old = net.Relay.Log.Select(e => e.ToJsonString()).ToList();
        foreach (var e in old) late.OnMessage(e);
        late.OnMessage("""{"type":"presence","hostId":"m1","members":[]}""");
        net.Clock.Advance(TimeSpan.FromMinutes(20));
        pc.Advance(TimeSpan.FromMinutes(20));
        Assert.InRange((late.ServerNow - pc.Now).TotalSeconds, 0, 60);
        host.Actions.OpenDecision(Guid.NewGuid(), 1, Voting.TwoDoors, VotingMode.Majority, 30);
        net.Settle();
        foreach (var e in net.Relay.Log.Skip(old.Count)) late.OnMessage(e.ToJsonString());
        Assert.InRange((late.ServerNow - net.Clock.Now).TotalSeconds, -1.01, 1.01);
        Assert.False(Assert.Single(late.Data.Decisions).IsClosed(late.ServerNow));
    }

    // ---- Queue -----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_spot_found_after_moving_on_starts_the_trip()
    {
        var (net, host, zoey) = Party();
        var id = Guid.NewGuid();
        zoey.Actions.AddMap(id, "Zoey", 28, "Br'aaxskin", null);
        net.Settle();
        host.Actions.Advance();
        net.Settle();
        Assert.Equal(SessionState.WaitingForMapLocation, host.Session.Data.State);
        Assert.Null(QueueFollowUp.StartTravel(host.Session.Data, host.Actions));
        zoey.Actions.SetLocation(id, Fixtures.Heritage());
        net.Settle();
        Assert.Null(QueueFollowUp.StartTravel(zoey.Session.Data, zoey.Actions)); // the host's job
        Assert.Equal(id, QueueFollowUp.StartTravel(host.Session.Data, host.Actions));
        net.Settle();
        Assert.Equal(SessionState.Traveling, zoey.Session.Data.State);
        Assert.Equal(MapStatus.Traveling, Assert.Single(zoey.Session.Data.Queue).Status);
        Assert.Null(QueueFollowUp.StartTravel(host.Session.Data, host.Actions));
        host.Actions.Advance();
        net.Settle();
        Assert.Equal(MapStatus.Completed, Assert.Single(host.Session.Data.Queue).Status);
        Assert.Equal(host.Fingerprint(), zoey.Fingerprint());
    }

    // ---- Lost Kitty and prices -------------------------------------------------------------------------------------

    [Fact]
    public void A_new_session_raises_its_own_incidents()
    {
        var clock = new ManualClock(Fixtures.T0);
        var tracker = new LostKittyTracker(clock);
        int Lost(Guid session)
        {
            var n = 0;
            for (var i = 0; i < 20; i++)
            {
                var seen = new TravelObservation(ObservationSource.Self, clock.Now, 1, 0, DistanceBucket.Unknown, TravelFlags.None);
                var ctx = new TravelContext(SessionState.Traveling, Fixtures.Heritage(), 1, null, session);
                n += tracker.Evaluate(ctx, [new MemberInput("Zoey@Lamia", "Zoey", true, true, true, seen)]).NewIncidents.Count;
                clock.Advance(TimeSpan.FromSeconds(30));
            }
            return n;
        }
        Assert.Equal(1, Lost(Guid.NewGuid()));
        Assert.Equal(1, Lost(Guid.NewGuid()));
    }

    [Fact]
    public void Prices_that_failed_can_be_asked_for_again()
    {
        var book = new PriceBook(new ManualClock(Fixtures.T0));
        Assert.Equal([5u], book.TakeStale([5u]));
        Assert.Empty(book.TakeStale([5u]));
        book.Failed([5u]);
        Assert.Equal([5u], book.TakeStale([5u]));
    }
}
