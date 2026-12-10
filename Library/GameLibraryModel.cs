using System.Text.Json.Serialization;

namespace PokeQuad.Library;

/// <summary>
/// A game in the library. <see cref="StartUrl"/> is null only for the built-in game that holds the DRIFTR 1.x
/// accounts: it opens DRIFTR's configured home page, exactly as 1.x did.
/// </summary>
public sealed record LibraryGame(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("startUrl")] string? StartUrl,
    [property: JsonPropertyName("colorIndex")] int ColorIndex,
    [property: JsonPropertyName("order")] int Order,
    [property: JsonPropertyName("builtIn")] bool IsBuiltIn);

/// <summary>
/// A saved account profile. It is identity and storage only: it never holds a browser. <see cref="StorageKey"/>
/// names the browser data folder and never changes when the profile is renamed. Passwords are never stored here;
/// sign-in state lives in the profile's own WebView2 storage.
/// </summary>
public sealed record LibraryProfile(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("gameId")] string GameId,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("storageKey")] string StorageKey,
    [property: JsonPropertyName("order")] int Order,
    [property: JsonPropertyName("lastUsedUtc")] DateTimeOffset? LastUsedUtc,
    [property: JsonPropertyName("legacySlot")] int? LegacySlot,
    [property: JsonPropertyName("zoom")] double Zoom,
    [property: JsonPropertyName("accentIndex")] int AccentIndex);

public enum PerformanceMode
{
    Performance,
    Balanced,
    Conservative
}

/// <summary>
/// Prepared for the memory budget (Phase 2 policy). Stored and validated, but nothing acts on it yet: no
/// optimisation, suspension or trimming is active in Phase 3.
/// </summary>
public sealed record LibraryPreferences(
    [property: JsonPropertyName("performanceMode")] PerformanceMode PerformanceMode,
    [property: JsonPropertyName("memoryBudget")] Resources.MemoryBudgetPreset MemoryBudget,
    [property: JsonPropertyName("customBudgetMb")] int? CustomBudgetMb)
{
    public const int MinimumCustomBudgetMb = 512;
    public const int MaximumCustomBudgetMb = 262_144;

    public static LibraryPreferences Default { get; } =
        new(PerformanceMode.Balanced, Resources.MemoryBudgetPreset.Automatic, null);
}

public sealed record GameLibrarySnapshot(
    [property: JsonPropertyName("games")] IReadOnlyList<LibraryGame> Games,
    [property: JsonPropertyName("profiles")] IReadOnlyList<LibraryProfile> Profiles,
    [property: JsonPropertyName("preferences")] LibraryPreferences Preferences);

public enum LibraryErrorCode
{
    InvalidName,
    InvalidUrl,
    InvalidIdentifier,
    NotFound,
    DuplicateId,
    StorageCollision,
    BuiltInGame,
    LegacyProfile,
    ActiveSessions,
    InvalidDocument
}

public sealed class LibraryException(LibraryErrorCode code, string message) : Exception(message)
{
    public LibraryErrorCode Code { get; } = code;
}
