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
        return r;
    }

    public void SaveCurrent(SessionData data) => JsonFileStore.Save(currentPath, data);

    public void ClearCurrent()
    {
        if (File.Exists(currentPath)) File.Delete(currentPath);
    }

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
        File.Delete(path);
        return data;
    }

    /// <summary>An older copy of a finished session must not come back later and replace its history file.</summary>
    private void DropParked(Guid sessionId)
    {
        if (!Directory.Exists(parkedDir)) return;
        foreach (var file in Directory.EnumerateFiles(parkedDir, "*.json").ToList())
            if (JsonFileStore.Load<SessionData?>(file, SessionData.CurrentSchema, Migrations, () => null).Value?.SessionId == sessionId) File.Delete(file);
    }

    /// <summary>File names can't hold every character name, so they are hashed.</summary>
    private string ParkedPath(string characterKey) => Path.Combine(parkedDir,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(characterKey)))[..24] + ".json");

    /// <summary>Moves a finished session into history and clears the active-session file.</summary>
    public string Archive(SessionData data)
    {
        var path = Path.Combine(historyDir, $"{data.StartedUtc:yyyyMMdd-HHmmss}_{data.SessionId:N}.json");
        JsonFileStore.Save(path, data);
        ClearCurrent();
        DropParked(data.SessionId);
        return path;
    }

    public IReadOnlyList<SessionSummary> ListHistory(TimeProvider clock)
    {
        if (!Directory.Exists(historyDir)) return [];
        var list = new List<SessionSummary>();
        foreach (var file in Directory.EnumerateFiles(historyDir, "*.json"))
        {
            var r = JsonFileStore.Load<SessionData?>(file, SessionData.CurrentSchema, Migrations, () => null);
            if (r.Value is not { } s) continue;
            list.Add(new SessionSummary(s.SessionId, s.Name, s.StartedUtc, s.Duration(clock.GetUtcNow()), s.Participants.Count,
                s.Queue.Count(e => e.Status == MapStatus.Completed), s.Queue.Count(e => e.Portal == PortalOutcome.PortalOpened),
                s.IsSimulated, file));
        }
        return list.OrderByDescending(s => s.StartedUtc).ToList();
    }

    /// <summary>Deletes every finished session on this PC (not the one running). Returns how many were deleted.</summary>
    public int DeleteHistory()
    {
        if (!Directory.Exists(historyDir)) return 0;
        var n = 0;
        foreach (var file in Directory.EnumerateFiles(historyDir, "*.json").ToList())
        {
            File.Delete(file);
            n++;
        }
        return n;
    }

    public SessionData? LoadHistory(string filePath) =>
        JsonFileStore.Load<SessionData?>(filePath, SessionData.CurrentSchema, Migrations, () => null).Value;
}
