namespace PokeQuad.Library;

/// <summary>
/// The user's games and saved accounts, in memory. Every change is validated and keeps these invariants:
/// - ids are unique and well formed; every profile belongs to an existing game;
/// - storage keys are unique, never derived from a display name, and never change;
/// - legacy (DRIFTR 1.x) profiles keep their slot and storage, cannot be removed one by one, and stay in the built-in
///   game (the game that holds them). That game is optional since DRIFTR 2.1.1: a new library has no game at all, and
///   removing the built-in game removes its 1.x accounts from the library (their browser data stays on disk);
/// - nothing here touches disk, browser data or running sessions: removing an entry never deletes browser data,
///   and entries with an active session are refused (the caller says which profiles are active).
/// Not thread-safe: the window uses it on the UI thread and hands snapshots to the store.
/// </summary>
public sealed class GameLibrary
{
    private readonly List<LibraryGame> _games = [];
    private readonly List<LibraryProfile> _profiles = [];
    private readonly Func<string> _newGameId;
    private readonly Func<string> _newProfileId;

    public GameLibrary(GameLibrarySnapshot snapshot, Func<string>? newGameId = null, Func<string>? newProfileId = null)
    {
        Validate(snapshot);
        _newGameId = newGameId ?? LibraryRules.NewGameId;
        _newProfileId = newProfileId ?? LibraryRules.NewProfileId;
        _games.AddRange(snapshot.Games.OrderBy(game => game.Order).ThenBy(game => game.Id, StringComparer.Ordinal));
        _profiles.AddRange(snapshot.Profiles.OrderBy(profile => profile.Order).ThenBy(profile => profile.Id, StringComparer.Ordinal));
        Preferences = snapshot.Preferences;
        Renumber();
    }

    public event EventHandler? Changed;

    public IReadOnlyList<LibraryGame> Games => _games;
    public IReadOnlyList<LibraryProfile> Profiles => _profiles;
    public LibraryPreferences Preferences { get; private set; }

    public LibraryGame? FindGame(string id) => _games.FirstOrDefault(game => game.Id == id);
    public LibraryProfile? FindProfile(string id) => _profiles.FirstOrDefault(profile => profile.Id == id);
    public IReadOnlyList<LibraryProfile> ProfilesOf(string gameId) =>
        _profiles.Where(profile => profile.GameId == gameId).OrderBy(profile => profile.Order).ToArray();

    public GameLibrarySnapshot ToSnapshot() => new(_games.ToArray(), _profiles.ToArray(), Preferences);

    // ------------------------------------------------------------------ games

    public LibraryGame AddGame(string displayName, string startUrl, int colorIndex = 0)
    {
        string name = LibraryRules.NormalizeNameOrThrow(displayName);
        string url = LibraryRules.NormalizeUrlOrThrow(startUrl);
        string id = NewUniqueId(_newGameId, candidate => FindGame(candidate) is not null);
        var game = new LibraryGame(id, name, url, LibraryRules.NormalizeColor(colorIndex), _games.Count, false);
        _games.Add(game);
        Raise();
        return game;
    }

    /// <summary>
    /// Renames or edits a game. The built-in game (DRIFTR 1.x) may keep no stored address, which means the address 1.x
    /// always used; giving one stores it like any other game's.
    /// </summary>
    public LibraryGame UpdateGame(string gameId, string displayName, string? startUrl, int colorIndex)
    {
        LibraryGame game = RequireGame(gameId);
        string name = LibraryRules.NormalizeNameOrThrow(displayName);
        string? url = string.IsNullOrWhiteSpace(startUrl) && game.IsBuiltIn ? null : LibraryRules.NormalizeUrlOrThrow(startUrl);
        LibraryGame updated = game with { DisplayName = name, StartUrl = url, ColorIndex = LibraryRules.NormalizeColor(colorIndex) };
        _games[_games.IndexOf(game)] = updated;
        Raise();
        return updated;
    }

    public void RenameGame(string gameId, string displayName)
    {
        LibraryGame game = RequireGame(gameId);
        UpdateGame(gameId, displayName, game.StartUrl, game.ColorIndex);
    }

    public void MoveGame(string gameId, int delta) => Move(_games, RequireGame(gameId), delta);

    /// <summary>
    /// Removes a game and its saved accounts from the library, refused while any of its accounts has an active
    /// session. This includes the built-in game: its DRIFTR 1.x accounts leave the library with it and are never added
    /// back. Browser data folders are left on disk; the removed entries are returned so the caller can tell the user
    /// where the data stays.
    /// </summary>
    public IReadOnlyList<LibraryProfile> RemoveGame(string gameId, Func<string, bool> isActive)
    {
        LibraryGame game = RequireGame(gameId);
        LibraryProfile[] profiles = ProfilesOf(gameId).ToArray();
        if (profiles.Any(profile => isActive(profile.Id)))
            throw new LibraryException(LibraryErrorCode.ActiveSessions, "Stop this game's running sessions before removing it.");
        _profiles.RemoveAll(profile => profile.GameId == gameId);
        _games.Remove(game);
        Renumber();
        Raise();
        return profiles;
    }

