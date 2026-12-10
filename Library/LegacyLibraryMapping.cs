using PokeQuad.Models;
using PokeQuad.Sessions;

namespace PokeQuad.Library;

/// <summary>
/// Represents the DRIFTR 1.x accounts inside the library without touching them. Account1-4 become saved profiles
/// <c>legacy-account-1..4</c> in the built-in game. Their browser data stays exactly where 1.x keeps it
/// (<c>Profiles\Account1..4</c>): nothing is moved, renamed, copied, opened or deleted. Names, zoom and accent come
/// from the existing settings.json. The mapping only ever adds missing entries; it never removes one.
/// </summary>
public static class LegacyLibraryMapping
{
    public const string BuiltInGameName = "Main game";

    public static GameLibrarySnapshot CreateInitial(AppSettings? settings) =>
        EnsureCompatible(new GameLibrarySnapshot([], [], LibraryPreferences.Default), settings);

    /// <summary>Adds the built-in game and any missing 1.x account. Existing entries, names and order are kept.</summary>
    public static GameLibrarySnapshot EnsureCompatible(GameLibrarySnapshot snapshot, AppSettings? settings)
    {
        var games = snapshot.Games.ToList();
        var profiles = snapshot.Profiles.ToList();
        if (!games.Any(game => game.Id == LibraryRules.BuiltInGameId))
        {
            foreach (LibraryGame game in games.ToArray()) games[games.IndexOf(game)] = game with { Order = game.Order + 1 };
            games.Insert(0, new LibraryGame(LibraryRules.BuiltInGameId, BuiltInGameName, null, 0, 0, true));
        }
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
