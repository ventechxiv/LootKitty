using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LootKitty.Core.Persistence;

public enum LoadStatus
{
    Loaded,
    Missing,
    Migrated,
    /// <summary>Written by a newer LootKitty. Left untouched; a fresh default is used.</summary>
    TooNew,
    /// <summary>Unreadable. Moved aside as <c>.corrupt-*</c>; a fresh default is used.</summary>
    Corrupt,
    /// <summary>Another program held the file (backup, virus scanner). Left untouched; a fresh default is used for now.</summary>
    Busy,
}

public sealed record LoadResult<T>(T Value, LoadStatus Status, string Message);

/// <summary>
/// Versioned JSON documents with atomic writes. Each document has an integer <c>SchemaVersion</c>; migrations upgrade
/// one version at a time on the raw JSON before deserialising, so old files keep loading after model changes.
/// </summary>
public static class JsonFileStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>A migration from version N to N+1, keyed by N.</summary>
    public delegate void Migration(JsonObject document);

    public static LoadResult<T> Load<T>(string path, int currentSchema, IReadOnlyDictionary<int, Migration>? migrations, Func<T> createDefault)
    {
        if (!File.Exists(path)) return new(createDefault(), LoadStatus.Missing, "");
        JsonObject? doc;
        try
        {
            doc = JsonNode.Parse(ReadPatiently(path)) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(createDefault(), LoadStatus.Busy, $"{Path.GetFileName(path)} can't be read right now ({ex.Message})");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, ex.Message));
        }
        if (doc is null) return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, "not a JSON object"));

        var version = 1;
        if (doc["SchemaVersion"] is { } v && (v is not JsonValue number || !number.TryGetValue(out version)))
            return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, "SchemaVersion is not a number"));
        if (version > currentSchema)
            return new(createDefault(), LoadStatus.TooNew, $"{Path.GetFileName(path)} is schema {version}; this build reads up to {currentSchema}. File left untouched.");

        var migrated = false;
        while (version < currentSchema)
        {
            if (migrations is null || !migrations.TryGetValue(version, out var step))
                return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, $"no migration from schema {version}"));
            step(doc);
            version++;
            doc["SchemaVersion"] = version;
            migrated = true;
        }

        try
        {
            var value = doc.Deserialize<T>(Options);
            if (value is null) return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, "deserialised to null"));
            return new(value, migrated ? LoadStatus.Migrated : LoadStatus.Loaded, migrated ? $"Migrated to schema {currentSchema}" : "");
        }
        catch (JsonException ex)
        {
            return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, ex.Message));
        }
    }

    /// <exception cref="IOException">It couldn't be written, whatever the reason.</exception>
    public static void Save<T>(string path, T value) => AsIo(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    });

    /// <exception cref="IOException">It couldn't be deleted, whatever the reason.</exception>
    public static void Delete(string path) => AsIo(() =>
    {
        if (File.Exists(path)) File.Delete(path);
    });

    /// <summary>Keeps a file that couldn't be read under another name, before a new one takes its place.</summary>
    public static void KeepAside(string path) => AsIo(() =>
    {
        if (File.Exists(path)) File.Move(path, $"{path}.unread-{DateTime.UtcNow:yyyyMMddHHmmss}", overwrite: true);
    });

    /// <summary>Windows reports a locked or protected file in two ways; callers only need one.</summary>
    private static void AsIo(Action action)
    {
        try
        {
            action();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>A backup or virus scanner holds a file for a moment only: try a few times before giving up.</summary>
    private static string ReadPatiently(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (attempt < 5 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string MoveAside(string path, string reason)
    {
        var aside = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
        try
        {
            File.Move(path, aside, overwrite: true);
            return $"{Path.GetFileName(path)} unreadable ({reason}); kept as {Path.GetFileName(aside)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{Path.GetFileName(path)} unreadable ({reason})";
        }
    }
}