    // ------------------------------------------------------------------ profiles

    public LibraryProfile AddProfile(string gameId, string displayName)
    {
        RequireGame(gameId);
        string name = LibraryRules.NormalizeNameOrThrow(displayName);
        string id = NewUniqueId(_newProfileId, candidate => FindProfile(candidate) is not null || _profiles.Any(p => p.StorageKey == candidate));
        int order = ProfilesOf(gameId).Count;
        // The storage key is fixed at creation and is the folder name; renaming never moves browser data.
        var profile = new LibraryProfile(id, gameId, name, id, order, null, null, 1.0, _profiles.Count % 4);
        _profiles.Add(profile);
        Raise();
        return profile;
    }

    public void RenameProfile(string profileId, string displayName)
    {
        LibraryProfile profile = RequireProfile(profileId);
        Replace(profile, profile with { DisplayName = LibraryRules.NormalizeNameOrThrow(displayName) });
    }

    public void MoveProfile(string profileId, int delta)
    {
        LibraryProfile profile = RequireProfile(profileId);
        List<LibraryProfile> siblings = _profiles.Where(item => item.GameId == profile.GameId).ToList();
        Move(siblings, profile, delta);
        // Write the new sibling order back without disturbing other games' profiles.
        foreach (LibraryProfile sibling in siblings) Replace(sibling, sibling, raise: false);
        Raise();
    }

    /// <summary>Forgets a saved account. Its browser data folder is kept. Refused while it runs and for 1.x accounts.</summary>
    public LibraryProfile RemoveProfile(string profileId, Func<string, bool> isActive)
    {
        LibraryProfile profile = RequireProfile(profileId);
        if (profile.LegacySlot is not null)
            throw new LibraryException(LibraryErrorCode.LegacyProfile, "DRIFTR 1.x accounts stay in the library. You can rename them.");
        if (isActive(profileId))
            throw new LibraryException(LibraryErrorCode.ActiveSessions, "Stop this account's session before removing it.");
        _profiles.Remove(profile);
        Renumber();
        Raise();
        return profile;
    }

    public void TouchProfile(string profileId, DateTimeOffset now)
    {
        LibraryProfile profile = RequireProfile(profileId);
        Replace(profile, profile with { LastUsedUtc = now });
    }

    public void SetProfileView(string profileId, double zoom, int accentIndex)
    {
        LibraryProfile profile = RequireProfile(profileId);
        LibraryProfile updated = profile with { Zoom = LibraryRules.NormalizeZoom(zoom), AccentIndex = LibraryRules.NormalizeAccent(accentIndex) };
        if (updated != profile) Replace(profile, updated);
    }

    public void SetPreferences(LibraryPreferences preferences)
    {
        ValidatePreferences(preferences);
        Preferences = preferences;
        Raise();
    }

    // ------------------------------------------------------------------ validation

