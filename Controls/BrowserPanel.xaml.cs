using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Config;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Sessions;

namespace PokeQuad.Controls;

public sealed class BrowserShortcutEventArgs(Key key, ModifierKeys modifiers) : EventArgs
{
    public Key Key { get; } = key;
    public ModifierKeys Modifiers { get; } = modifiers;
    public bool Handled { get; set; }
}

/// <summary>
/// One saved profile's browser surface: toolbar, status overlay and WebView2 control. Since DRIFTR 2.0 Phase 3 it is
/// a session host: the <see cref="SessionOrchestrator{TEnvironment}"/> attaches and closes its browser, so the panel
/// never starts a session by itself. The window decides where it is shown (WPF visibility and grid placement).
/// The panel survives a failed start or a stop and can attach a new browser later.
/// </summary>
public partial class BrowserPanel : UserControl, IDisposable, ISessionBrowserHost<CoreWebView2Environment>
{
    // Theme token colours (Themes/Tokens.xaml); kept as frozen brushes because state changes are set from code.
    private static readonly Brush NormalBorderBrush = MakeBrush(0x23, 0x28, 0x33);
    private static readonly Brush LoadingBrush = MakeBrush(0xE9, 0xB4, 0x4C);
    private static readonly Brush ReadyBrush = MakeBrush(0x4C, 0xD3, 0xA4);
    private static readonly Brush ErrorBrush = MakeBrush(0xF2, 0x69, 0x7A);
    private static readonly Brush MutedBrush = MakeBrush(0x8A, 0x93, 0xA3);
    private static readonly Brush[] AccentBrushes = AccentBrushConverter.Accents;

    private bool _isInitialized;
    private bool _isInitializing;
    private bool _isDisposed;
    private bool _sessionEnabled;
    private bool _browserProcessUnavailable;
    private CoreWebView2Environment? _environment;
    private SessionServices? _services;
    private (Guid SessionId, Guid EnvironmentId)? _resourceFailureOwner;
    private bool _rendererRecoveryPending;
    private ulong? _rendererRecoveryNavigation;
    private bool _coreHandlersAttached;
    private bool _browserControlUsed;
    private string _homeUrl = AppConfig.BrowserHomeUrl;
    private BrowserSessionDiagnostics? _sessionDiagnostics;
    private int _coreEventHandlerCount;
    private int _wpfEventHandlerCount = 3;
    private double _zoomFactor = 1.0;
    private int _accentIndex;
    private string? _initialNavigationTarget;
    private bool _firstNavigationRetryAttempted;
    private bool _initialNavigationIssued;
    private bool _clearDiskCacheBeforeInitialNavigation;
    private bool _repairCacheClearCompleted;
    private bool _attachErrorShown;
    private TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _firstNavigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Presentation state kept as text factories so a language switch re-renders it without touching the browser.
    private string _statusCode = "LOADING";
    private Func<string> _overlayTitle = () => UiText.Instance["panel.starting.title"];
    private Func<string> _overlayMessage = () => UiText.Instance["panel.starting.body"];
    private string _retryKey = "panel.retry";
    private string _gameName = string.Empty;
    private int _gameColorIndex = -1;

    public BrowserPanel()
    {
        InitializeComponent();
        SetAccountName($"Account {AccountNumber}");
        SetStatus("LOADING", LoadingBrush);
        SetAccentIndex(0, false);
        OptionsButton.ContextMenu = BuildOptionsMenu();
        MinimalOptionsButton.ContextMenu = BuildOptionsMenu();
        RenderOverlay();
        SizeChanged += (_, args) => { if (args.WidthChanged) ApplyToolbarDensity(args.NewSize.Width); };
        Loaded += BrowserPanel_Loaded;
        Browser.PreviewKeyDown += Browser_PreviewKeyDown;
        PreviewMouseDown += BrowserPanel_PreviewMouseDown;
    }

    public int AccountNumber
    {
        get => (int)GetValue(AccountNumberProperty);
        set => SetValue(AccountNumberProperty, value);
    }

    public static readonly DependencyProperty AccountNumberProperty = DependencyProperty.Register(
        nameof(AccountNumber), typeof(int), typeof(BrowserPanel),
        new PropertyMetadata(1, (dependencyObject, args) =>
        {
            if (dependencyObject is BrowserPanel panel)
            {
                panel.SetAccountName($"Account {(int)args.NewValue}");
            }
        }));

    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(
        nameof(IsSelected), typeof(bool), typeof(BrowserPanel),
        new PropertyMetadata(false, (dependencyObject, args) =>
        {
            if (dependencyObject is BrowserPanel panel)
            {
                panel.UpdateSelectionVisual();
            }
        }));

