using System.Windows;
using PokeQuad.Models;
using PokeQuad.Services;

namespace PokeQuad;

public partial class App : Application
{
    private LicensingApiClient? _apiClient;
    private LicenseCoordinator? _licenseCoordinator;
    private bool _switchingWindows;
#if DRIFTR_OWNER_PREVIEW
    private System.IO.FileStream? _previewLock;
#endif

    static App() => Presentation.NativeChrome.Register();

    /// <summary>Passed by the installer's [Run] entry (and by DRIFTR itself if an update could not start).</summary>
    public const string AfterUpdateArgument = "--after-update";

    private static async Task WaitForPreviousInstanceAsync()
    {
        for (int attempt = 0; attempt < 120 && Services.Updates.UpdateInstallLocation.OtherInstancesOfThisInstallation() > 0; attempt++)
            await Task.Delay(250);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
#if DRIFTR_OWNER_PREVIEW
        try { _previewLock = OwnerPreviewDataLock.Acquire(Config.AppConfig.AppDataDirectory); }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("The owner preview could not access its isolated data folder. Close any other preview and check that the folder is local.",
                "DRIFTR Owner Preview", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
#else
        if (string.Equals(Environment.GetEnvironmentVariable("DRIFTR_RUNTIME_PROBE"), "1", StringComparison.Ordinal) &&
            string.Equals(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name,
                "DRIFTR.MemoryRuntimeProbe", StringComparison.Ordinal))
            return;
        // Started by the installer after an in-app update: the previous DRIFTR process may still be finishing its exit.
        // Wait for it (bounded), so the reopened window never runs beside the closing one.
        if (e.Args.Contains(AfterUpdateArgument, StringComparer.Ordinal)) await WaitForPreviousInstanceAsync();
#if DRIFTR_UPDATER_E2E
        // The updater end-to-end harness build has no user interface and never migrates or opens user data.
        Shutdown(await Services.Updates.UpdaterE2EHarness.RunAsync(e.Args));
        return;
#pragma warning disable CS0162 // The rest of startup is intentionally unreachable in the harness build.
#endif
        DataMigrationService.MigrateLegacyDataIfNeeded();
#endif
        _apiClient = new LicensingApiClient();
        _licenseCoordinator = new LicenseCoordinator(_apiClient, new DeviceIdentityService(), new AuthSessionService());

        LicensingSession? session = null;
        string? startupMessage = null;
        try { session = await _licenseCoordinator.TryResumeAsync(); }
        catch (LicensingException exception) { startupMessage = exception.UserMessage; }
        catch (Exception) { startupMessage = "DRIFTR could not validate the saved session. Please sign in again."; }

        if (session is not null) OpenMainWindow(session);
        else ShowAuthentication(startupMessage);
    }

    private void ShowAuthentication(string? initialMessage = null)
    {
        if (_licenseCoordinator is null) { Shutdown(1); return; }
        var authWindow = new AuthWindow(_licenseCoordinator, initialMessage);
        MainWindow = authWindow;
        if (authWindow.ShowDialog() == true && authWindow.ResultSession is not null) OpenMainWindow(authWindow.ResultSession);
        else Shutdown();
    }

    private void OpenMainWindow(LicensingSession session)
    {
        var window = new MainWindow(session, _licenseCoordinator);
        window.SignOutRequested += MainWindow_SignOutRequested;
        window.SignOutEverywhereRequested += MainWindow_SignOutEverywhereRequested;
        window.DeactivateRequested += MainWindow_DeactivateRequested;
        window.Closed += MainWindow_Closed;
        MainWindow = window;
        window.Show();
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (!_switchingWindows) Shutdown();
    }

    private async void MainWindow_SignOutRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindow window || _licenseCoordinator is null) return;
        BeginAuthenticationChange(window);
        bool confirmed = await _licenseCoordinator.SignOutAsync();
        await CloseForAuthenticationAsync(window);
        ShowAuthentication(confirmed
            ? null
            : "You were signed out locally. Server-side session revocation could not be confirmed.");
    }

    private async void MainWindow_SignOutEverywhereRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindow window || _licenseCoordinator is null) return;
        BeginAuthenticationChange(window);
        try
        {
            await _licenseCoordinator.SignOutEverywhereAsync();
            await CloseForAuthenticationAsync(window);
            ShowAuthentication("You have been signed out everywhere.");
        }
        catch (LicensingException exception) when (exception.Kind == LicensingErrorKind.SessionExpired)
        {
            await CloseForAuthenticationAsync(window);
            ShowAuthentication(exception.UserMessage);
        }
        catch (LicensingException exception)
        {
            window.IsEnabled = true;
            MessageBox.Show(window, exception.UserMessage, "Sign Out Everywhere", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception)
        {
            window.IsEnabled = true;
            MessageBox.Show(window, "DRIFTR could not sign out everywhere. Please try again.",
                "Sign Out Everywhere", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void MainWindow_DeactivateRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindow window || _licenseCoordinator is null) return;
        BeginAuthenticationChange(window);
        try
        {
            await _licenseCoordinator.DeactivateAsync();
            await CloseForAuthenticationAsync(window);
            ShowAuthentication("This device was deactivated. Sign in to activate it again.");
        }
        catch (LicensingException exception) when (exception.Kind == LicensingErrorKind.SessionExpired)
        {
            await CloseForAuthenticationAsync(window);
            ShowAuthentication(exception.UserMessage);
        }
        catch (LicensingException exception)
        {
            window.IsEnabled = true;
            MessageBox.Show(window, exception.UserMessage, "Device Deactivation", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception)
        {
            window.IsEnabled = true;
            MessageBox.Show(window, "DRIFTR could not deactivate this device. Please try again.",
                "Device Deactivation", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void BeginAuthenticationChange(MainWindow window)
    {
        window.IsEnabled = false;
#if DRIFTR_OWNER_PREVIEW
        window.WithdrawOwnerPreviewMemoryConsent();
#endif
    }

    private async Task CloseForAuthenticationAsync(MainWindow window)
    {
        _switchingWindows = true;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        await closed.Task;
        _switchingWindows = false;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _apiClient?.Dispose();
#if DRIFTR_OWNER_PREVIEW
        _previewLock?.Dispose();
#endif
        base.OnExit(e);
    }
}
