using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using PokeQuad.Config;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Services.Updates;

namespace PokeQuad;

/// <summary>
/// DRIFTR 2.2.0 in-app updates. Discovery is the existing GitHub stable-release check; a release that carries a
/// valid signed manifest can then be downloaded in the background and installed in place, only after the user
/// explicitly confirms closing DRIFTR (and every open session). Nothing is forced, and the owner preview never
/// discovers or installs public updates.
/// </summary>
public partial class MainWindow
{
    private UpdateService? _updateService;
    private UpdateOffer? _updateOffer;
    private UpdateDialog? _updateDialog;
    private UpdateView? _updateView;
    private CancellationTokenSource? _updateDownloadCancellation;
    private PreparedInstall? _pendingInstall;

    private UpdateService? Updates => AppConfig.IsOwnerPreview ? null : _updateService ??= new UpdateService(new UpdateFolder(AppConfig.AppDataDirectory));

    private bool UpdateWorkInProgress => _updateView?.Phase is UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Ready or UpdatePhase.Confirm;

    /// <summary>Called with a newer stable release from the release check.</summary>
    private async Task OfferUpdateAsync(UpdateCheckResult result, bool isManual)
    {
        if (Updates is not { } updates || result.Update is null) return;
        if (UpdateWorkInProgress) { ShowUpdateDialog(activate: isManual); return; }
        UpdateOffer offer = await updates.PrepareOfferAsync(result.CurrentVersion, result.Update, _updateCheckCancellation.Token);
        if (_shutdownStarted) return;
        _updateOffer = offer;
        if (offer.CanInstall && updates.HasVerifiedDownload(offer.Manifest!))
            SetUpdateView(ReadyView(offer));
        else if (offer.CanInstall)
            SetUpdateView(new UpdateView(UpdatePhase.Offer, offer.CurrentVersion.ToString(), offer.Version.ToString(), offer.Manifest!.InstallerSize,
                offer.Manifest.Notes.English, offer.Manifest.Notes.Portuguese, DetailKey: "update.background", NoticeKey: "update.trust"));
        else
            SetUpdateView(new UpdateView(UpdatePhase.Manual, offer.CurrentVersion.ToString(), offer.Version.ToString(),
                DetailKey: ManualDetailKey(offer.ManualReason)));
        ShowUpdateDialog(activate: true);
    }

    private static string ManualDetailKey(string? reason) => reason switch
    {
        "not-installed" => "update.manual.not-installed",
        "no-manifest" => "update.manual.no-manifest",
        "manifest-unavailable" => "update.manual.unavailable",
        _ => "update.manual.unverified",
    };

    private static UpdateView ReadyView(UpdateOffer offer, string? noticeKey = "update.trust", bool warning = false) =>
        new(UpdatePhase.Ready, offer.CurrentVersion.ToString(), offer.Version.ToString(), offer.Manifest!.InstallerSize,
            offer.Manifest.Notes.English, offer.Manifest.Notes.Portuguese, offer.Manifest.InstallerSize, "update.readyDetail", noticeKey, warning);

    private void SetUpdateView(UpdateView view)
    {
        _updateView = view;
        _updateDialog?.Render(view);
    }

    private void ShowUpdateDialog(bool activate)
    {
        if (_updateView is null || _shutdownStarted) return;
        if (_updateDialog is null)
        {
            _updateDialog = new UpdateDialog { Owner = this, ShowActivated = activate };
            _updateDialog.PrimaryRequested += (_, _) => UpdatePrimary();
            _updateDialog.SecondaryRequested += (_, _) => UpdateSecondary();
            _updateDialog.ReleasePageRequested += (_, _) => OpenUpdateReleasePage();
            _updateDialog.Dismissed += (_, _) => UpdateDismissed();
            _updateDialog.Closed += (_, _) => _updateDialog = null;
            _updateDialog.Render(_updateView);
            _updateDialog.Show();
        }
        else
        {
            _updateDialog.Render(_updateView);
            if (activate) _updateDialog.Activate();
        }
    }

    private void UpdatePrimary()
    {
        switch (_updateView?.Phase)
        {
            case UpdatePhase.Offer:
            case UpdatePhase.Failed when _updateOffer?.CanInstall == true:
                _ = DownloadUpdateAsync();
                break;
            case UpdatePhase.Manual:
            case UpdatePhase.NotInstalled:
                OpenUpdateReleasePage();
                break;
            case UpdatePhase.Ready:
                RequestUpdateInstall();
                break;
            case UpdatePhase.Confirm:
                ConfirmUpdateInstall();
                break;
            default: // Downloading/Verifying: Hide (the download continues); Installed/Failed: Close
                CloseUpdateDialog();
                break;
        }
    }

