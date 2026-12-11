using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PokeQuad.Library;

public enum LibraryLoadStatus
{
    /// <summary>No library existed: it was created from the DRIFTR 1.x settings (or defaults) and saved.</summary>
    Created,
    Loaded,
    /// <summary>The main file was missing or damaged; the previous good copy was used. The damaged file was kept.</summary>
    RecoveredFromBackup,
    /// <summary>Main and backup were unreadable. Both were kept aside and a library was rebuilt from 1.x settings.</summary>
    RebuiltAfterDamage,
    /// <summary>Written by a newer DRIFTR. Used read-only from 1.x settings; the file is never overwritten.</summary>
    NewerVersion
}

public sealed record LibraryLoadResult(
    GameLibrarySnapshot Snapshot,
    LibraryLoadStatus Status,
    bool CanSave,
    IReadOnlyList<string> PreservedFiles,
    string? Problem);

/// <summary>
/// Versioned, checksummed, crash-safe storage for the game library (<c>library.json</c> next to settings.json).
/// Writes go to a new temporary file that is flushed to disk and then swapped in with
/// <see cref="File.Replace(string, string, string?)"/>, which keeps the previous file as <c>library.json.bak</c>.
/// An interrupted write therefore leaves either the old or the new file, never a torn one. Loading checks the
/// format, the schema version, a SHA-256 of the content and every library invariant; a damaged file is renamed
/// aside (never deleted) and the backup is used. Saves are serialised; the last snapshot requested wins.
///
/// Several DRIFTR processes may share one data folder. Loading and every swap hold a cross-process lock, and each
/// save is conditional: the file on disk must still be the one this process last read or wrote (compared by a
/// SHA-256 of its bytes). If another process saved in between, the save is refused with
/// <see cref="LibraryConflictException"/> instead of silently overwriting that process's changes (no lost updates).
/// A file that cannot be opened right now (sharing violation, access denied) is reported as an error, never
/// treated as damaged, so a good file is never set aside because of a transient lock.
/// The file holds names, addresses and order only: never passwords, tokens or cookies.
/// </summary>
public sealed class GameLibraryStore
{
    public const string Format = "driftr-game-library";
    /// <summary>
    /// Schema 2 (DRIFTR 2.1.1) is schema 1 without the requirement that the built-in game exists. A library that
    /// still holds the built-in game is written as schema 1, so DRIFTR 2.0-2.1.0 keep reading it normally; a library
    /// without it is written as schema 2, which those versions show read-only and never overwrite (they would otherwise
    /// set it aside as damaged and recreate the built-in game).
    /// </summary>
    public const int CurrentSchemaVersion = 2;
    public const int BuiltInCompatibleSchemaVersion = 1;

    public static int SchemaVersionFor(GameLibrarySnapshot snapshot) =>
        snapshot.Games.Any(game => game.IsBuiltIn) ? BuiltInCompatibleSchemaVersion : CurrentSchemaVersion;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private long _requested;
    private long _written;
    // SHA-256 of library.json as this process last read or wrote it; null when there was no file. Unset until loaded.
    private string? _baseline;
    private bool _hasBaseline;

