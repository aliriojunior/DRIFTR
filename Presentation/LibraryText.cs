using PokeQuad.Library;

namespace PokeQuad.Presentation;

/// <summary>
/// Shows the library's validation messages (<see cref="LibraryRules"/>, which stay English for logs and exceptions)
/// in the interface language. An unknown message is shown unchanged.
/// </summary>
public static class LibraryText
{
    private static readonly (string English, string Key)[] Messages =
    [
        ("Enter a name.", "library.error.name.empty"),
        ("The name contains characters that cannot be used.", "library.error.name.chars"),
        ("Enter the game's web address.", "library.error.url.empty"),
        ("The address is too long.", "library.error.url.long"),
        ("The address cannot contain spaces or control characters.", "library.error.url.spaces"),
        ("Enter a full web address, for example https://example.com/play.", "library.error.url.invalid"),
        ("Only http and https web addresses can be used.", "library.error.url.scheme"),
        ("The address needs a host name.", "library.error.url.host"),
        ("Do not put a user name or password in the address.", "library.error.url.credentials"),
    ];

    public static string Error(string message)
    {
        if (message == $"Use at most {LibraryRules.MaxNameLength} characters.")
            return UiText.Instance.Format("library.error.name.long", LibraryRules.MaxNameLength);
        foreach ((string english, string key) in Messages)
            if (message == english) return UiText.Instance[key];
        return message;
    }
}