    private void UpdateSecondary()
    {
        switch (_updateView?.Phase)
        {
            case UpdatePhase.Offer:
            case UpdatePhase.Manual:
                CloseUpdateDialog(); // remind me later (see UpdateDismissed)
                break;
            case UpdatePhase.Downloading:
                _updateDownloadCancellation?.Cancel();
                break;
            case UpdatePhase.Confirm:
                if (_updateOffer is not null) SetUpdateView(ReadyView(_updateOffer));
                break;
            default: // Ready: Later (the verified file is kept and offered again); Failed/NotInstalled: Close
                CloseUpdateDialog();
                break;
        }
    }

    /// <summary>
    /// Every way the dialog closes ends here. Closing never cancels a download (Downloading/Verifying continue in the
    /// background) and never discards a verified installer (Ready is offered again).
    /// </summary>
    private void UpdateDismissed()
    {
        _updateDialog = null;
        switch (_updateView?.Phase)
        {
            case UpdatePhase.Offer:
            case UpdatePhase.Manual:
                RemindAboutUpdateLater();
                _updateView = null;
                break;
            case UpdatePhase.Confirm when _updateOffer is not null:
                _updateView = ReadyView(_updateOffer);
                break;
            case UpdatePhase.Failed:
            case UpdatePhase.Installed:
            case UpdatePhase.NotInstalled:
                _updateView = null;
                break;
        }
    }

    private void CloseUpdateDialog() => _updateDialog?.Close();

    private void RemindAboutUpdateLater()
    {
        _settings.UpdateRemindAfterUtc = DateTimeOffset.UtcNow + UpdateChecker.ReminderDelay;
        _settingsService.Save(_settings);
    }

    private void OpenUpdateReleasePage()
    {
        Uri? page = _updateOffer?.ReleasePage;
        if (page is not null && UpdateChecker.IsOfficialReleaseUrl(page))
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
    }

