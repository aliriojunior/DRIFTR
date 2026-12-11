using PokeQuad.Config;

namespace PokeQuad.Sessions;

/// <summary>
/// A browser game DRIFTR can open. Phase 1 has exactly one: the configured home URL.
/// Definitions carry no automation and no game-specific script.
/// </summary>
public sealed record GameDefinition
{
    public const string DefaultId = "default";

    private GameDefinition(string id, string displayName, Uri homeUri)
    {
        Id = id;
        DisplayName = displayName;
        HomeUri = homeUri;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public Uri HomeUri { get; }

    public static GameDefinition Create(string id, string displayName, string homeUrl, bool allowLocalFile = false)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("A game id is 1-64 ASCII letters, digits, '-' or '_'.", nameof(id));
        if (string.IsNullOrWhiteSpace(displayName)) throw new ArgumentException("A game needs a display name.", nameof(displayName));
        if (!Uri.TryCreate(homeUrl, UriKind.Absolute, out Uri? uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !(uri.Scheme is "http" or "https" || (allowLocalFile && uri.IsFile)))
            throw new ArgumentException("A game home URL must be an absolute http(s) URL without credentials.", nameof(homeUrl));
        return new GameDefinition(id, displayName.Trim(), uri);
    }

    /// <summary>
    /// The DRIFTR 1.x game (the built-in game's id and address; file URLs only in diagnostics). Kept for the session
    /// layer's compatibility; every library game brings its own address to its browser panels.
    /// </summary>
    public static GameDefinition FromAppConfig() =>
        Create(DefaultId, "Default game", AppConfig.BrowserHomeUrl, allowLocalFile: true);
}
