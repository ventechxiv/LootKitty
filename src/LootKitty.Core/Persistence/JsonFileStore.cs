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
            doc = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, ex.Message));
        }
        if (doc is null) return new(createDefault(), LoadStatus.Corrupt, MoveAside(path, "not a JSON object"));

        var version = doc["SchemaVersion"]?.GetValue<int>() ?? 1;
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

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }

    private static string MoveAside(string path, string reason)
    {
        var aside = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
        try
        {
            File.Move(path, aside, overwrite: true);
            return $"{Path.GetFileName(path)} unreadable ({reason}); kept as {Path.GetFileName(aside)}";
        }
        catch (IOException)
        {
            return $"{Path.GetFileName(path)} unreadable ({reason})";
        }
    }
}
