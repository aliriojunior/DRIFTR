using System.IO;
using System.Net.Http;
using PokeQuad.Models;

namespace PokeQuad.Services.Updates;

/// <summary>What DRIFTR can offer for a newer stable release.</summary>
public sealed record UpdateOffer(
    SemanticVersion CurrentVersion,
    SemanticVersion Version,
    Uri ReleasePage,
    VerifiedUpdateManifest? Manifest,
    ReleaseAsset? Installer,
    string? ManualReason)
{
    /// <summary>True when the signed manifest verified and this copy can be upgraded in place.</summary>
    public bool CanInstall => Manifest is not null && Installer is not null && ManualReason is null;
}

/// <summary>An installer that passed verification, held open until the installer process starts.</summary>
public sealed class PreparedInstall(FileStream handle, string installerPath, string logPath, SemanticVersion version) : IDisposable
{
    public FileStream Handle { get; } = handle;
    public string InstallerPath { get; } = installerPath;
    public string LogPath { get; } = logPath;
    public SemanticVersion Version { get; } = version;
    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// Release discovery → signed-manifest verification → download → install preparation. Nothing here runs a file
/// that has not just been verified against the signed manifest, and no input from the network chooses a path.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly UpdateEndpoint _endpoint;
    private readonly IReadOnlyDictionary<string, byte[]> _trustedKeys;
    private readonly UpdateDownloader _downloader;
    private readonly Func<bool> _supportsInPlaceUpdate;

    public UpdateService(UpdateFolder folder, UpdateEndpoint? endpoint = null, IReadOnlyDictionary<string, byte[]>? trustedKeys = null,
        UpdateDownloader? downloader = null, Func<bool>? supportsInPlaceUpdate = null)
    {
        Folder = folder;
        _endpoint = endpoint ?? UpdateEndpoint.Current;
        _trustedKeys = trustedKeys ?? UpdateTrust.Current;
        _downloader = downloader ?? new UpdateDownloader(_endpoint.Policy);
        _supportsInPlaceUpdate = supportsInPlaceUpdate ?? UpdateInstallLocation.SupportsInPlaceUpdate;
    }

    public UpdateFolder Folder { get; }

