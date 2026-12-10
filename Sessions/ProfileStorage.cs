using System.IO;

namespace PokeQuad.Sessions;

/// <summary>
/// Where a saved profile's browser data lives. Two layouts exist:
/// <list type="bullet">
/// <item><see cref="LegacyEnvironmentStorage"/>: one user-data folder and one CoreWebView2Environment per
/// profile, using the folder's default profile. This is how DRIFTR 1.x stores Account1-4 and is the only
/// layout the application uses in Phase 1.</item>
/// <item><see cref="SharedEnvironmentStorage"/>: one user-data folder (one browser process group) shared
/// by several named WebView2 profiles (CoreWebView2ControllerOptions.ProfileName). Several groups may exist.
/// Defined for experiments and later phases; nothing migrates existing data into it.</item>
/// </list>
/// </summary>
public abstract record ProfileStorage
{
    /// <summary>The user-data folder passed to CoreWebView2Environment.CreateAsync.</summary>
    public abstract string UserDataFolder { get; }

    /// <summary>The WebView2 profile name inside the folder, or null for the folder's default profile.</summary>
    public abstract string? ProfileName { get; }

    /// <summary>Environments are pooled by this key: equal keys share one CoreWebView2Environment.</summary>
    public string EnvironmentKey => NormalizeFolder(UserDataFolder);

    /// <summary>Two storages with the same identity would open the same cookies and storage.</summary>
    public string StorageIdentity => $"{EnvironmentKey}|{(ProfileName ?? string.Empty).ToUpperInvariant()}";

    internal static string NormalizeFolder(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant();

    internal static string RequireFolder(string folder, string parameter)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            throw new ArgumentException("A user-data folder must be an absolute path.", parameter);
        return Path.GetFullPath(folder);
    }
}

public sealed record LegacyEnvironmentStorage : ProfileStorage
{
    public LegacyEnvironmentStorage(string userDataFolder) =>
        UserDataFolder = RequireFolder(userDataFolder, nameof(userDataFolder));

    public override string UserDataFolder { get; }
    public override string? ProfileName => null;
}

public sealed record SharedEnvironmentStorage : ProfileStorage
{
    public SharedEnvironmentStorage(string groupId, string groupUserDataFolder, string profileName)
    {
        if (string.IsNullOrWhiteSpace(groupId) || groupId.Length > 64 || !groupId.All(IsSafeNameChar))
            throw new ArgumentException("A group id is 1-64 ASCII letters, digits, '-' or '_'.", nameof(groupId));
        // WebView2 accepts a wider set (and compares names case-insensitively); DRIFTR uses a strict subset.
        if (string.IsNullOrWhiteSpace(profileName) || profileName.Length > 64 || !profileName.All(IsSafeNameChar))
            throw new ArgumentException("A WebView2 profile name is 1-64 ASCII letters, digits, '-' or '_'.", nameof(profileName));
        GroupId = groupId;
        UserDataFolder = RequireFolder(groupUserDataFolder, nameof(groupUserDataFolder));
        ProfileName = profileName;
    }

    public string GroupId { get; }
    public override string UserDataFolder { get; }
    public override string? ProfileName { get; }

    private static bool IsSafeNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
}
