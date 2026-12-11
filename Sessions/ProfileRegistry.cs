using PokeQuad.Config;

namespace PokeQuad.Sessions;

/// <summary>A saved browser profile: identity and storage only. It is not a running session.</summary>
public sealed record SavedProfile(string Id, string DisplayName, string GameId, ProfileStorage Storage, int? LegacySlot)
{
    public static string LegacyId(int slot) => $"legacy-account-{slot}";
}

/// <summary>
/// In-memory catalogue of saved profiles. It never creates, moves, renames or deletes folders:
/// registering or forgetting a profile has no effect on disk.
/// </summary>
public sealed class ProfileRegistry
{
    public const int LegacySlotCount = 4;
    private readonly Dictionary<string, SavedProfile> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idByStorage = new(StringComparer.Ordinal);

    public IReadOnlyCollection<SavedProfile> Profiles => _byId.Values;

    /// <summary>Account1-4 exactly as DRIFTR 1.x stores them (AppConfig.GetProfileDirectory).</summary>
    public static ProfileRegistry CreateLegacy(Func<int, string>? folderForSlot = null, string gameId = GameDefinition.DefaultId)
    {
        folderForSlot ??= AppConfig.GetProfileDirectory;
        var registry = new ProfileRegistry();
        for (int slot = 1; slot <= LegacySlotCount; slot++)
        {
            registry.Add(new SavedProfile(SavedProfile.LegacyId(slot), $"Account {slot}", gameId,
                new LegacyEnvironmentStorage(folderForSlot(slot)), slot));
        }
        return registry;
    }

    public void Add(SavedProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Id)) throw new ArgumentException("A profile needs an id.", nameof(profile));
        if (_byId.ContainsKey(profile.Id)) throw new InvalidOperationException($"Profile '{profile.Id}' is already registered.");
        if (_idByStorage.TryGetValue(profile.Storage.StorageIdentity, out string? owner))
            throw new InvalidOperationException($"Profile '{profile.Id}' would share browser storage with '{owner}'.");
        if (profile.LegacySlot is int slot && (slot < 1 || slot > LegacySlotCount || ForLegacySlot(slot) is not null))
            throw new InvalidOperationException($"Legacy slot {slot} is invalid or already registered.");
        _byId.Add(profile.Id, profile);
        _idByStorage.Add(profile.Storage.StorageIdentity, profile.Id);
    }

    /// <summary>
    /// Forgets a saved profile. Nothing on disk changes. The caller must make sure it has no active session: the
    /// session manager would otherwise keep a session for a profile it can no longer look up. A DRIFTR 1.x profile is
    /// forgotten only when <paramref name="includingLegacy"/> is set: when the game library does not hold it (a new
    /// library, or the user removed the game that held the 1.x accounts).
    /// </summary>
    public bool Remove(string profileId, bool includingLegacy = false)
    {
        if (!_byId.TryGetValue(profileId, out SavedProfile? profile)) return false;
        if (profile.LegacySlot is not null && !includingLegacy) throw new InvalidOperationException("Legacy profiles cannot be removed.");
        _byId.Remove(profileId);
        _idByStorage.Remove(profile.Storage.StorageIdentity);
        return true;
    }

    public SavedProfile? Find(string profileId) => _byId.GetValueOrDefault(profileId);

    public SavedProfile Get(string profileId) =>
        Find(profileId) ?? throw new KeyNotFoundException($"Profile '{profileId}' is not registered.");

    public SavedProfile? ForLegacySlot(int slot) => _byId.Values.FirstOrDefault(profile => profile.LegacySlot == slot);
}
