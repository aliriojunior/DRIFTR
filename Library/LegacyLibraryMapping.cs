using PokeQuad.Models;
using PokeQuad.Sessions;

namespace PokeQuad.Library;

/// <summary>
/// Represents the DRIFTR 1.x accounts inside the library without touching them. Account1-4 become saved profiles
/// <c>legacy-account-1..4</c> in the built-in game. Their browser data stays exactly where 1.x keeps it
/// (<c>Profiles\Account1..4</c>): nothing is moved, renamed, copied, opened or deleted. Names, zoom and accent come
/// from the existing settings.json. The mapping only ever adds missing entries; it never removes one.
///
/// DRIFTR 2.1.1 is game-agnostic: a new library starts empty. The built-in game is created only for a computer that
/// has DRIFTR 1.x browser data (a 1.x upgrade), and it is never added back to a library that does not hold it: a
/// library the user emptied, or one created empty, stays that way.
/// </summary>
public static class LegacyLibraryMapping
{
    public const string BuiltInGameName = "Main game";

    public static GameLibrarySnapshot Empty => new([], [], LibraryPreferences.Default);

    /// <summary>The library of a computer with DRIFTR 1.x data: the built-in game and the four 1.x accounts.</summary>
    public static GameLibrarySnapshot CreateInitial(AppSettings? settings) =>
        EnsureCompatible(new GameLibrarySnapshot(
            [new LibraryGame(LibraryRules.BuiltInGameId, BuiltInGameName, null, 0, 0, true)], [], LibraryPreferences.Default), settings);

    /// <summary>
    /// The library created when none can be read: the 1.x mapping only when 1.x browser data exists (so those
    /// sign-ins stay reachable); otherwise an empty library for the user's own games.
    /// </summary>
    public static GameLibrarySnapshot CreateInitial(AppSettings? settings, bool hasLegacyBrowserData) =>
        hasLegacyBrowserData ? CreateInitial(settings) : Empty;

    /// <summary>
    /// True when DRIFTR 1.x browser data exists (<c>Profiles\Account1..4</c>). DRIFTR 1.x starts Account 1 on its first
    /// run, so every 1.x installation that was used has at least one of these folders. Read-only check.
    /// </summary>
    public static bool HasLegacyBrowserData(Func<int, string> legacyFolder)
    {
        for (int slot = 1; slot <= ProfileRegistry.LegacySlotCount; slot++)
        {
            try { if (System.IO.Directory.Exists(legacyFolder(slot))) return true; }
            catch (Exception exception) when (exception is ArgumentException or System.IO.IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    /// <summary>
    /// Completes the built-in game with any missing 1.x account. Existing entries, names and order are kept. A library
    /// without the built-in game is returned unchanged: the built-in game is never recreated.
    /// </summary>
    public static GameLibrarySnapshot EnsureCompatible(GameLibrarySnapshot snapshot, AppSettings? settings)
    {
        var games = snapshot.Games.ToList();
        var profiles = snapshot.Profiles.ToList();
        if (!games.Any(game => game.Id == LibraryRules.BuiltInGameId)) return snapshot;
        for (int slot = 1; slot <= ProfileRegistry.LegacySlotCount; slot++)
        {
            string id = SavedProfile.LegacyId(slot);
            if (profiles.Any(profile => profile.Id == id)) continue;
            int existingInGame = profiles.Count(profile => profile.GameId == LibraryRules.BuiltInGameId);
            profiles.Add(new LibraryProfile(id, LibraryRules.BuiltInGameId, NameFor(settings, slot), LibraryRules.LegacyStorageKey(slot),
                Math.Max(existingInGame, slot - 1), null, slot, ZoomFor(settings, slot), AccentFor(settings, slot)));
        }
        var result = new GameLibrarySnapshot(games, profiles, snapshot.Preferences ?? LibraryPreferences.Default);
        return result.Games.SequenceEqual(snapshot.Games) && result.Profiles.SequenceEqual(snapshot.Profiles) &&
               Equals(result.Preferences, snapshot.Preferences)
            ? snapshot
            : result;
    }

    private static string NameFor(AppSettings? settings, int slot)
    {
        string? name = settings?.AccountNames is { } names && names.Length >= slot ? names[slot - 1] : null;
        return LibraryRules.TryNormalizeName(name, out string normalized, out _) ? normalized : $"Account {slot}";
    }

    private static double ZoomFor(AppSettings? settings, int slot) =>
        settings?.AccountZoomLevels is { } zooms && zooms.Length >= slot ? LibraryRules.NormalizeZoom(zooms[slot - 1]) : 1.0;

    private static int AccentFor(AppSettings? settings, int slot) =>
        settings?.AccountAccentIndexes is { } accents && accents.Length >= slot ? LibraryRules.NormalizeAccent(accents[slot - 1]) : slot - 1;

    /// <summary>The saved profile the session layer uses. Legacy profiles keep their 1.x folder; others get their own.</summary>
    public static SavedProfile ToSavedProfile(LibraryProfile profile, string profilesRoot, Func<int, string> legacyFolder) =>
        new(profile.Id, profile.DisplayName, profile.GameId,
            new LegacyEnvironmentStorage(profile.LegacySlot is int slot
                ? legacyFolder(slot)
                : LibraryRules.LibraryProfileFolder(profilesRoot, profile.StorageKey)),
            profile.LegacySlot);
}