    public string AccountName { get; private set; } = string.Empty;
    public bool IsBrowserInitialized => _isInitialized;
    public bool IsDisposed => _isDisposed;
    public double ZoomFactor => _zoomFactor;
    public int AccentIndex => _accentIndex;
    public bool RepairCacheClearCompleted => _repairCacheClearCompleted;
    /// <summary>The saved profile this panel shows. Legacy panels default to their 1.x account.</summary>
    public string ProfileId { get; private set; } = string.Empty;
    public string ProfilePath =>
        _services?.Profiles.Find(ProfileId)?.Storage.UserDataFolder ?? AppConfig.GetProfileDirectory(AccountNumber);
    /// <summary>The profile's active session, if any (read from the session manager, the single authority).</summary>
    public SessionHandle? Session => _services is null || ProfileId.Length == 0 ? null : _services.Sessions.Find(ProfileId);
    public string HomeUrl => _homeUrl;

    /// <summary>Binds the panel to the session layer and to one saved profile. Must happen before any browser attaches.</summary>
    public void UseSessionServices(SessionServices services, string? profileId = null)
    {
        if (_isInitializing || _isInitialized)
            throw new InvalidOperationException("Session services must be supplied before browser startup.");
        _services = services;
        ProfileId = profileId ?? SavedProfile.LegacyId(AccountNumber);
    }

    /// <summary>The page opened at start and by Home: the game's start address (http/https, validated by the library).</summary>
    public void SetHomeUrl(string url)
    {
        if (!IsSafeNavigationTarget(url)) throw new ArgumentException("The start address is not a safe web address.", nameof(url));
        _homeUrl = url;
    }

    public event EventHandler<BrowserHostEvent>? HostEvent;
    /// <summary>The user asked to start or retry this profile; the window routes it through the session workspace.</summary>
    public event EventHandler? RetryRequested;