    private async Task DownloadUpdateAsync()
    {
        if (Updates is not { } updates || _updateOffer is not { CanInstall: true } offer || _updateDownloadCancellation is not null) return;
        VerifiedUpdateManifest manifest = offer.Manifest!;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_updateCheckCancellation.Token);
        _updateDownloadCancellation = cancellation;
        UpdateView downloading = new(UpdatePhase.Downloading, offer.CurrentVersion.ToString(), offer.Version.ToString(), manifest.InstallerSize,
            manifest.Notes.English, manifest.Notes.Portuguese, 0, "update.background");
        SetUpdateView(downloading);
        long lastShown = -1;
        var progress = new Progress<long>(received =>
        {
            // About two hundred visible steps at most; the dialog may be hidden (the download continues).
            if (_updateView?.Phase != UpdatePhase.Downloading || received - lastShown < manifest.InstallerSize / 200 && received != manifest.InstallerSize) return;
            lastShown = received;
            SetUpdateView(downloading with { Received = received });
        });
        try
        {
            // HttpClient I/O and hashing run off the UI thread; browser sessions are never paused for the download.
            await Task.Run(() => updates.DownloadAsync(offer, progress, cancellation.Token), cancellation.Token);
            if (_shutdownStarted) return;
            SetUpdateView(downloading with { Phase = UpdatePhase.Verifying, Received = manifest.InstallerSize });
            bool verified = await Task.Run(() => updates.HasVerifiedDownload(manifest));
            if (_shutdownStarted) return;
            SetUpdateView(verified ? ReadyView(offer) : FailedView(offer, "update.failed.verify"));
            ShowUpdateDialog(activate: false);
        }
        catch (OperationCanceledException)
        {
            if (!_shutdownStarted) SetUpdateView(downloading with { Phase = UpdatePhase.Offer, Received = 0, NoticeKey = "update.trust" });
        }
        catch (UpdateDownloadException error)
        {
            if (!_shutdownStarted) { SetUpdateView(FailedView(offer, FailureKey(error.Reason))); ShowUpdateDialog(activate: false); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_shutdownStarted) { SetUpdateView(FailedView(offer, "update.failed.generic")); ShowUpdateDialog(activate: false); }
        }
        finally
        {
            _updateDownloadCancellation = null;
            cancellation.Dispose();
        }
    }

    private static UpdateView FailedView(UpdateOffer offer, string detailKey) =>
        new(UpdatePhase.Failed, offer.CurrentVersion.ToString(), offer.Version.ToString(), offer.Manifest?.InstallerSize,
            DetailKey: detailKey);

    internal static string FailureKey(string reason) => reason switch
    {
        "download-hash-mismatch" or "download-size-mismatch" or "download-substituted" or "download-too-large" => "update.failed.verify",
        "download-disk-space" => "update.failed.disk",
        "download-folder" or "download-name" => "update.failed.folder",
        "download-network" or "download-timeout" or "download-stalled" or "download-http" or "download-io" => "update.failed.network",
        _ => "update.failed.generic",
    };

    private void RequestUpdateInstall()
    {
        if (_updateOffer is not { CanInstall: true } offer) return;
        if (UpdateInstallLocation.OtherInstancesOfThisInstallation() > 0)
        {
            SetUpdateView(ReadyView(offer, "update.otherWindows", warning: true));
            return;
        }
        SetUpdateView(ReadyView(offer, "update.trust") with
        {
            Phase = UpdatePhase.Confirm,
            OpenSessions = _sessionServices.Sessions.ActiveCount,
            NoticeKey = "update.trust",
        });
    }

    /// <summary>
    /// The user confirmed: verify again from a handle that stays open, record the pending update, then close DRIFTR
    /// through its normal shutdown (sessions saved and stopped). The installer starts at the very end of shutdown.
    /// </summary>
    private void ConfirmUpdateInstall()
    {
        if (Updates is not { } updates || _updateOffer is not { CanInstall: true } offer || _shutdownStarted) return;
        if (UpdateInstallLocation.OtherInstancesOfThisInstallation() > 0)
        {
            SetUpdateView(ReadyView(offer, "update.otherWindows", warning: true));
            return;
        }
        try
        {
            _pendingInstall = updates.PrepareInstall(offer);
        }
        catch (Exception error) when (error is UpdateDownloadException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetUpdateView(FailedView(offer, error is UpdateDownloadException download ? FailureKey(download.Reason) : "update.failed.generic"));
            return;
        }
        CloseUpdateDialog();
        Close();
    }

    /// <summary>Runs at the end of <see cref="Window_Closing"/>, after every session has been stopped.</summary>
    private void LaunchPendingUpdate()
    {
        if (_pendingInstall is not { } install || _updateOffer?.Manifest is not { } manifest) return;
        _pendingInstall = null;
        try
        {
            UpdateService.Launch(install, manifest);
        }
        catch (Exception error) when (error is UpdateDownloadException or Win32Exception or IOException or InvalidOperationException)
        {
            // Includes the user declining SmartScreen. Nothing was changed: reopen DRIFTR.
            if (Updates is { } updates) PendingUpdateStore.Clear(updates.Folder);
            MessageBox.Show(UiText.Instance["update.failed.launch"], UiText.Instance["update.window"], MessageBoxButton.OK, MessageBoxImage.Warning);
            try
            {
                if (Environment.ProcessPath is string self)
                    Process.Start(new ProcessStartInfo(self) { UseShellExecute = false, ArgumentList = { App.AfterUpdateArgument } });
            }
            catch (Exception relaunch) when (relaunch is Win32Exception or InvalidOperationException) { }
        }
        finally
        {
            install.Dispose();
        }
    }

    /// <summary>At startup: report the result of an update this installation started, then remove old downloads.</summary>
    private void ReportPendingUpdate()
    {
        if (Updates is not { } updates) return;
        if (!SemanticVersion.TryParse(UpdateChecker.CurrentVersionText, out SemanticVersion? current)) return;
        (PendingUpdateOutcome outcome, PendingUpdate? pending) = PendingUpdateStore.Consume(updates.Folder, current!, DateTimeOffset.UtcNow);
        if (outcome == PendingUpdateOutcome.Installed)
        {
            updates.Folder.CleanUp(keepFileName: null, DateTimeOffset.UtcNow);
            _settings.UpdateRemindAfterUtc = null;
            _settingsService.Save(_settings);
            SetUpdateView(new UpdateView(UpdatePhase.Installed, pending!.FromVersion, current!.ToString(), DetailKey: "update.installedDetail"));
            ShowUpdateDialog(activate: true);
        }
        else if (outcome == PendingUpdateOutcome.NotInstalled)
        {
            _updateOffer = new UpdateOffer(current!, SemanticVersion.TryParse(pending!.ToVersion, out SemanticVersion? target) ? target! : current!,
                new Uri($"https://github.com/{AppConfig.UpdateOwner}/{AppConfig.UpdateRepository}/releases/tag/v{pending.ToVersion}"), null, null, "not-installed");
            SetUpdateView(new UpdateView(UpdatePhase.NotInstalled, current!.ToString(), pending.ToVersion));
            ShowUpdateDialog(activate: true);
        }
        else
        {
            updates.Folder.CleanUp(keepFileName: null, DateTimeOffset.UtcNow);
        }
    }
}
