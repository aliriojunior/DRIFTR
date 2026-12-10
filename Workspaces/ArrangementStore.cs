using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PokeQuad.Workspaces;

public enum ArrangementReadStatus { Missing, Loaded, Recovered, Damaged, Future }
public sealed record ArrangementRead<T>(T Value, string? Revision, ArrangementReadStatus Status);

public sealed class ArrangementConflictException() : IOException("Arrangement data changed in another window.");
public sealed class ArrangementReadOnlyException() : IOException("Arrangement data cannot be safely written.");

/// <summary>
/// Versioned, conditional transactions over one document in one data directory. Each document is written with the
/// lowest schema version that can hold it (<paramref name="schemaOf"/>), so documents without newer features keep
/// their exact schema-1 form. Versions above <paramref name="supportedSchema"/> are read-only (Future). A document
/// that claims a lower version than its content needs is damaged.
/// </summary>
internal sealed class ArrangementStore<T>(string directory, string name, T empty, Func<T, bool> validate,
    Func<T, int>? schemaOf = null, int supportedSchema = 1) where T : class
{
    private int SchemaOf(T value) => schemaOf?.Invoke(value) ?? 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), name + ".json");
    private string Format => "driftr-" + name;

    public ArrangementRead<T> Read()
    {
        using FileStream guard = Lock();
        return ReadLocked();
    }

    public ArrangementRead<T> Update(Func<T, T> change, ArrangementRead<T>? expected = null)
    {
        using FileStream guard = Lock();
        ArrangementRead<T> current = ReadLocked();
        if (current.Status is ArrangementReadStatus.Damaged or ArrangementReadStatus.Future)
            throw new ArrangementReadOnlyException();
        if (expected is not null && (expected.Revision != current.Revision || expected.Status != current.Status))
            throw new ArrangementConflictException();
        T next = change(current.Value);
        if (ReferenceEquals(next, current.Value)) return current;
        if (!validate(next)) throw new ArgumentException("Invalid arrangement document.");
        int schema = SchemaOf(next);
        if (schema > supportedSchema) throw new ArgumentException("Invalid arrangement document.");
        string payload = JsonSerializer.Serialize(next, Json);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteNumber("schemaVersion", schema);
            writer.WriteString("sha256", Hash(Encoding.UTF8.GetBytes(payload)));
            writer.WritePropertyName("content");
            writer.WriteRawValue(payload);
            writer.WriteEndObject();
        }
        byte[] bytes = buffer.ToArray();
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (current.Status == ArrangementReadStatus.Recovered)
            {
                // Preserve both the original damaged bytes and the known-good backup.
                if (ReadBytes(_path) is not null)
                    File.Move(_path, _path + ".damaged-" + Guid.NewGuid().ToString("N"));
                File.Move(temporary, _path);
            }
            else if (current.Status == ArrangementReadStatus.Loaded)
                File.Replace(temporary, _path, _path + ".bak");
            else
                File.Move(temporary, _path);
            return new(next, Hash(bytes), ArrangementReadStatus.Loaded);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private ArrangementRead<T> ReadLocked()
    {
        ArrangementRead<T> primary = Parse(ReadBytes(_path));
        if (primary.Status is ArrangementReadStatus.Loaded or ArrangementReadStatus.Future) return primary;
        ArrangementRead<T> backup = Parse(ReadBytes(_path + ".bak"));
        return backup.Status switch
        {
            ArrangementReadStatus.Loaded => new(backup.Value, primary.Revision + ":" + backup.Revision, ArrangementReadStatus.Recovered),
            ArrangementReadStatus.Future => backup,
            ArrangementReadStatus.Damaged => backup,
            _ => primary
        };
    }

    private ArrangementRead<T> Parse(byte[]? bytes)
    {
        if (bytes is null) return new(empty, null, ArrangementReadStatus.Missing);
        string revision = Hash(bytes);
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.GetProperty("format").GetString() == Format &&
                root.GetProperty("schemaVersion").TryGetInt32(out int schema))
            {
                if (schema > supportedSchema) return new(empty, revision, ArrangementReadStatus.Future);
                JsonElement content = root.GetProperty("content");
                if (schema >= 1 && Hash(Encoding.UTF8.GetBytes(content.GetRawText())) == root.GetProperty("sha256").GetString() &&
                    content.Deserialize<T>(Json) is { } value && validate(value) && SchemaOf(value) <= schema)
                    return new(value, revision, ArrangementReadStatus.Loaded);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // Schema and integrity errors may recover from backup. I/O errors propagate.
        }
        return new(empty, revision, ArrangementReadStatus.Damaged);
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(25); }
        }
    }

    private static byte[]? ReadBytes(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
