using System.IO;
using System.Security.Cryptography;
using PokeQuad.Models;

namespace PokeQuad.Services.Updates;

/// <summary>
/// The private download folder, <c>%LOCALAPPDATA%\DRIFTR\Updates</c>. Every component from the data root down must be
/// a real directory (no junction, symbolic link or other reparse point), file names are fixed by the updater and
/// never taken from the network, and an installer is executed only through <see cref="OpenVerified"/>.
/// </summary>
public sealed class UpdateFolder(string dataRoot)
{
    public const string FolderName = "Updates";
    private static readonly TimeSpan LogRetention = TimeSpan.FromDays(30);

    public string Root { get; } = Path.GetFullPath(dataRoot);
    public string Directory => Path.Combine(Root, FolderName);

    public string PathFor(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.Contains(':') || fileName.Trim('.', ' ').Length == 0 || fileName != fileName.TrimEnd('.', ' '))
            throw new UpdateDownloadException("download-name");
        string path = Path.GetFullPath(Path.Combine(Directory, fileName));
        if (!string.Equals(Path.GetDirectoryName(path), Directory, StringComparison.OrdinalIgnoreCase))
            throw new UpdateDownloadException("download-name");
        return path;
    }

    public void EnsureSafe()
    {
        System.IO.Directory.CreateDirectory(Directory);
        // The data root and the Updates folder must be ordinary directories; the root's ancestors are the user's
        // profile, which DRIFTR already trusts for all of its data.
        foreach (string path in new[] { Root, Directory })
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UpdateDownloadException("download-folder");
        }
    }

    public void RequireFreeSpace(long bytes)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Directory)!);
            if (drive.AvailableFreeSpace < bytes + 64L * 1024 * 1024) throw new UpdateDownloadException("download-disk-space");
        }
        catch (ArgumentException) { /* not a local drive letter; the write itself reports a full disk */ }
    }

    public void RequireRegularFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Attributes.HasFlag(FileAttributes.Directory))
            throw new UpdateDownloadException("download-substituted");
    }

    /// <summary>Deletes a file or a reparse point itself (never its target). Directories are left alone.</summary>
    public void DeleteFileIfPresent(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            if (info.Attributes.HasFlag(FileAttributes.Directory)) return;
            if (info.Attributes.HasFlag(FileAttributes.ReadOnly)) info.Attributes &= ~FileAttributes.ReadOnly;
            info.Delete();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>
    /// Opens the installer for execution: regular file, exact size and SHA-256 read from the same handle, which denies
    /// writes, renames and deletion until the caller disposes it (after the installer process has started).
    /// </summary>
    public FileStream OpenVerified(string fileName, long size, byte[] sha256)
    {
        EnsureSafe();
        string path = PathFor(fileName);
        RequireRegularFile(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        try
        {
            RequireRegularFile(path);
            if (stream.Length != size) throw new UpdateDownloadException("download-substituted");
            byte[] actual = SHA256.HashData(stream);
            if (!CryptographicOperations.FixedTimeEquals(actual, sha256)) throw new UpdateDownloadException("download-substituted");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Removes interrupted downloads, installers that are not <paramref name="keepFileName"/> and old install logs.
    /// Only plain files directly inside the folder are touched; subfolders and reparse points' targets never are.
    /// </summary>
    public int CleanUp(string? keepFileName, DateTimeOffset nowUtc)
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        try { EnsureSafe(); }
        catch (UpdateDownloadException) { return 0; }
        int removed = 0;
        foreach (string path in System.IO.Directory.EnumerateFiles(Directory))
        {
            string name = Path.GetFileName(path);
            bool stale = name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
                         (name.StartsWith("DRIFTR-Setup-", StringComparison.OrdinalIgnoreCase) &&
                          name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase)) ||
                         (name.StartsWith("install-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) &&
                          nowUtc - File.GetLastWriteTimeUtc(path) > LogRetention);
            if (!stale) continue;
            try { DeleteFileIfPresent(path); removed++; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    public static string InstallLogName(SemanticVersion version) => $"install-{version}.log";
}