    public GameLibraryStore(string directory, Func<DateTimeOffset>? clock = null)
    {
        Directory = Path.GetFullPath(directory);
        FilePath = Path.Combine(Directory, "library.json");
        BackupPath = FilePath + ".bak";
        CompatibilityBackupPath = Path.Combine(Directory, "library.schema1-backup.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string Directory { get; }
    public string FilePath { get; }
    public string BackupPath { get; }

    /// <summary>
    /// A one-time copy of the last schema 1 library (the format DRIFTR 2.0-2.1.0 read), kept when a save first
    /// replaces it with schema 2 (the built-in game was removed). DRIFTR never reads it by itself, so nothing removed
    /// comes back; a user who returns to an older DRIFTR can restore it by hand. Never overwritten once it exists.
    /// </summary>
    public string CompatibilityBackupPath { get; }
    public bool CanSave { get; private set; } = true;

    /// <summary>Test hook: runs after the temporary file is written and before it is swapped in.</summary>
    internal Action<string>? BeforeSwap { get; set; }

    /// <summary>
    /// Loads (and if needed recovers or creates) the library while holding the cross-process lock. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when a file exists but cannot be opened
    /// now; nothing is renamed or written in that case.
    /// </summary>
    public LibraryLoadResult Load(Func<GameLibrarySnapshot> createInitial, Func<GameLibrarySnapshot, GameLibrarySnapshot> ensureCompatible)
    {
        System.IO.Directory.CreateDirectory(Directory);
        using FileStream guard = AcquireCrossProcessLock();
        _writeGate.Wait();
        try
        {
            return LoadLocked(createInitial, ensureCompatible);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private LibraryLoadResult LoadLocked(Func<GameLibrarySnapshot> createInitial, Func<GameLibrarySnapshot, GameLibrarySnapshot> ensureCompatible)
    {
        DeleteStaleTemporaryFiles();
        var preserved = new List<string>();
        _hasBaseline = false;

        ReadOutcome main = TryRead(FilePath);
        if (main.Snapshot is not null)
        {
            CanSave = true;
            SetBaseline(main.Fingerprint);
            GameLibrarySnapshot compatible = ensureCompatible(main.Snapshot);
            if (!Equals(compatible, main.Snapshot)) WriteCore(compatible, lockHeld: true);
            return new LibraryLoadResult(compatible, LibraryLoadStatus.Loaded, true, preserved, null);
        }
        if (main.NewerVersion)
        {
            CanSave = false;
            return new LibraryLoadResult(ensureCompatible(createInitial()), LibraryLoadStatus.NewerVersion, false, preserved,
                $"The library was saved by a newer DRIFTR (schema {main.SchemaVersion}). It is used read-only and left unchanged.");
        }

        string? problem = main.Problem;
        if (main.Exists) preserved.Add(SetAside(FilePath, "damaged"));
        SetBaseline(null); // the main file is gone (missing, or set aside just now)

        ReadOutcome backup = TryRead(BackupPath);
        if (backup.Snapshot is not null)
        {
            CanSave = true;
            GameLibrarySnapshot compatible = ensureCompatible(backup.Snapshot);
            WriteCore(compatible, lockHeld: true);
            return new LibraryLoadResult(compatible, LibraryLoadStatus.RecoveredFromBackup, true, preserved, problem ?? "The library file was missing.");
        }
        if (backup.NewerVersion)
        {
            CanSave = false;
            return new LibraryLoadResult(ensureCompatible(createInitial()), LibraryLoadStatus.NewerVersion, false, preserved,
                "The library backup was saved by a newer DRIFTR. It is left unchanged.");
        }
        if (backup.Exists) preserved.Add(SetAside(BackupPath, "damaged-backup"));

        CanSave = true;
        GameLibrarySnapshot initial = ensureCompatible(createInitial());
        WriteCore(initial, lockHeld: true);
        return main.Exists || backup.Exists
            ? new LibraryLoadResult(initial, LibraryLoadStatus.RebuiltAfterDamage, true, preserved, problem)
            : new LibraryLoadResult(initial, LibraryLoadStatus.Created, true, preserved, null);
    }

    /// <summary>Serialised asynchronous save. If several are queued, only the newest snapshot is written.</summary>
    public async Task SaveAsync(GameLibrarySnapshot snapshot)
    {
        long ticket = Interlocked.Increment(ref _requested);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ticket < Interlocked.Read(ref _requested)) return; // a newer snapshot is queued behind us
            await Task.Run(() => WriteCore(snapshot, lockHeld: false)).ConfigureAwait(false);
            Interlocked.Exchange(ref _written, ticket);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Synchronous save (used at shutdown and after load). Waits for any save in progress.</summary>
    public void SaveNow(GameLibrarySnapshot snapshot)
    {
        long ticket = Interlocked.Increment(ref _requested);
        _writeGate.Wait();
        try
        {
            WriteCore(snapshot, lockHeld: false);
            Interlocked.Exchange(ref _written, ticket);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public static string Serialize(GameLibrarySnapshot snapshot, DateTimeOffset savedAt)
    {
        string payload = JsonSerializer.Serialize(snapshot, Json);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteNumber("schemaVersion", SchemaVersionFor(snapshot));
            writer.WriteString("savedAtUtc", savedAt.UtcDateTime.ToString("O"));
            writer.WriteString("sha256", hash);
            writer.WritePropertyName("library");
            writer.WriteRawValue(payload, skipInputValidation: false);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Parses and fully validates a stored document. Throws <see cref="LibraryException"/> or reports a newer schema.</summary>
    public static GameLibrarySnapshot Parse(string text, out int schemaVersion)
    {
        schemaVersion = 0;
        try
        {
            using JsonDocument document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out JsonElement format) ||
                format.GetString() != Format)
                throw new LibraryException(LibraryErrorCode.InvalidDocument, "Not a DRIFTR library file.");
            if (!root.TryGetProperty("schemaVersion", out JsonElement version) || !version.TryGetInt32(out schemaVersion))
                throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library has no schema version.");
            if (schemaVersion > CurrentSchemaVersion) return null!;
            if (schemaVersion < 1) throw new LibraryException(LibraryErrorCode.InvalidDocument, "Unknown library schema version.");
            if (!root.TryGetProperty("library", out JsonElement library) || library.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sha256", out JsonElement hash))
                throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library content is missing.");
            string raw = library.GetRawText();
            string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            if (!string.Equals(actual, hash.GetString(), StringComparison.Ordinal))
                throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library checksum does not match (the file was damaged or edited).");
            GameLibrarySnapshot? snapshot = JsonSerializer.Deserialize<GameLibrarySnapshot>(raw, Json);
            if (snapshot is null) throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library is empty.");
            GameLibrary.Validate(snapshot);
            return snapshot;
        }
        catch (JsonException exception)
        {
            throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library file is not valid JSON: " + exception.GetType().Name);
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException or InvalidOperationException or FormatException)
        {
            throw new LibraryException(LibraryErrorCode.InvalidDocument, "The library file could not be read: " + exception.GetType().Name);
        }
    }

    private void WriteCore(GameLibrarySnapshot snapshot, bool lockHeld)
    {
        GameLibrary.Validate(snapshot); // never write something that would not load
        if (!CanSave) throw new InvalidOperationException("The library is read-only (written by a newer DRIFTR).");
        System.IO.Directory.CreateDirectory(Directory);
        string text = Serialize(snapshot, _clock());
        string temporary = Path.Combine(Directory, $"library.json.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            BeforeSwap?.Invoke(temporary);
            using FileStream? guard = lockHeld ? null : AcquireCrossProcessLock();
            // Conditional swap: refuse if another process saved since this one last read or wrote the file.
            string? current = Fingerprint(FilePath);
            if (_hasBaseline && !string.Equals(current, _baseline, StringComparison.Ordinal))
                throw new LibraryConflictException();
            if (SchemaVersionFor(snapshot) != BuiltInCompatibleSchemaVersion && !File.Exists(CompatibilityBackupPath) &&
                ReadSchemaVersion(FilePath) == BuiltInCompatibleSchemaVersion)
                File.Copy(FilePath, CompatibilityBackupPath);
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, BackupPath, ignoreMetadataErrors: true);
            else File.Move(temporary, FilePath);
            SetBaseline(Hash(bytes));
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The schemaVersion of a library file, or null when it is missing or unreadable (then nothing is copied).</summary>
    private static int? ReadSchemaVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("schemaVersion", out JsonElement version) && version.TryGetInt32(out int value)
                ? value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Another DRIFTR process could save at the same moment; a short exclusive lock keeps swaps one at a time.
    private FileStream AcquireCrossProcessLock()
    {
        string path = Path.Combine(Directory, "library.lock");
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    private sealed record ReadOutcome(bool Exists, GameLibrarySnapshot? Snapshot, bool NewerVersion, int SchemaVersion, string? Problem,
        string? Fingerprint = null);

    // IOException and UnauthorizedAccessException propagate: a file that cannot be opened now is not damaged.
    private static ReadOutcome TryRead(string path)
    {
        if (!File.Exists(path)) return new ReadOutcome(false, null, false, 0, null);
        byte[] bytes = File.ReadAllBytes(path);
        try
        {
            string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            GameLibrarySnapshot? snapshot = Parse(text, out int version);
            return snapshot is null
                ? new ReadOutcome(true, null, true, version, null)
                : new ReadOutcome(true, snapshot, false, version, null, Hash(bytes));
        }
        catch (LibraryException exception)
        {
            return new ReadOutcome(true, null, false, 0, exception.Message);
        }
        catch (DecoderFallbackException)
        {
            return new ReadOutcome(true, null, false, 0, "The library file is not valid UTF-8 text.");
        }
    }

    private void SetBaseline(string? fingerprint)
    {
        _baseline = fingerprint;
        _hasBaseline = true;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string? Fingerprint(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;

    // Damaged files are renamed, never deleted, so nothing the user had is lost.
    private string SetAside(string path, string reason)
    {
        string target = Path.Combine(Directory, $"library.{reason}-{_clock().UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        File.Move(path, target);
        return target;
    }

    private void DeleteStaleTemporaryFiles()
    {
        foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "library.json.*.tmp"))
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// Another DRIFTR process saved the library after this process last read it. Nothing was written: the other
/// process's changes are kept. Restarting DRIFTR loads the latest library.
/// </summary>
public sealed class LibraryConflictException()
    : IOException("The game library was changed by another DRIFTR window, so this window did not overwrite it.");
