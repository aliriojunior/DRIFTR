#if DRIFTR_UPDATER_E2E
using System.IO;
using PokeQuad.Config;
using PokeQuad.Models;

namespace PokeQuad.Services.Updates;

/// <summary>
/// Headless driver for tools/updater-e2e. Compiled only with -p:DriftrUpdaterE2E=true; it is the whole program in that
/// build (no window, no sign-in, no browser), and it refuses to run without its isolated data root and result file, so
/// a harness build started any other way exits without touching any data.
///
/// One run per process: either it reports the outcome of the update a previous run started (after the installer
/// relaunched it), or it checks the loopback feed, downloads, verifies and starts the installer through exactly the
/// product code paths (<see cref="UpdateService"/>, <see cref="UpdateFolder"/>, <see cref="UpdateLauncher"/>).
/// </summary>
internal static class UpdaterE2EHarness
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? resultPath = Environment.GetEnvironmentVariable("DRIFTR_UPDATE_E2E_RESULT");
        string? dataRoot = Environment.GetEnvironmentVariable("DRIFTR_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(resultPath) || !Path.IsPathFullyQualified(resultPath) || string.IsNullOrWhiteSpace(dataRoot) ||
            !string.Equals(Path.GetFullPath(dataRoot), AppConfig.AppDataDirectory, StringComparison.OrdinalIgnoreCase))
            return 3;
        var lines = new List<string>
        {
            "---",
            $"version={UpdateChecker.CurrentVersionText}",
            $"pid={Environment.ProcessId}",
            $"args={string.Join(' ', args)}",
            $"base={AppContext.BaseDirectory}",
        };
        int code = 0;
        try
        {
            SemanticVersion.TryParse(UpdateChecker.CurrentVersionText, out SemanticVersion? current);
            var folder = new UpdateFolder(AppConfig.AppDataDirectory);
            (PendingUpdateOutcome outcome, PendingUpdate? pending) = PendingUpdateStore.Consume(folder, current!, DateTimeOffset.UtcNow);
            lines.Add($"pending={outcome}");
            if (outcome != PendingUpdateOutcome.None)
            {
                lines.Add($"pending-from={pending!.FromVersion}");
                lines.Add($"pending-to={pending.ToVersion}");
                folder.CleanUp(keepFileName: null, DateTimeOffset.UtcNow);
                lines.Add($"updates-folder={string.Join(',', Directory.EnumerateFiles(folder.Directory).Select(Path.GetFileName).Order())}");
                return code;
            }

            using var provider = new GitHubReleaseMetadataProvider(releasesApi: UpdateEndpoint.Current.ReleasesApi);
            UpdateCheckResult check = await new UpdateChecker(provider).CheckAsync();
            lines.Add($"check={check.Status}");
            if (check.Update is null) return code;
            lines.Add($"available={check.Update.Version}");
            using var service = new UpdateService(folder);
            UpdateOffer offer = await service.PrepareOfferAsync(current!, check.Update, CancellationToken.None);
            lines.Add($"offer={(offer.CanInstall ? "install" : offer.ManualReason)}");
            if (!offer.CanInstall) return code;
            try
            {
                await service.DownloadAsync(offer, null, CancellationToken.None);
            }
            catch (UpdateDownloadException error)
            {
                lines.Add($"download={error.Reason}");
                lines.Add($"updates-folder={string.Join(',', Directory.EnumerateFiles(folder.Directory).Select(Path.GetFileName).Order())}");
                return code;
            }
            lines.Add("download=verified");
            string installer = folder.PathFor(offer.Manifest!.InstallerName);
            string zone = installer + ":Zone.Identifier";
            lines.Add($"zone={(File.Exists(zone) && File.ReadAllText(zone).Contains("ZoneId=3", StringComparison.Ordinal) ? "internet" : "missing")}");
            if (Environment.GetEnvironmentVariable("DRIFTR_UPDATE_E2E_UNATTENDED") == "1")
            {
                // Unattended harness runs only: SmartScreen would stop for a click on this locally built, unsigned
                // installer. The product never does this; the attended run (and every real update) keeps the mark.
                File.Delete(zone);
                lines.Add("zone-after=removed-by-harness-for-unattended-run");
            }
            using PreparedInstall install = service.PrepareInstall(offer);
            UpdateService.Launch(install, offer.Manifest);
            lines.Add("launch=started");
            return code;
        }
        catch (Exception error)
        {
            lines.Add($"error={error.GetType().Name}: {error.Message}");
            return code = 1;
        }
        finally
        {
            File.AppendAllLines(resultPath, lines);
        }
    }
}
#endif