    public AccountMemorySnapshot CaptureMemoryDiagnostics(bool isDetached)
    {
        var processes = new List<WebViewProcessMemorySnapshot>();
        if (_environment is not null)
        {
            try
            {
                foreach (CoreWebView2ProcessInfo processInfo in _environment.GetProcessInfos())
                {
                    long? workingSet = null;
                    long? privateMemory = null;
                    try
                    {
                        using Process process = Process.GetProcessById(processInfo.ProcessId);
                        process.Refresh();
                        workingSet = process.WorkingSet64;
                        privateMemory = process.PrivateMemorySize64;
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // Chromium processes can exit between the WebView2 snapshot and process inspection.
                    }

                    processes.Add(new WebViewProcessMemorySnapshot(
                        processInfo.ProcessId,
                        processInfo.Kind.ToString(),
                        workingSet,
                        privateMemory));
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // The environment can become unavailable during renderer/browser shutdown.
            }
        }

        int? browserProcessId = null;
        if (_isInitialized && !_browserProcessUnavailable)
        {
            try
            {
                if (Browser.CoreWebView2 is { } coreWebView)
                    browserProcessId = (int)coreWebView.BrowserProcessId;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }

        return new AccountMemorySnapshot(
            AccountNumber,
            _isInitialized,
            isDetached,
            IsVisible,
            RuntimeHelpers.GetHashCode(this),
            RuntimeHelpers.GetHashCode(Browser),
            _environment is null ? null : RuntimeHelpers.GetHashCode(_environment),
            browserProcessId,
            _coreEventHandlerCount,
            "Processes returned by this account's distinct CoreWebView2Environment/user-data folder.",
            processes,
            _wpfEventHandlerCount);
    }

    public void SetInitialNavigationTarget(string? target)
    {
        if (_isInitializing || _isInitialized) throw new InvalidOperationException("The navigation target must be set before initialization.");
        _initialNavigationTarget = IsSafeNavigationTarget(target) ? target : null;
    }

    public string? CaptureSafeNavigationTarget()
    {
        if (!_isInitialized || _browserProcessUnavailable) return null;
        try
        {
            string target = Browser.Source?.AbsoluteUri ?? Browser.CoreWebView2.Source;
            return IsSafeNavigationTarget(target) ? target : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    public async Task WaitForInitializationAsync(TimeSpan timeout) => await _initialized.Task.WaitAsync(timeout);

    public async Task WaitForFirstNavigationAsync(TimeSpan timeout) => await _firstNavigation.Task.WaitAsync(timeout);

    public event EventHandler? Activated;
    public event EventHandler? MaximizeRequested;
    public event EventHandler? PopOutRequested;
    public event EventHandler? RenameRequested;
    public event EventHandler? RepairRequested;
    public event EventHandler? ZoomChanged;
    public event EventHandler? AccentChanged;
    public event EventHandler<BrowserShortcutEventArgs>? ShortcutRequested;

    public void SetSessionEnabled(bool enabled)
    {
        _sessionEnabled = enabled;
        PopOutButton.IsEnabled = enabled;
        MinimalPopOutButton.IsEnabled = enabled;
        MaximizeButton.IsEnabled = enabled;
        OptionsButton.IsEnabled = enabled;
        MinimalOptionsButton.IsEnabled = enabled;
        if (!enabled && !_isInitialized)
        {
            ShowLocked();
            return;
        }

    }

    public void SetDetached(bool detached)
    {
        PopOutButton.Visibility = detached ? Visibility.Collapsed : Visibility.Visible;
        MinimalPopOutButton.Visibility = detached ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetAccountName(string accountName)
    {
        AccountName = accountName;
        AccountLabel.Text = accountName;
        MinimalAccountLabel.Text = accountName;
        AccountLabel.ToolTip = accountName;
        MinimalAccountLabel.ToolTip = accountName;
    }

    /// <summary>The game this profile belongs to: initials tile in the game's colour (no network, no icons fetched).</summary>
    public void SetGameIdentity(string gameName, int colorIndex)
    {
        if (gameName == _gameName && colorIndex == _gameColorIndex) return;
        _gameName = gameName;
        _gameColorIndex = colorIndex;
        GameLabel.Text = gameName;
        GameLabel.ToolTip = gameName;
        GameInitials.Text = GameIdentity.Initials(gameName);
        Brush color = GameColorConverter.For(colorIndex);
        GameInitials.Foreground = color;
        GameTile.BorderBrush = color;
        GameTile.Background = (Brush)new GameSubtleColorConverter().Convert(colorIndex, typeof(Brush), null!, System.Globalization.CultureInfo.InvariantCulture);
        GameTile.ToolTip = gameName;
    }

    public string GameName => _gameName;

    /// <summary>Re-renders the panel's own text in the current interface language. Never touches the browser.</summary>
    public void Relocalize()
    {
        SetStatus(_statusCode, StatusDot.Fill);
        RenderOverlay();
        UpdateZoomLabel();
    }

    public void SetToolbarVisible(bool visible)
    {
        FullToolbar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MinimalToolbar.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ConfigureRepairInitialization()
    {
        if (_isInitializing || _isInitialized)
            throw new InvalidOperationException("Repair initialization must be configured before browser startup.");
        _clearDiskCacheBeforeInitialNavigation = true;
    }

    public void SetLifecycleControlsEnabled(bool enabled)
    {
        PopOutButton.IsEnabled = enabled && _sessionEnabled;
        MinimalPopOutButton.IsEnabled = enabled && _sessionEnabled;
        MaximizeButton.IsEnabled = enabled && _sessionEnabled;
        OptionsButton.IsEnabled = enabled && _sessionEnabled;
        MinimalOptionsButton.IsEnabled = enabled && _sessionEnabled;
    }

    public void ShowRepairFailure()
    {
        ShowError(() => T("panel.err.repair.title"), () => T("panel.err.repair.body"));
        RetryButton.Visibility = Visibility.Collapsed;
    }

    public void SetZoom(double zoomFactor, bool notify = false)
    {
        double normalized = Math.Round(Math.Clamp(zoomFactor, 0.5, 1.5), 1);
        if (Math.Abs(normalized - _zoomFactor) < 0.001 && !notify)
        {
            UpdateZoomLabel();
            return;
        }

        _zoomFactor = normalized;
        UpdateZoomLabel();
        if (_isInitialized)
        {
            Browser.ZoomFactor = _zoomFactor;
        }

        if (notify)
        {
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void UpdateZoomLabel()
    {
        ZoomLabel.Text = $"{_zoomFactor * 100:0}%";
        ZoomResetButton.Visibility = Math.Abs(_zoomFactor - 1.0) < 0.001 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ZoomIn() => SetZoom(_zoomFactor + 0.1, true);
    public void ZoomOut() => SetZoom(_zoomFactor - 0.1, true);
    public void ResetZoom() => SetZoom(1.0, true);

    public void SetAccentIndex(int accentIndex, bool notify = false)
    {
        _accentIndex = ((accentIndex % AccentBrushes.Length) + AccentBrushes.Length) % AccentBrushes.Length;
        Brush accent = AccentBrushes[_accentIndex];
        AccentStrip.Background = accent;
        MinimalAccentStrip.Background = accent;
        UpdateSelectionVisual();

        if (notify)
        {
            AccentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Refresh()
    {
        if (_isInitialized && !_browserProcessUnavailable)
        {
            TryBrowserAction(Browser.Reload, "The page could not be refreshed.");
        }
        else if (_browserProcessUnavailable)
        {
            ShowBrowserRestartRequired();
        }
    }

    private static SolidColorBrush MakeBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private void UpdateSelectionVisual()
    {
        // Colour only: the thickness is constant so selection never resizes the browser.
        PanelBorder.BorderBrush = IsSelected ? AccentBrushes[_accentIndex] : NormalBorderBrush;
    }

    /// <summary>Status code (LOADING, READY, ERROR, LOCKED, STOPPED) shown as a localized page-state label.</summary>
    public string StatusCode => _statusCode;

    private void SetStatus(string status, Brush brush)
    {
        _statusCode = status;
        string text = UiText.Instance[$"panel.status.{status}"];
        StatusLabel.Text = text;
        MinimalStatusLabel.Text = text;
        StatusLabel.Foreground = brush;
        StatusDot.Fill = brush;
        MinimalStatusDot.Fill = brush;
        StatusPill.BorderBrush = brush;
        StatusIcon.Foreground = brush;
        StatusIcon.Text = status switch
        {
            "ERROR" => Glyphs.Error,
            "LOCKED" => Glyphs.Lock,
            "STOPPED" => Glyphs.Stop,
            _ => Glyphs.Sync
        };
    }

    private static string T(string key) => UiText.Instance[key];
    private static string F(string key, params object[] args) => UiText.Instance.Format(key, args);

    private void ShowOverlay(Func<string> title, Func<string> message)
    {
        _overlayTitle = title;
        _overlayMessage = message;
        RenderOverlay();
        StatusOverlay.Visibility = Visibility.Visible;
    }

    private void SetRetry(string key)
    {
        _retryKey = key;
        RetryButton.Content = T(key);
    }

    private void RenderOverlay()
    {
        StatusTitle.Text = _overlayTitle();
        StatusMessage.Text = _overlayMessage();
        RetryButton.Content = T(_retryKey);
    }

    private void ShowLocked()
    {
        SetStatus("LOCKED", MutedBrush);
        ShowOverlay(() => T("panel.locked.title"), () => T("panel.locked.body"));
        RetryButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>Toolbar density for this panel's width: Standard, Compact (no game name, Home, Forward) or Tight.</summary>
    public string ToolbarDensity { get; private set; } = "Standard";

    /// <summary>
    /// Narrow panels (QUAD on small or scaled screens) drop secondary toolbar items; the hidden navigation commands
    /// appear in the overflow menu instead, so every capability stays reachable. Presentation only.
    /// </summary>
    private void ApplyToolbarDensity(double width)
    {
        string density = width < 330 ? "Tight" : width < 470 ? "Compact" : "Standard";
        if (density == ToolbarDensity) return;
        ToolbarDensity = density;
        bool standard = density == "Standard", tight = density == "Tight";
        GameLabel.Visibility = standard ? Visibility.Visible : Visibility.Collapsed;
        HomeButton.Visibility = standard ? Visibility.Visible : Visibility.Collapsed;
        ForwardButton.Visibility = standard ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        StatusLabel.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        StatusPill.Padding = tight ? new Thickness(5, 1, 0, 1) : new Thickness(7, 1, 8, 1);
        GameTile.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Overflow menu (zoom, rename, accent, repair). Built once per button; headers follow the interface language.</summary>
    private ContextMenu BuildOptionsMenu()
    {
        var menu = new ContextMenu();
        // Navigation entries appear only when the toolbar is too narrow to show their buttons (see ApplyToolbarDensity).
        menu.Items.Add(MenuEntry("panel.back", Glyphs.Back, "BackMenuItem", BackButton_Click));
        menu.Items.Add(MenuEntry("panel.forward", Glyphs.Forward, "ForwardMenuItem", ForwardButton_Click));
        menu.Items.Add(MenuEntry("panel.home", Glyphs.Home, "HomeMenuItem", HomeButton_Click));
        menu.Items.Add(new Separator { Name = "NavigationSeparator" });
        menu.Items.Add(MenuEntry("panel.zoomIn", Glyphs.ZoomIn, "ZoomInMenuItem", (_, _) => { Activated?.Invoke(this, EventArgs.Empty); ZoomIn(); }));
        menu.Items.Add(MenuEntry("panel.zoomOut", Glyphs.ZoomOut, "ZoomOutMenuItem", (_, _) => { Activated?.Invoke(this, EventArgs.Empty); ZoomOut(); }));
        menu.Items.Add(MenuEntry("panel.zoomReset", string.Empty, "ZoomResetMenuItem", (_, _) => { Activated?.Invoke(this, EventArgs.Empty); ResetZoom(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("panel.rename", Glyphs.Edit, "RenameMenuItem", RenameButton_Click));
        menu.Items.Add(MenuEntry("panel.accent", string.Empty, "AccentMenuItem", AccentButton_Click));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("panel.repair", Glyphs.Repair, "RepairSessionMenuItem", RepairSessionMenuItem_Click));
        return menu;
    }

    private static MenuItem MenuEntry(string key, string glyph, string name, RoutedEventHandler click)
    {
        var item = new MenuItem { Name = name };
        item.SetBinding(HeaderedItemsControl.HeaderProperty, new System.Windows.Data.Binding($"[{key}]") { Source = UiText.Instance, Mode = System.Windows.Data.BindingMode.OneWay });
        if (glyph.Length > 0) Ui.SetGlyph(item, glyph);
        System.Windows.Automation.AutomationProperties.SetAutomationId(item, name);
        item.Click += click;
        return item;
    }

    private void BrowserPanel_Loaded(object sender, RoutedEventArgs e)
    {
        // Sessions are started by the window through the session workspace, never by loading a panel.
    }

    /// <summary>
    /// Called by the orchestrator after it reserved capacity and leased the environment: creates the browser,
    /// wires events and issues the first navigation. On failure it shows the error and rethrows; the orchestrator
    /// then calls <see cref="CleanupAfterFailedAttach"/> and <see cref="Close"/> and releases everything.
    /// </summary>
    public async Task AttachAsync(EnvironmentLease<CoreWebView2Environment> lease)
    {
        if (_isDisposed) throw new ObjectDisposedException(nameof(BrowserPanel));
        if (_isInitialized || _isInitializing) throw new InvalidOperationException("This panel already has a browser.");
        _isInitializing = true;
        _attachErrorShown = false;
        // A retry after a failed start gets fresh completion signals; waiters on the failed attempt already saw its error.
        if (_initialized.Task.IsFaulted) _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_firstNavigation.Task.IsFaulted)
        {
            _firstNavigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _firstNavigationRetryAttempted = false;
            _initialNavigationIssued = false;
        }
        SetStatus("LOADING", LoadingBrush);
        RetryButton.Visibility = Visibility.Collapsed;
        ShowOverlay(() => T("panel.starting.title"), () => T("panel.starting.body"));
        SetRetry("panel.retry");
        try
        {
            await AttachBrowserAsync(lease);

            bool diagnosticInitialization = _initialNavigationTarget is not null || AppConfig.SkipInitialNavigationForDiagnostics;
            if (diagnosticInitialization)
            {
                // Recreated diagnostic controls can otherwise race WebView2's initial about:blank navigation.
                await Task.Delay(250);
            }
            if (_isDisposed) throw new OperationCanceledException("The panel closed during startup.");
            _isInitialized = true;
            if (AppConfig.SkipInitialNavigationForDiagnostics)
            {
                _initialized.TrySetResult();
                _firstNavigation.TrySetResult();
                _browserProcessUnavailable = false;
                SetStatus("READY", ReadyBrush);
                StatusOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            _initialNavigationIssued = true;
            Browser.CoreWebView2.Navigate(_initialNavigationTarget ?? _homeUrl);
            _initialized.TrySetResult();
            if (diagnosticInitialization)
            {
                await Task.Delay(100);
                TryCompleteFirstNavigationAtTarget();
            }
        }
        catch (Exception ex)
        {
            _isInitialized = false;
            _initialized.TrySetException(ex);
            _firstNavigation.TrySetException(ex);
            if (!_isDisposed && ex is not OperationCanceledException)
            {
                _attachErrorShown = true;
                string detail = ex.Message;
                ShowError(
                    () => T("panel.err.start.title"),
                    ex is WebView2RuntimeNotFoundException
                        ? () => T("panel.err.runtime")
                        : () => F("panel.err.init", AccountName, detail));
            }
            throw;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    /// <summary>Undoes a partial attach (handlers, diagnostics, the half-created control). Never throws.</summary>
    public void CleanupAfterFailedAttach()
    {
        try { CleanupFailedAttach(); }
        catch (Exception) { /* best effort; the start failure itself is reported */ }
        _isInitialized = false;
    }

    /// <summary>Presence is bookkeeping here: the window owns WPF visibility and placement of panels.</summary>
    public void SetVisible(bool visible)
    {
    }

    /// <summary>
    /// Closes this profile's browser (the WebView2 controller) and keeps the panel for a later start. Browser data
    /// is never touched. Called by the orchestrator on stop and after a failed start. Never throws.
    /// </summary>
    public void Close()
    {
        if (_isDisposed) return;
        bool wasRunning = _isInitialized;
        try
        {
            DetachCoreHandlers();
            _sessionDiagnostics?.Dispose();
            _sessionDiagnostics = null;
            _environment = null;
            if (_browserControlUsed) ReplaceBrowserControl();
        }
        catch (Exception)
        {
            // Closing must not throw; a crashed browser may already have released its resources.
        }
        _isInitialized = false;
        _browserProcessUnavailable = false;
        if (_initialized.Task.IsCompleted) _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_firstNavigation.Task.IsCompleted)
        {
            _firstNavigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _firstNavigationRetryAttempted = false;
            _initialNavigationIssued = false;
        }
        if (wasRunning)
        {
            SetStatus("STOPPED", MutedBrush);
            SetRetry("panel.start");
            ShowOverlay(() => T("panel.stopped.title"), () => T("panel.stopped.body"));
            RetryButton.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Runs inside AttachAsync after the orchestrator leased the environment; failures are undone by CleanupFailedAttach.</summary>
    private async Task AttachBrowserAsync(EnvironmentLease<CoreWebView2Environment> lease)
    {
        _environment = lease.Environment;
        _browserControlUsed = true;
        await WebView2SessionBinding.EnsureAsync(Browser, lease).WaitAsync(TimeSpan.FromSeconds(45));

        CoreWebView2 core = Browser.CoreWebView2;
        core.NavigationStarting += CoreWebView2_NavigationStarting;
        core.NavigationCompleted += CoreWebView2_NavigationCompleted;
        core.HistoryChanged += CoreWebView2_HistoryChanged;
        _resourceFailureOwner = Session is SessionHandle active ? (active.Id, lease.Id) : null;
        core.ProcessFailed += CoreWebView2_ProcessFailed;
        _coreHandlersAttached = true;
        _coreEventHandlerCount += 4;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsStatusBarEnabled = true;
        if (_clearDiskCacheBeforeInitialNavigation)
        {
            await core.Profile.ClearBrowsingDataAsync(SessionRepairPolicy.BrowsingDataToClear);
            _repairCacheClearCompleted = true;
        }
        _sessionDiagnostics = await BrowserSessionDiagnostics.TryStartAsync(core, AccountNumber);
        Browser.ZoomFactor = _zoomFactor;
    }

    /// <summary>
    /// Undoes a partial start: handlers, diagnostics and the WebView2 control itself. A WebView2 control
    /// cannot be re-initialised on a new environment, so a fresh control replaces it and Retry works.
    /// </summary>
    private void CleanupFailedAttach()
    {
        DetachCoreHandlers();
        _sessionDiagnostics?.Dispose();
        _sessionDiagnostics = null;
        _environment = null;
        if (!_isDisposed) ReplaceBrowserControl();
    }

    private void DetachCoreHandlers()
    {
        _resourceFailureOwner = null;
        _rendererRecoveryPending = false;
        _rendererRecoveryNavigation = null;
        if (!_coreHandlersAttached) return;
        _coreHandlersAttached = false;
        try
        {
            CoreWebView2 core = Browser.CoreWebView2;
            core.NavigationStarting -= CoreWebView2_NavigationStarting;
            core.NavigationCompleted -= CoreWebView2_NavigationCompleted;
            core.HistoryChanged -= CoreWebView2_HistoryChanged;
            core.ProcessFailed -= CoreWebView2_ProcessFailed;
        }
        catch (Exception)
        {
            // A crashed browser process may already have released its event source.
        }
        _coreEventHandlerCount = Math.Max(0, _coreEventHandlerCount - 4);
    }

    private void ReplaceBrowserControl()
    {
        Microsoft.Web.WebView2.Wpf.WebView2 old = Browser;
        if (old.Parent is not Panel host) return;
        int index = host.Children.IndexOf(old);
        old.PreviewKeyDown -= Browser_PreviewKeyDown;
        host.Children.RemoveAt(index);
        try { UnregisterName(nameof(Browser)); } catch (ArgumentException) { }
        old.Dispose();

        var fresh = new Microsoft.Web.WebView2.Wpf.WebView2 { DefaultBackgroundColor = old.DefaultBackgroundColor };
        fresh.PreviewKeyDown += Browser_PreviewKeyDown;
        host.Children.Insert(index, fresh);
        RegisterName(nameof(Browser), fresh);
        Browser = fresh;
        _browserControlUsed = false;
    }

    /// <summary>Shows why the session manager refused to start this profile. Nothing was started or changed.</summary>
    public void ShowStartRejected(SessionStartDecision decision)
    {
        switch (decision)
        {
            case SessionStartDecision.AlreadyActive:
                ShowError(() => T("panel.err.already.title"), () => F("panel.err.already.body", AccountName));
                break;
            case SessionStartDecision.LimitReached or SessionStartDecision.ProfileNotEntitled:
                ShowLocked();
                break;
            default:
                StatusOverlay.Visibility = Visibility.Visible;
                RetryButton.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _sessionDiagnostics?.RecordNavigationStarting(e.Uri, e.NavigationId, e.IsRedirected);
        if (_rendererRecoveryPending) _rendererRecoveryNavigation = e.NavigationId;
        SetStatus("LOADING", LoadingBrush);
        string uri = e.Uri;
        ShowOverlay(() => T("panel.loading.title"), () => uri);
        RetryButton.Visibility = Visibility.Collapsed;
    }

    private void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _sessionDiagnostics?.RecordNavigationCompleted(e);
        UpdateNavigationButtons();
        if (e.IsSuccess)
        {
            if (_rendererRecoveryNavigation == e.NavigationId && _resourceFailureOwner is { } owner)
            {
                _services?.ProcessFailures.RecordRendererRecovery(DateTimeOffset.UtcNow, owner.SessionId, owner.EnvironmentId);
                _rendererRecoveryPending = false;
                _rendererRecoveryNavigation = null;
            }

            bool recovered = _browserProcessUnavailable;
            _browserProcessUnavailable = false;
            if (recovered) HostEvent?.Invoke(this, BrowserHostEvent.Recovered);
            SetStatus("READY", ReadyBrush);
            StatusOverlay.Visibility = Visibility.Collapsed;
            if (_initialNavigationIssued) _firstNavigation.TrySetResult();
            return;
        }

        if (_initialNavigationIssued && e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted &&
            !_firstNavigationRetryAttempted)
        {
            _firstNavigationRetryAttempted = true;
            Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(250);
                if (!_isDisposed && _isInitialized)
                {
                    _initialNavigationIssued = true;
                    Browser.CoreWebView2.Navigate(_initialNavigationTarget ?? _homeUrl);
                    await Task.Delay(100);
                    TryCompleteFirstNavigationAtTarget();
                }
            });
            return;
        }
        if (_initialNavigationIssued)
            _firstNavigation.TrySetException(new InvalidOperationException($"Navigation failed ({e.WebErrorStatus})."));
        CoreWebView2WebErrorStatus status = e.WebErrorStatus;
        ShowError(() => T("panel.err.page.title"), () => F("panel.err.page.body", status));
    }

    private void CoreWebView2_HistoryChanged(object? sender, object e) => UpdateNavigationButtons();

    private void CoreWebView2_ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        CoreWebView2ProcessFailedKind kind = e.ProcessFailedKind;
        if (_services is not null && _resourceFailureOwner is { } owner)
            _services.ProcessFailures.Record(DateTimeOffset.UtcNow, ProfileId, owner.SessionId, owner.EnvironmentId, kind);
        _sessionDiagnostics?.RecordProcessFailed(e);
        if (kind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            _rendererRecoveryPending = true;
            _rendererRecoveryNavigation = null;
        }
        switch (kind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                _browserProcessUnavailable = true;
                HostEvent?.Invoke(this, BrowserHostEvent.BrowserProcessExited);
                ShowBrowserRestartRequired();
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
                ShowError(() => T("panel.err.render.title"), () => T("panel.err.render.body"));
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                ShowError(() => T("panel.err.unresponsive.title"), () => T("panel.err.unresponsive.body"));
                break;
        }
    }

    private void Browser_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var shortcut = new BrowserShortcutEventArgs(e.Key, Keyboard.Modifiers);
        ShortcutRequested?.Invoke(this, shortcut);
        e.Handled = shortcut.Handled;
    }

    private void UpdateNavigationButtons()
    {
        if (_isInitialized && !_browserProcessUnavailable)
        {
            TryBrowserAction(
                () =>
                {
                    BackButton.IsEnabled = Browser.CoreWebView2.CanGoBack;
                    ForwardButton.IsEnabled = Browser.CoreWebView2.CanGoForward;
                },
                "Navigation history is temporarily unavailable.");
        }
    }

    /// <summary>
    /// Shows a start failure that happened before this panel's browser could attach (for example the browser
    /// environment could not be created). A failure inside the attach already showed a more detailed message.
    /// </summary>
    public void ShowStartFailure(string? reason)
    {
        if (_isDisposed || _isInitialized || _isInitializing || _attachErrorShown) return;
        SetRetry("panel.retry");
        ShowError(() => T("panel.err.start.title"), reason == nameof(WebView2RuntimeNotFoundException)
            ? () => T("panel.err.runtime")
            : () => F("panel.err.startReason", AccountName, reason ?? T("panel.err.unknown")));
    }

    private void ShowError(Func<string> title, Func<string> message)
    {
        SetStatus("ERROR", ErrorBrush);
        RetryButton.Visibility = Visibility.Visible;
        ShowOverlay(title, message);
    }

    private void ShowBrowserRestartRequired()
    {
        SetRetry("panel.restart");
        ShowError(() => T("panel.err.browser.title"), () => F("panel.err.browser.body", AccountName));
    }

    private bool TryBrowserAction(Action action, string failureMessage)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            string detail = $"{failureMessage} {ex.Message}";
            ShowError(() => T("panel.err.action.title"), () => detail);
            return false;
        }
    }

    private void BrowserPanel_PreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        Activated?.Invoke(this, EventArgs.Empty);

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_isInitialized && !_browserProcessUnavailable)
        {
            TryBrowserAction(
                () =>
                {
                    if (Browser.CoreWebView2.CanGoBack)
                    {
                        Browser.CoreWebView2.GoBack();
                    }
                },
                "Back navigation failed.");
        }
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_isInitialized && !_browserProcessUnavailable)
        {
            TryBrowserAction(
                () =>
                {
                    if (Browser.CoreWebView2.CanGoForward)
                    {
                        Browser.CoreWebView2.GoForward();
                    }
                },
                "Forward navigation failed.");
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        Refresh();
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_isInitialized && !_browserProcessUnavailable)
        {
            TryBrowserAction(
                () => Browser.CoreWebView2.Navigate(_homeUrl),
                "Home navigation failed.");
        }
        else if (_browserProcessUnavailable)
        {
            ShowBrowserRestartRequired();
        }
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        ZoomOut();
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        ZoomIn();
    }

    private void ZoomResetButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        ResetZoom();
    }

    private void AccountLabel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) RenameButton_Click(sender, e);
    }

    private void AccentButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        SetAccentIndex(_accentIndex + 1, true);
    }

    private void RenameButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        MaximizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            Ui.AlignBelowRight(menu);
            bool repairable = _sessionEnabled && _isInitialized && !_browserProcessUnavailable;
            bool minimal = !ReferenceEquals(button, OptionsButton);
            foreach (FrameworkElement item in menu.Items.OfType<FrameworkElement>())
            {
                switch (item.Name)
                {
                    case "RepairSessionMenuItem": item.IsEnabled = repairable; break;
                    case "BackMenuItem": item.Visibility = Show(minimal || BackButton.Visibility != Visibility.Visible); item.IsEnabled = BackButton.IsEnabled; break;
                    case "ForwardMenuItem": item.Visibility = Show(minimal || ForwardButton.Visibility != Visibility.Visible); item.IsEnabled = ForwardButton.IsEnabled; break;
                    case "HomeMenuItem": item.Visibility = Show(minimal || HomeButton.Visibility != Visibility.Visible); break;
                    case "NavigationSeparator": item.Visibility = Show(minimal || HomeButton.Visibility != Visibility.Visible); break;
                }
            }
            menu.IsOpen = true;
        }
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void RepairSessionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_sessionEnabled && _isInitialized && !_browserProcessUnavailable)
            RepairRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PopOutButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_sessionEnabled)
        {
            PopOutRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if (_isInitialized && !_browserProcessUnavailable)
        {
            SetRetry("panel.retry");
            TryBrowserAction(Browser.Reload, "The page could not be reloaded.");
        }
        else if (!_isInitializing)
        {
            // Failed, stopped or crashed: the window restarts it through the session workspace (limits apply).
            RetryRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Permanently disposes the panel. Its browser must already be closed by the orchestrator.</summary>
    public void Dispose()
    {
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Loaded -= BrowserPanel_Loaded;
        PreviewMouseDown -= BrowserPanel_PreviewMouseDown;
        Browser.PreviewKeyDown -= Browser_PreviewKeyDown;
        _wpfEventHandlerCount = 0;

        DetachCoreHandlers();
        _sessionDiagnostics?.Dispose();
        _sessionDiagnostics = null;
        // The profile folder is never touched; the session itself is released by the orchestrator.
        Browser.Dispose();
        _environment = null;
        _isInitialized = false;
    }

    private static bool IsSafeNavigationTarget(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme is "http" or "https" or "file" &&
        string.IsNullOrEmpty(uri.UserInfo);

    private void TryCompleteFirstNavigationAtTarget()
    {
        if (_firstNavigation.Task.IsCompleted || !_isInitialized || _browserProcessUnavailable) return;
        try
        {
            string intended = _initialNavigationTarget ?? _homeUrl;
            string current = Browser.CoreWebView2.Source;
            if (Uri.TryCreate(intended, UriKind.Absolute, out Uri? intendedUri) &&
                Uri.TryCreate(current, UriKind.Absolute, out Uri? currentUri) &&
                Uri.Compare(intendedUri, currentUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) == 0)
                _firstNavigation.TrySetResult();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }
    }

    internal static bool IsProcessAlive(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
