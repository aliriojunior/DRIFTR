using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using PokeQuad.Config;
using PokeQuad.Models;

namespace PokeQuad.Services.Updates;

/// <summary>Where this copy of DRIFTR runs from, and whether the in-place installer upgrade applies to it.</summary>
public static class UpdateInstallLocation
{
    /// <summary>The permanent Inno Setup identity of the public installer (DRIFTR.iss AppId).</summary>
    public const string InstallerAppId = "{7B167009-F34A-4CAD-829E-47310861AA48}";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + InstallerAppId + "_is1";

    /// <summary>True only when DRIFTR runs from the folder the public installer registered for this Windows user.</summary>
    public static bool IsRegisteredInstall(string? registeredLocation, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(registeredLocation)) return false;
        try
        {
            string registered = Path.TrimEndingDirectorySeparator(Path.GetFullPath(registeredLocation.Trim()));
            string running = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
            if (!string.Equals(registered, running, StringComparison.OrdinalIgnoreCase)) return false;
            // The owner preview never installs here, and the installer rejects its folders; checked again anyway.
            return !running.Contains("OwnerPreview", StringComparison.OrdinalIgnoreCase) &&
                   !File.Exists(Path.Combine(running, "DRIFTR-OwnerPreview.exe"));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static string? ReadRegisteredLocation(string uninstallKey = UninstallKey)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(uninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Automatic installation is offered only for the public build running from its registered folder.</summary>
    public static bool SupportsInPlaceUpdate()
    {
        if (AppConfig.IsOwnerPreview) return false;
#if DRIFTR_UPDATER_E2E
        // The updater end-to-end harness installs its test build under a separate installer identity, never this one.
        string? testKey = Environment.GetEnvironmentVariable("DRIFTR_UPDATE_TEST_UNINSTALL_KEY");
        return !string.IsNullOrWhiteSpace(testKey) && testKey != UninstallKey &&
               testKey.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{", StringComparison.Ordinal) &&
               IsRegisteredInstall(ReadRegisteredLocation(testKey), AppContext.BaseDirectory);
#else
        // Only the public release upgrades itself; development builds run from their build folder.
        return AppConfig.IsPublicRelease && IsRegisteredInstall(ReadRegisteredLocation(UninstallKey), AppContext.BaseDirectory);
#endif
    }

    /// <summary>Other DRIFTR processes started from the same executable (other windows of this installation).</summary>
    public static int OtherInstancesOfThisInstallation()
    {
        string? self = Environment.ProcessPath;
        if (self is null) return 0;
        int count = 0;
        int ownId = Environment.ProcessId;
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self)))
        {
            using (process)
            {
                if (process.Id == ownId) continue;
                try
                {
                    if (string.Equals(process.MainModule?.FileName, self, StringComparison.OrdinalIgnoreCase)) count++;
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    count++; // cannot inspect it: assume it is ours rather than close it unasked
                }
            }
        }
        return count;
    }
}

/// <summary>A record left before the installer starts, read at the next launch to report the outcome.</summary>
public sealed record PendingUpdate(string FromVersion, string ToVersion, DateTimeOffset StartedAtUtc, string LogFileName);

public enum PendingUpdateOutcome
{
    None,
    Installed,
    NotInstalled
}

public static class PendingUpdateStore
{
    public const string FileName = "pending-update.json";
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(14);

    public static void Write(UpdateFolder folder, PendingUpdate pending)
    {
        folder.EnsureSafe();
        string path = folder.PathFor(FileName);
        string temporary = folder.PathFor(FileName + ".tmp");
        folder.DeleteFileIfPresent(temporary);
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(pending));
        File.Move(temporary, path, overwrite: true);
    }

    public static void Clear(UpdateFolder folder)
    {
        try { folder.DeleteFileIfPresent(folder.PathFor(FileName)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Reads and removes the record: installed when this process runs the target version.</summary>
    public static (PendingUpdateOutcome Outcome, PendingUpdate? Pending) Consume(UpdateFolder folder, SemanticVersion current, DateTimeOffset nowUtc)
    {
        PendingUpdate? pending = null;
        try
        {
            string path = folder.PathFor(FileName);
            if (!File.Exists(path)) return (PendingUpdateOutcome.None, null);
            folder.RequireRegularFile(path);
            pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UpdateDownloadException) { }
        Clear(folder);
        if (pending is null || nowUtc - pending.StartedAtUtc > MaximumAge || nowUtc < pending.StartedAtUtc - TimeSpan.FromDays(1))
            return (PendingUpdateOutcome.None, null);
        if (!SemanticVersion.TryParse(pending.ToVersion, out SemanticVersion? target)) return (PendingUpdateOutcome.None, null);
        return (current.CompareTo(target) >= 0 ? PendingUpdateOutcome.Installed : PendingUpdateOutcome.NotInstalled, pending);
    }
}

/// <summary>Starts the verified installer for an in-place upgrade of the same installation.</summary>
public static class UpdateLauncher
{
    /// <summary>
    /// /SILENT shows Setup's own progress window (no wizard pages); /CLOSEAPPLICATIONS lets Setup close a DRIFTR window
    /// that is still exiting; /DRIFTRRELAUNCH=1 asks the [Run] entry to reopen DRIFTR when the upgrade succeeds. The
    /// install folder is not passed: Setup reuses the registered one (UsePreviousAppDir), keeping data where it is.
    /// </summary>
    public static string Arguments(string logPath) =>
        $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DRIFTRRELAUNCH=1 \"/LOG={logPath}\"";

    /// <summary>
    /// Launches through the Windows shell, so the Internet-zone mark, SmartScreen and any UAC prompt apply exactly as
    /// for a double-click. <paramref name="verifiedHandle"/> stays open across the start so the file cannot change.
    /// </summary>
    public static void Launch(FileStream verifiedHandle, string installerPath, string logPath)
    {
        if (!string.Equals(verifiedHandle.Name, installerPath, StringComparison.OrdinalIgnoreCase))
            throw new UpdateDownloadException("download-substituted");
        using Process? process = Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            Arguments = Arguments(logPath),
            WorkingDirectory = Path.GetDirectoryName(installerPath)!,
        });
    }
}
