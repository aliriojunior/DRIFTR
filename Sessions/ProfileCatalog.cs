using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PokeQuad.Sessions;

/// <summary>
/// Versioned description of saved profiles, prepared for a future profile catalogue file. Phase 2 does not read
/// or write any file: this type only defines the format and a pure converter, so persistence can be added later
/// without a destructive migration. Rules:
/// - legacy Account1-4 entries name a slot only; their folders always come from the 1.x layout, so a catalogue
///   can never redirect a legacy account to other data;
/// - shared-environment entries name a group folder relative to a root chosen by the caller, never an absolute path;
/// - a document from a newer schema is refused (left untouched), never down-converted or overwritten;
/// - no browser data, cookies, tokens or credentials are ever part of the document.
/// </summary>
public sealed record ProfileCatalogDocument(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("profiles")] IReadOnlyList<ProfileCatalogEntry> Profiles)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record ProfileCatalogEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("gameId")] string GameId,
    [property: JsonPropertyName("legacySlot")] int? LegacySlot,
    [property: JsonPropertyName("groupId")] string? GroupId,
    [property: JsonPropertyName("groupFolder")] string? GroupFolder,
    [property: JsonPropertyName("profileName")] string? ProfileName);

public sealed class ProfileCatalogException(string message) : Exception(message);

public static class ProfileCatalog
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Serialize(ProfileRegistry registry, string sharedRoot)
    {
        string root = ProfileStorage.NormalizeFolder(sharedRoot);
        var entries = registry.Profiles.OrderBy(profile => profile.LegacySlot ?? int.MaxValue).ThenBy(profile => profile.Id, StringComparer.Ordinal)
            .Select(profile => profile.Storage switch
            {
                LegacyEnvironmentStorage when profile.LegacySlot is int slot =>
                    new ProfileCatalogEntry(profile.Id, profile.DisplayName, profile.GameId, slot, null, null, null),
                SharedEnvironmentStorage shared => new ProfileCatalogEntry(profile.Id, profile.DisplayName, profile.GameId, null,
                    shared.GroupId, RelativeGroupFolder(root, shared.UserDataFolder), shared.ProfileName),
                _ => throw new ProfileCatalogException($"Profile '{profile.Id}' has no persistable storage.")
            })
            .ToArray();
        return JsonSerializer.Serialize(new ProfileCatalogDocument(ProfileCatalogDocument.CurrentSchemaVersion, entries), Json);
    }

    /// <summary>Builds a registry from a document. Throws <see cref="ProfileCatalogException"/> and changes nothing on any problem.</summary>
    public static ProfileRegistry Deserialize(string json, Func<int, string> legacyFolderForSlot, string sharedRoot)
    {
        ProfileCatalogDocument? document;
        try { document = JsonSerializer.Deserialize<ProfileCatalogDocument>(json); }
        catch (JsonException) { throw new ProfileCatalogException("The profile catalogue is not valid JSON."); }
        if (document?.Profiles is null) throw new ProfileCatalogException("The profile catalogue is empty.");
        if (document.SchemaVersion > ProfileCatalogDocument.CurrentSchemaVersion)
            throw new ProfileCatalogException($"Profile catalogue schema {document.SchemaVersion} is newer than this DRIFTR; it is left untouched.");
        if (document.SchemaVersion < 1) throw new ProfileCatalogException("Unknown profile catalogue schema.");

        string root = Path.GetFullPath(sharedRoot);
        var registry = new ProfileRegistry();
        foreach (ProfileCatalogEntry entry in document.Profiles)
        {
            try
            {
                ProfileStorage storage = entry.LegacySlot is int slot
                    ? new LegacyEnvironmentStorage(legacyFolderForSlot(slot))
                    : new SharedEnvironmentStorage(entry.GroupId ?? "", ResolveGroupFolder(root, entry.GroupFolder), entry.ProfileName ?? "");
                if (entry.LegacySlot is int legacy && entry.Id != SavedProfile.LegacyId(legacy))
                    throw new ProfileCatalogException($"Legacy slot {legacy} must use id '{SavedProfile.LegacyId(legacy)}'.");
                registry.Add(new SavedProfile(entry.Id, entry.DisplayName, entry.GameId, storage, entry.LegacySlot));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                throw new ProfileCatalogException($"Profile '{entry.Id}' is invalid: {exception.Message}");
            }
        }
        return registry;
    }

    private static string RelativeGroupFolder(string normalizedRoot, string folder)
    {
        string full = Path.GetFullPath(folder);
        if (!ProfileStorage.NormalizeFolder(Path.GetDirectoryName(full) ?? "").Equals(normalizedRoot, StringComparison.Ordinal))
            throw new ProfileCatalogException("Shared group folders must be direct children of the shared root.");
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
    }

    private static string ResolveGroupFolder(string root, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("A group folder is a single folder name under the shared root.");
        return Path.Combine(root, name);
    }
}
