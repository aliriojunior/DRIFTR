using System.Globalization;
using System.IO;

namespace PokeQuad.Library;

/// <summary>Validation for everything the user types into the library. User input is never trusted.</summary>
public static class LibraryRules
{
    public const int MaxNameLength = 40;
    public const int MaxUrlLength = 2048;
    public const int ColorCount = 8;
    public const string BuiltInGameId = Sessions.GameDefinition.DefaultId;

    /// <summary>Stable ids: lowercase ASCII letters, digits and '-', 3-64 characters, starting with a letter or digit.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: >= 3 and <= 64 } && char.IsAsciiLetterLower(id[0]) | char.IsAsciiDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static string NewGameId() => "g-" + Guid.NewGuid().ToString("N");
    public static string NewProfileId() => "p-" + Guid.NewGuid().ToString("N");

    public static string LegacyStorageKey(int slot) => $"legacy-{slot}";

    public static bool IsValidStorageKey(string? key, int? legacySlot) =>
        legacySlot is int slot
            ? key == LegacyStorageKey(slot)
            : IsValidId(key) && !key!.StartsWith("legacy-", StringComparison.Ordinal) && !IsReservedDeviceName(key);

    // Windows device names cannot be used as folder names (Library\con would refer to the console device).
    private static bool IsReservedDeviceName(string key) =>
        key is "con" or "prn" or "aux" or "nul" ||
        (key.Length == 4 && (key.StartsWith("com", StringComparison.Ordinal) || key.StartsWith("lpt", StringComparison.Ordinal)) && char.IsDigit(key[3]));

    /// <summary>
    /// A display name: trimmed, 1-40 characters, no control characters and no bidirectional overrides (which can
    /// make one name look like another).
    /// </summary>
    public static bool TryNormalizeName(string? input, out string name, out string error)
    {
        name = (input ?? string.Empty).Trim();
        error = string.Empty;
        if (name.Length == 0) { error = "Enter a name."; return false; }
        if (new StringInfo(name).LengthInTextElements > MaxNameLength || name.Length > MaxNameLength * 2)
        {
            error = $"Use at most {MaxNameLength} characters.";
            return false;
        }
        foreach (char c in name)
        {
            if (char.IsControl(c) || c is '‪' or '‫' or '‬' or '‭' or '‮' ||
                c is >= '⁦' and <= '⁩' || c is '‎' or '‏' or '﻿')
            {
                error = "The name contains characters that cannot be used.";
                return false;
            }
        }
        return true;
    }

    public static string NormalizeNameOrThrow(string? input) =>
        TryNormalizeName(input, out string name, out string error) ? name : throw new LibraryException(LibraryErrorCode.InvalidName, error);

    /// <summary>
    /// A game start URL: absolute http or https only, with a host and without embedded credentials. "example.com"
    /// becomes "https://example.com/". Every other scheme (javascript, file, data, ms-*, custom protocol handlers)
    /// is refused, so a library entry can never run a command or open a local file.
    /// </summary>
    public static bool TryNormalizeUrl(string? input, out string url, out string error)
    {
        url = string.Empty;
        error = string.Empty;
        string value = (input ?? string.Empty).Trim();
        if (value.Length == 0) { error = "Enter the game's web address."; return false; }
        if (value.Length > MaxUrlLength) { error = "The address is too long."; return false; }
        if (value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) { error = "The address cannot contain spaces or control characters."; return false; }
        if (!value.Contains("://", StringComparison.Ordinal) && !LooksLikeScheme(value)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            error = "Enter a full web address, for example https://example.com/play.";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            error = "Only http and https web addresses can be used.";
            return false;
        }
        if (string.IsNullOrEmpty(uri.Host) || uri.HostNameType == UriHostNameType.Unknown)
        {
            error = "The address needs a host name.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Do not put a user name or password in the address.";
            return false;
        }
        url = uri.AbsoluteUri;
        return true;
    }

    public static string NormalizeUrlOrThrow(string? input) =>
        TryNormalizeUrl(input, out string url, out string error) ? url : throw new LibraryException(LibraryErrorCode.InvalidUrl, error);

    // "javascript:alert(1)" or "ms-settings:" have a scheme without "//"; they must be refused, not prefixed.
    private static bool LooksLikeScheme(string value)
    {
        int colon = value.IndexOf(':');
        if (colon <= 0) return false;
        string head = value[..colon];
        if (!char.IsAsciiLetter(head[0]) || !head.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) return false;
        // "localhost:8080/x" or "example.com:443": a host and port, not a scheme.
        string rest = value[(colon + 1)..];
        int end = rest.IndexOfAny(['/', '?', '#']);
        string port = end < 0 ? rest : rest[..end];
        return !(port.Length is > 0 and <= 5 && port.All(char.IsAsciiDigit));
    }

    public static double NormalizeZoom(double zoom) =>
        double.IsFinite(zoom) ? Math.Round(Math.Clamp(zoom, 0.5, 1.5), 1) : 1.0;

    public static int NormalizeAccent(int accent) => ((accent % 4) + 4) % 4;

    public static int NormalizeColor(int color) => ((color % ColorCount) + ColorCount) % ColorCount;

    /// <summary>
    /// The browser data folder of a library profile: <c>&lt;profilesRoot&gt;\Library\&lt;storageKey&gt;</c>. The key
    /// is validated and the result must stay inside the root, so no name or key can escape it.
    /// </summary>
    public static string LibraryProfileFolder(string profilesRoot, string storageKey)
    {
        if (!IsValidStorageKey(storageKey, null))
            throw new LibraryException(LibraryErrorCode.InvalidIdentifier, "The profile storage key is not valid.");
        string root = Path.GetFullPath(Path.Combine(profilesRoot, "Library"));
        string folder = Path.GetFullPath(Path.Combine(root, storageKey));
        if (!folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(folder) != storageKey)
            throw new LibraryException(LibraryErrorCode.InvalidIdentifier, "The profile storage folder would leave the profiles folder.");
        return folder;
    }
}
