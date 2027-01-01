using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;

namespace LootKitty.Core.Persistence;

public sealed record SessionSummary(
    Guid SessionId,
    string Name,
    DateTimeOffset StartedUtc,
    TimeSpan Duration,
    int Players,
    int MapsCompleted,
    int PortalsOpened,
    bool IsSimulated,
    string FilePath);

/// <summary>
/// Stores the active session (so it survives a plugin reload or game restart) and finished sessions under
/// <c>history/</c>, one file each.
/// </summary>
public sealed class SessionRepository
{
    private readonly string currentPath;
    private readonly string historyDir;
    private readonly string parkedDir;
    /// <summary>The saved session couldn't be read (held by another program, or from a newer version): never overwrite it unseen.</summary>
    private bool currentBusy;

    public SessionRepository(string configDirectory)
    {
        currentPath = Path.Combine(configDirectory, "current-session.json");
        historyDir = Path.Combine(configDirectory, "history");
        parkedDir = Path.Combine(configDirectory, "parked");
    }

    // Schema 1 is the first version: no migrations yet. Add entries here as SessionData changes.
    private static readonly IReadOnlyDictionary<int, JsonFileStore.Migration> Migrations = new Dictionary<int, JsonFileStore.Migration>();

    public LoadResult<SessionData?> LoadCurrent()
    {
        var r = JsonFileStore.Load<SessionData?>(currentPath, SessionData.CurrentSchema, Migrations, () => null);
        currentBusy = r.Status is LoadStatus.Busy or LoadStatus.TooNew;
        return r;
    }

    public void SaveCurrent(SessionData data)
    {
        if (currentBusy) JsonFileStore.KeepAside(currentPath);
        currentBusy = false;
        JsonFileStore.Save(currentPath, data);
    }

    public void ClearCurrent() => JsonFileStore.Delete(currentPath);

    /// <summary>
    /// Sets the active session aside for the character it belongs to (another character logged in, or another game client
    /// uses the same settings folder). <see cref="TakeParked"/> brings it back.
    /// </summary>
    public void Park(SessionData data, string characterKey)
    {
        JsonFileStore.Save(ParkedPath(characterKey), data);
        ClearCurrent();
    }

    /// <summary>The session set aside for this character, if any; it is the caller's from then on.</summary>
    public SessionData? TakeParked(string characterKey)
    {
        var path = ParkedPath(characterKey);
        if (!File.Exists(path)) return null;
        var data = JsonFileStore.Load<SessionData?>(path, SessionData.CurrentSchema, Migrations, () => null).Value;
        if (data is null) return null;
        SaveCurrent(data);
        JsonFileStore.Delete(path);
        return data;
    }

    /// <summary>
    /// An older copy the same character set aside must not come back later. Another character's copy of the session stays:
    /// it has that character's own loot, and joins this history file when they are done with it.
    /// </summary>
    private void DropParked(SessionData data)
    {
        var owner = data.Participants.FirstOrDefault(p => data.Sync?.MemberId is { } id ? p.MemberId == id : p.IsLocalPlayer);
        if (owner is null) return;
        var file = ParkedPath(owner.Key);
        if (File.Exists(file) && JsonFileStore.Load<SessionData?>(file, SessionData.CurrentSchema, Migrations, () => null).Value?.SessionId == data.SessionId)
            JsonFileStore.Delete(file);
    }