    /// <summary>Checks a whole document. Throws <see cref="LibraryException"/> (InvalidDocument) on the first problem.</summary>
    public static void Validate(GameLibrarySnapshot snapshot)
    {
        if (snapshot?.Games is null || snapshot.Profiles is null || snapshot.Preferences is null) Fail("The library is incomplete.");
        var gameIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (LibraryGame game in snapshot!.Games)
        {
            if (game is null || !LibraryRules.IsValidId(game.Id)) Fail("A game id is not valid.");
            if (!gameIds.Add(game!.Id)) Fail($"Duplicate game id '{game.Id}'.");
            if (!LibraryRules.TryNormalizeName(game.DisplayName, out string name, out _) || name != game.DisplayName) Fail($"Game '{game.Id}' has an invalid name.");
            if (game.IsBuiltIn != (game.Id == LibraryRules.BuiltInGameId)) Fail("Only the default game is built in.");
            if (game.StartUrl is null ? !game.IsBuiltIn : !LibraryRules.TryNormalizeUrl(game.StartUrl, out string url, out _) || url != game.StartUrl)
                Fail($"Game '{game.Id}' has an invalid address.");
            if (game.ColorIndex is < 0 or >= LibraryRules.ColorCount) Fail($"Game '{game.Id}' has an invalid colour.");
        }
        var profileIds = new HashSet<string>(StringComparer.Ordinal);
        var storageKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var legacySlots = new HashSet<int>();
        foreach (LibraryProfile profile in snapshot.Profiles)
        {
            if (profile is null || !LibraryRules.IsValidId(profile.Id)) Fail("A profile id is not valid.");
            if (!profileIds.Add(profile!.Id)) Fail($"Duplicate profile id '{profile.Id}'.");
            if (!gameIds.Contains(profile.GameId)) Fail($"Profile '{profile.Id}' belongs to a missing game.");
            if (!LibraryRules.TryNormalizeName(profile.DisplayName, out string name, out _) || name != profile.DisplayName) Fail($"Profile '{profile.Id}' has an invalid name.");
            if (!LibraryRules.IsValidStorageKey(profile.StorageKey, profile.LegacySlot)) Fail($"Profile '{profile.Id}' has an invalid storage key.");
            if (!storageKeys.Add(profile.StorageKey)) Fail($"Two profiles share the storage '{profile.StorageKey}'.");
            if (profile.LegacySlot is int slot)
            {
                if (slot is < 1 or > Sessions.ProfileRegistry.LegacySlotCount || !legacySlots.Add(slot)) Fail("A legacy slot is invalid or duplicated.");
                if (profile.Id != Sessions.SavedProfile.LegacyId(slot)) Fail("A legacy profile id does not match its slot.");
                if (profile.GameId != LibraryRules.BuiltInGameId) Fail("Legacy profiles belong to the default game.");
            }
            else if (profile.Id.StartsWith("legacy-", StringComparison.Ordinal)) Fail("Only legacy profiles may use legacy ids.");
            if (!double.IsFinite(profile.Zoom) || profile.Zoom is < 0.5 or > 1.5) Fail($"Profile '{profile.Id}' has an invalid zoom.");
            if (profile.AccentIndex is < 0 or > 3) Fail($"Profile '{profile.Id}' has an invalid accent.");
        }
        ValidatePreferences(snapshot.Preferences!);
    }

    private static void ValidatePreferences(LibraryPreferences preferences)
    {
        if (!Enum.IsDefined(preferences.PerformanceMode) || !Enum.IsDefined(preferences.MemoryBudget)) Fail("Unknown preference value.");
        if (preferences.CustomBudgetMb is int mb && mb is < LibraryPreferences.MinimumCustomBudgetMb or > LibraryPreferences.MaximumCustomBudgetMb)
            Fail("The custom memory budget is out of range.");
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail(string message) => throw new LibraryException(LibraryErrorCode.InvalidDocument, message);

    // ------------------------------------------------------------------ helpers

    private LibraryGame RequireGame(string id) =>
        FindGame(id) ?? throw new LibraryException(LibraryErrorCode.NotFound, "That game is no longer in the library.");

    private LibraryProfile RequireProfile(string id) =>
        FindProfile(id) ?? throw new LibraryException(LibraryErrorCode.NotFound, "That account is no longer in the library.");

    private static string NewUniqueId(Func<string> create, Func<string, bool> taken)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string id = create();
            if (!LibraryRules.IsValidId(id)) throw new LibraryException(LibraryErrorCode.InvalidIdentifier, "Generated id is not valid.");
            if (!taken(id)) return id;
        }
        throw new LibraryException(LibraryErrorCode.DuplicateId, "Could not create a unique id.");
    }

    private void Replace(LibraryProfile current, LibraryProfile updated, bool raise = true)
    {
        int index = _profiles.FindIndex(profile => profile.Id == current.Id);
        _profiles[index] = updated;
        if (raise) Raise();
    }

    private void Move<T>(List<T> list, T item, int delta) where T : class
    {
        int from = list.IndexOf(item);
        int to = Math.Clamp(from + delta, 0, list.Count - 1);
        if (from == to) return;
        list.RemoveAt(from);
        list.Insert(to, item);
        if (typeof(T) == typeof(LibraryGame))
        {
            for (int index = 0; index < _games.Count; index++) _games[index] = _games[index] with { Order = index };
            Raise();
        }
        else
        {
            // Profiles: the caller passes the sibling list; give it consecutive orders.
            for (int index = 0; index < list.Count; index++)
            {
                var profile = (LibraryProfile)(object)list[index];
                list[index] = (T)(object)(profile with { Order = index });
            }
        }
    }

    private void Renumber()
    {
        for (int index = 0; index < _games.Count; index++) _games[index] = _games[index] with { Order = index };
        foreach (IGrouping<string, int> group in _profiles.Select((profile, index) => (profile, index))
                     .GroupBy(item => item.profile.GameId, item => item.index))
        {
            int order = 0;
            foreach (int index in group.OrderBy(i => _profiles[i].Order).ThenBy(i => _profiles[i].Id, StringComparer.Ordinal))
                _profiles[index] = _profiles[index] with { Order = order++ };
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