    /// <summary>The two assets a release must carry for automatic installation, each exactly once at its exact URL.</summary>
    public static (ReleaseAsset Installer, ReleaseAsset Manifest)? SelectAssets(AvailableUpdate update, UpdateEndpoint endpoint)
    {
        if (update.Assets is null || update.TagName != $"v{update.Version}" || update.Version.IsPrerelease) return null;
        ReleaseAsset? Pick(string name, long maxBytes)
        {
            ReleaseAsset[] matches = update.Assets.Where(asset => string.Equals(asset.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) return null;
            ReleaseAsset asset = matches[0];
            return asset.Name == name && asset.State == "uploaded" && asset.Size > 0 && asset.Size <= maxBytes &&
                   asset.DownloadUrl == endpoint.ExpectedAssetUri(update.TagName, name) && endpoint.Policy.IsAllowed(asset.DownloadUrl)
                ? asset : null;
        }
        ReleaseAsset? installer = Pick(UpdateManifest.InstallerNameFor(update.Version), UpdateManifest.MaxInstallerBytes);
        ReleaseAsset? manifest = Pick(UpdateManifest.AssetName, UpdateManifest.MaxDocumentBytes);
        return installer is null || manifest is null ? null : (installer, manifest);
    }

    /// <summary>Turns a discovered release into an offer; automatic installation only after the manifest verifies.</summary>
    public async Task<UpdateOffer> PrepareOfferAsync(SemanticVersion current, AvailableUpdate update, CancellationToken cancellationToken)
    {
        if (!_supportsInPlaceUpdate()) return Manual("not-installed");
        if (SelectAssets(update, _endpoint) is not { } assets) return Manual("no-manifest");
        (ReleaseAsset installer, ReleaseAsset manifestAsset) = assets;
        try
        {
            byte[] document = await _downloader.DownloadSmallAsync(manifestAsset.DownloadUrl, UpdateManifest.MaxDocumentBytes, cancellationToken)
                .ConfigureAwait(false);
            VerifiedUpdateManifest manifest = UpdateManifest.Verify(document, _trustedKeys, UpdateEndpoint.Repository);
            if (manifest.Version.CompareTo(update.Version) != 0 || manifest.Tag != update.TagName)
                throw new UpdateVerificationException("manifest-release-mismatch");
            if (manifest.InstallerName != installer.Name || manifest.InstallerSize != installer.Size)
                throw new UpdateVerificationException("manifest-asset-mismatch");
            if (manifest.Version.CompareTo(current) <= 0) throw new UpdateVerificationException("manifest-downgrade");
            return new UpdateOffer(current, update.Version, update.ReleasePage, manifest, installer, null);
        }
        catch (UpdateVerificationException error)
        {
            return Manual(error.Reason);
        }
        catch (UpdateDownloadException)
        {
            return Manual("manifest-unavailable");
        }
        catch (HttpRequestException)
        {
            return Manual("manifest-unavailable");
        }
        catch (IOException)
        {
            return Manual("manifest-unavailable");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Manual("manifest-unavailable");
        }

        UpdateOffer Manual(string reason) => new(current, update.Version, update.ReleasePage, null, null, reason);
    }

    /// <summary>The verified installer already on disk from an earlier download, if any.</summary>
    public bool HasVerifiedDownload(VerifiedUpdateManifest manifest)
    {
        try
        {
            using FileStream stream = Folder.OpenVerified(manifest.InstallerName, manifest.InstallerSize, manifest.InstallerSha256);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UpdateDownloadException)
        {
            return false;
        }
    }

    public async Task DownloadAsync(UpdateOffer offer, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (!offer.CanInstall) throw new InvalidOperationException("This update cannot be installed automatically.");
        VerifiedUpdateManifest manifest = offer.Manifest!;
        Folder.CleanUp(manifest.InstallerName, DateTimeOffset.UtcNow);
        if (HasVerifiedDownload(manifest)) { progress?.Report(manifest.InstallerSize); return; }
        await _downloader.DownloadInstallerAsync(offer.Installer!.DownloadUrl, Folder, manifest.InstallerName, manifest.InstallerSize,
            manifest.InstallerSha256, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Verifies the downloaded installer again from a handle that stays open, and records the pending update.</summary>
    public PreparedInstall PrepareInstall(UpdateOffer offer)
    {
        if (!offer.CanInstall || !_supportsInPlaceUpdate()) throw new InvalidOperationException("This update cannot be installed automatically.");
        VerifiedUpdateManifest manifest = offer.Manifest!;
        FileStream handle = Folder.OpenVerified(manifest.InstallerName, manifest.InstallerSize, manifest.InstallerSha256);
        string logName = UpdateFolder.InstallLogName(manifest.Version);
        PendingUpdateStore.Write(Folder, new PendingUpdate(offer.CurrentVersion.ToString(), manifest.Version.ToString(), DateTimeOffset.UtcNow, logName));
        return new PreparedInstall(handle, Folder.PathFor(manifest.InstallerName), Folder.PathFor(logName), manifest.Version);
    }

    /// <summary>
    /// Final check immediately before execution (after DRIFTR has closed its sessions): the same handle is re-read
    /// in full, then the installer is started while the handle still denies writes and deletion.
    /// </summary>
    public static void Launch(PreparedInstall install, VerifiedUpdateManifest manifest)
    {
        install.Handle.Position = 0;
        byte[] actual = System.Security.Cryptography.SHA256.HashData(install.Handle);
        if (install.Handle.Length != manifest.InstallerSize ||
            !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, manifest.InstallerSha256))
            throw new UpdateDownloadException("download-substituted");
        UpdateLauncher.Launch(install.Handle, install.InstallerPath, install.LogPath);
    }

    public void Dispose() => _downloader.Dispose();
}