    /// <summary>File names can't hold every character name, so they are hashed.</summary>
    private string ParkedPath(string characterKey) => Path.Combine(parkedDir,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(characterKey)))[..24] + ".json");

    /// <summary>Moves a finished session into history and clears the active-session file.</summary>
    /// <param name="keepCurrent">The session itself is still running; this is only an earlier part of it.</param>
    public string Archive(SessionData data, bool keepCurrent = false)
    {
        var path = Path.Combine(historyDir, $"{data.StartedUtc:yyyyMMdd-HHmmss}_{data.SessionId:N}.json");
        var earlier = JsonFileStore.Load<SessionData?>(path, SessionData.CurrentSchema, Migrations, () => null);
        if (earlier.Status == LoadStatus.Busy) throw new IOException(earlier.Message);
        data.OwnerKeys = data.MyKeys().ToList();
        var final = data;
        if (earlier.Value is { } saved)
        {
            // Usually the new copy knows more, but not if this one was set aside or couldn't be written for a while.
            if (KnowsMore(saved, data)) (final, saved) = (saved, data);
            AddEarlier(final, saved);
        }
        JsonFileStore.Save(path, final);
        // Archiving may be tried again later, when another session is already the active one: leave that alone.
        if (!currentBusy && !keepCurrent)
        {
            var current = LoadCurrent();
            if (current.Status == LoadStatus.Busy)
            {
                currentBusy = false; // it is this session's own file or readable soon; the caller tries again
                throw new IOException(current.Message);
            }
            if (current.Value?.SessionId == data.SessionId) ClearCurrent();
        }
        if (!keepCurrent) DropParked(data);
        return path;
    }

    /// <remarks>A session can be shared again under a new code, with a log that starts over: only the same log compares.</remarks>
    private static bool KnowsMore(SessionData a, SessionData b) =>
        a.Sync is { } x && b.Sync is { } y && x.Code == y.Code && x.RelayUrl == y.RelayUrl ? x.LastSeq > y.LastSeq : a.EndedUtc > b.EndedUtc;

    /// <summary>
    /// The same session is in history already: the player left and came back, or it was a local session before it was
    /// shared. What only the earlier copy has (loot kept on this PC, local doors and wrong turns) is added to the new one.
    /// </summary>
    private static void AddEarlier(SessionData data, SessionData earlier)
    {
        SeparateMaps(data, earlier);
        var loot = data.Loot.Concat(data.PrivateLoot).Select(r => r.Id).ToHashSet();
        data.PrivateLoot.AddRange(earlier.Loot.Concat(earlier.PrivateLoot).Where(r => loot.Add(r.Id)));
        var costs = data.Expenses.Concat(data.PrivateExpenses).Select(r => r.Id).ToHashSet();
        data.PrivateExpenses.AddRange(earlier.Expenses.Concat(earlier.PrivateExpenses).Where(r => costs.Add(r.Id)));
        // Finished in the earlier part only. One that has a completion time but isn't finished was set back by hand: that stays.
        for (var i = 0; i < data.Queue.Count; i++)
            if (data.Queue[i] is { IsFinished: false, CompletedUtc: null } && earlier.Queue.FirstOrDefault(m => m.Id == data.Queue[i].Id) is { IsFinished: true } done) data.Queue[i] = done;
        var maps = data.Queue.Select(m => m.Id).Concat(data.RemovedMapIds).ToHashSet();
        data.Queue.InsertRange(0, earlier.Queue.Where(m => m.IsFinished && maps.Add(m.Id)).ToList());
        var doors = data.Decisions.Select(x => x.Id).ToHashSet();
        data.Decisions.InsertRange(0, earlier.Decisions.Where(x => doors.Add(x.Id)).ToList());
        data.LostKittyIncidents.InsertRange(0, earlier.LostKittyIncidents.Where(i => !data.LostKittyIncidents.Contains(i)).ToList());
        // Who is in the newer copy is ranked or not as it says; the earlier one only speaks for the others.
        var present = data.Participants.Select(p => p.Key).ToHashSet();
        data.UnrankedKeys = data.UnrankedKeys.Union(earlier.UnrankedKeys.Where(k => !present.Contains(k))).ToList();
        data.OwnerKeys = data.MyKeys().Union(earlier.MyKeys()).ToList();
        var players = data.Everyone().ToList();
        data.FormerMembers.AddRange(earlier.Everyone().Where(p => !players.Contains(p) && TookPart(p)).ToList());

        // Not someone added by hand who was taken out again (or has joined as themselves since).
        bool TookPart(SnapshotParticipant p) =>
            earlier.FormerMembers.Contains(p)
            || earlier.Participants.Any(x => x.Key == p.Key && (x.MemberId is not null || x.IsLocalPlayer))
            || earlier.Loot.Concat(earlier.PrivateLoot).Any(r => r.PlayerKey == p.Key)
            || earlier.Expenses.Concat(earlier.PrivateExpenses).Any(r => r.PlayerKey == p.Key)
            || earlier.LostKittyIncidents.Any(i => i.Key == p.Key)
            || earlier.Decisions.Any(x => x.DeciderKey == p.Key || x.SelectorKey == p.Key)
            || (players.All(x => x.Name != p.Name) && data.Queue.Any(m => m.IsFinished && m.Owner == p.Name));
    }

    /// <summary>
    /// Map ids are counted per owner and type, so a map finished after sharing was stopped can have the id of the next one
    /// in the shared session. One that was added after the other was finished is another map: it gets its own id (the same
    /// one every time, as archiving may be tried again).
    /// </summary>
    private static void SeparateMaps(SessionData data, SessionData earlier)
    {
        foreach (var old in earlier.Queue)
        {
            if (data.Queue.FirstOrDefault(m => m.Id == old.Id) is not { } map || !(map.AddedUtc > old.CompletedUtc || old.AddedUtc > map.CompletedUtc)) continue;
            var was = old.Id;
            old.Id = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{was:N}|{old.AddedUtc.UtcTicks}")).AsSpan(0, 16));
            foreach (var r in earlier.Loot.Concat(earlier.PrivateLoot).Where(r => r.MapId == was)) r.MapId = old.Id;
            foreach (var r in earlier.Expenses.Concat(earlier.PrivateExpenses).Where(r => r.MapId == was)) r.MapId = old.Id;
            foreach (var d in earlier.Decisions.Where(d => d.MapId == was)) d.MapId = old.Id;
        }
    }

    public IReadOnlyList<SessionSummary> ListHistory(TimeProvider clock)
    {
        if (!Directory.Exists(historyDir)) return [];
        var list = new List<SessionSummary>();
        foreach (var file in Directory.EnumerateFiles(historyDir, "*.json"))
        {
            var r = JsonFileStore.Load<SessionData?>(file, SessionData.CurrentSchema, Migrations, () => null);
            if (r.Value is not { } s) continue;
            list.Add(new SessionSummary(s.SessionId, s.Name, s.StartedUtc, s.Duration(clock.GetUtcNow()), s.Everyone().Count(),
                s.Queue.Count(e => e.Status == MapStatus.Completed), s.Queue.Count(e => e.Portal == PortalOutcome.PortalOpened),
                s.IsSimulated, file));
        }
        return list.OrderByDescending(s => s.StartedUtc).ToList();
    }

    /// <summary>Deletes every finished session on this PC (not the ones in <paramref name="keep"/>: the running one, which can have an
    /// earlier part here). Returns how many were deleted.</summary>
    public int DeleteHistory(params Guid?[] keep)
    {
        if (!Directory.Exists(historyDir)) return 0;
        var n = 0;
        foreach (var file in Directory.EnumerateFiles(historyDir, "*.json").ToList())
        {
            if (keep.Any(id => id is { } k && file.EndsWith($"_{k:N}.json", StringComparison.OrdinalIgnoreCase))) continue;
            JsonFileStore.Delete(file);
            n++;
        }
        return n;
    }

    public SessionData? LoadHistory(string filePath) =>
        JsonFileStore.Load<SessionData?>(filePath, SessionData.CurrentSchema, Migrations, () => null).Value;
}
