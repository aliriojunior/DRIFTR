using System.IO;
using PokeQuad.Resources.Policy.Experimental;

namespace PokeQuad.Resources.Policy;

/// <summary>
/// DRIFTR 2.1 public memory optimization: a browser is covered only when its profile folder lies strictly inside DRIFTR's
/// own profile tree, through real folders (no junction or symbolic link anywhere on the way). Low is allowed only while
/// <paramref name="allowsLow"/> says so (the user's explicit opt-in, re-read at every write); Normal never depends on it.
/// No server, licence or plan is involved.
/// </summary>
internal sealed class ProfileTreeMemoryAuthorization(string profilesDirectory, Func<bool> allowsLow) : IMemoryTargetAuthorization
{
    private readonly string _profiles = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilesDirectory));
    private readonly Func<bool> _allowsLow = allowsLow ?? throw new ArgumentNullException(nameof(allowsLow));

    public bool AllowsLow => _allowsLow();

    public bool Covers(string? profilePath, string? documentUrl)
    {
        if (string.IsNullOrWhiteSpace(profilePath)) return false;
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilePath));
            if (!full.StartsWith(_profiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            for (var folder = new DirectoryInfo(full); folder is not null; folder = folder.Parent)
            {
                if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (string.Equals(folder.FullName, _profiles, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
        return false;
    }
}
