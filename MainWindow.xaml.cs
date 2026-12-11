using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Config;
using PokeQuad.Controls;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;
using PokeQuad.Services;
using PokeQuad.Sessions;

namespace PokeQuad;

/// <summary>
/// The main window. Sessions are started and stopped only through <see cref="SessionWorkspace{TEnvironment}"/>
/// (and therefore through the session manager's entitlement and capacity checks). The window owns presentation:
/// - positions 1-4 are the places of the SOLO, DUO, THREE and QUAD layouts (the top bar's 1-4 buttons);
/// - each saved profile has at most one <see cref="BrowserPanel"/>, created when it first starts and reused after a
///   stop or failed start; the panel at a position is the panel of the profile the workspace assigns there;
/// - an empty position shows a placeholder; a running session without a position runs in the background.
/// Changing the layout or a position never starts, stops or rebuilds a browser.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>The SOLO, DUO, THREE and QUAD positions (the top bar's 1-4 buttons and the saved workspace schema).</summary>
    private const int LegacyPositionCount = 4;
    /// <summary>
    /// Layout positions this window manages. Always <see cref="LegacyPositionCount"/> in production; only the
    /// development-only experimental capacity build (Phase 4D) raises it, up to 16, for synthetic runs.
    /// </summary>
    private int _positionCount = LegacyPositionCount;
    private static readonly TimeSpan BrowserExitTimeout = TimeSpan.FromSeconds(15);
    // Presentation preferences (sidebar, language), separate from settings.json and the library.
    private readonly UiSettingsStore _uiSettingsStore = new(AppConfig.AppDataDirectory);
    private UiSettings _uiSettings = UiSettings.Default;
    private string _accountEmail = string.Empty;
    private bool _updateCheckRunning;
    private SettingsWindow? _settingsWindow;
    private ResourceManagerWindow? _resourceManagerWindow;
    private readonly SettingsService _settingsService = new();
    private readonly AppSettings _settings;
    private LicensingSession _licensingSession;
    private int _maxSessions;
    private readonly LicenseCoordinator? _licenseCoordinator;
    private readonly PopOutSessionState _popOutState;
    private readonly SessionServices _sessionServices;
    private readonly SessionWorkspace<CoreWebView2Environment> _workspace;
    private readonly GameLibraryStore _libraryStore;
    private readonly GameLibrary _library;
    private bool _librarySavingEnabled;
    private string? _libraryNotice;
    private bool _librarySaveWarningShown;
    private readonly SidebarModel _sidebarModel = new();
    private readonly Dictionary<string, BrowserPanel> _panelsByProfile = new(StringComparer.Ordinal);
    private BrowserPanel? _layoutExemptPanel;
    private bool _refreshQueued;
    private ResourceMonitor? _resourceMonitor;
    public IResourceSnapshotFeed? ResourceSnapshots => _resourceMonitor;
    private Win32SystemMemoryReader? _systemMemory;
    // Phase 5E.1 shadow-mode policy: computes and records what each mode would do. It never changes a browser.
    private SessionManagerPolicySource? _policySource;
    private ResourcePolicyService? _resourcePolicy;
    private HashSet<int> _shownAccounts = [];
    private readonly MemoryDiagnosticsService? _memoryDiagnostics;
    private readonly MemoryDiagnosticsOptions _diagnosticsOptions;
    private readonly SessionRestartDiagnosticsLogger? _restartDiagnostics;
    private readonly CancellationTokenSource _restartSamplingCancellation = new();
    private readonly CancellationTokenSource _updateCheckCancellation = new();
    private readonly GitHubReleaseMetadataProvider _releaseProvider = new(releasesApi: Services.Updates.UpdateEndpoint.Current.ReleasesApi);
    private readonly UpdateChecker _updateChecker;
    private readonly Dictionary<int, DetachedBrowserWindow> _detachedWindows = [];
    private readonly Dictionary<int, DetachedWindowSettings> _savedDetachedBounds = [];
    private Button[] _accountButtons = [];
    // The numbered buttons and Ctrl+1-4 follow the active game group (stable game and profile ids), not global positions.
    private readonly GroupNavigation _groupNavigation = new();
    private string? _navigationProfileId;
    private int _selectedAccount = 1;
    private int _duoAccount1 = 1;
    private int _duoAccount2 = 2;
    private DuoOrientation _duoOrientation = DuoOrientation.Horizontal;
    private ThreeSessionLayout _threeLayout = ThreeSessionLayout.ThreeLargeLeft;
    private int _threeLargeAccount = 1;
    private LayoutMode _layout = LayoutMode.Solo;
    private bool _toolbarVisible = true;
    private bool _isFullscreen;
    private bool _shutdownStarted;
    private bool _shutdownComplete;
    private bool _restartInProgress;
    private bool _repairInProgress;
    private WindowState _windowStateBeforeFullscreen = WindowState.Normal;

    public MainWindow(LicensingSession licensingSession, LicenseCoordinator? licenseCoordinator = null,
        SessionServices? sessionServices = null)
    {
        if (IsRuntimeProbe)
        {
            TestIsolationGuard.RequireForProbeProcess();
        }
        _updateChecker = new UpdateChecker(_releaseProvider);
        _licensingSession = licensingSession;
        _licenseCoordinator = licenseCoordinator;
        SessionCapacity capacity = CapacityFor(licensingSession.License);
        _maxSessions = capacity.MaxSessions;
        if (_maxSessions == LayoutSlots.MaxSlotCount) _positionCount = LayoutSlots.MaxSlotCount;
        _popOutState = new PopOutSessionState(_maxSessions);
        ConfigureExperimentalCapacity(ref sessionServices, licenseCoordinator is not null);
        _sessionServices = sessionServices ?? SessionServices.CreateLegacy(Dispatcher, capacity);
        InitializeComponent();
        _settings = _settingsService.Load();
        NormalizeSettings();
        _uiSettings = _uiSettingsStore.Load();
        UiText.Instance.Language = _uiSettings.Language;
        _sidebarModel.RestoreCollapsed(_uiSettings.CollapsedGameIds);

        // The game library: games, saved accounts (profiles) and their order. DRIFTR 1.x Account1-4 are mapped to
        // legacy profiles whose browser data stays exactly where 1.x keeps it. Since 2.1.1 a new library is empty
        // (no predefined game); the 1.x accounts exist only where the library holds them.
        _libraryStore = new GameLibraryStore(AppConfig.AppDataDirectory);
        _library = new GameLibrary(LoadLibrarySnapshot());
        foreach (LibraryProfile profile in _library.Profiles.Where(profile => profile.LegacySlot is null))
            RegisterProfile(profile);
        for (int slot = 1; slot <= ProfileRegistry.LegacySlotCount; slot++)
            if (_library.FindProfile(SavedProfile.LegacyId(slot)) is null)
                _sessionServices.Profiles.Remove(SavedProfile.LegacyId(slot), includingLegacy: true);

        _workspace = _sessionServices.BindHosts(new PanelHostFactory(this), BrowserExitTimeout);
        InitializeArrangements();
        _workspace.Changed += (_, _) => QueueRefresh();
        _sessionServices.Sessions.SessionStateChanged += OnSessionStateChanged;
        _accountButtons = [Account1Button, Account2Button, Account3Button, Account4Button];
        BrowserPanel[] legacyPanels = [Account1Panel, Account2Panel, Account3Panel, Account4Panel];
        for (int slot = 1; slot <= legacyPanels.Length; slot++)
        {
            if (_library.FindProfile(SavedProfile.LegacyId(slot)) is not null)
            {
                AdoptPanel(legacyPanels[slot - 1], SavedProfile.LegacyId(slot));
                continue;
            }
            // No DRIFTR 1.x account in this slot: its placeholder panel never shows and never hosts a browser.
            BrowserGrid.Children.Remove(legacyPanels[slot - 1]);
            UnregisterName($"Account{slot}Panel");
            legacyPanels[slot - 1].Dispose();
        }

        Sidebar.DataContext = _sidebarModel;
        Sidebar.ActionRequested += Sidebar_ActionRequested;
        Sidebar.ModeToggleRequested += (_, _) => ToggleSidebar();
        Sidebar.GameTileClicked += Sidebar_GameTileClicked;
        Sidebar.OpenResourceManagerRequested += (_, _) => OpenResourceManager();
        Sidebar.ResourceDetailsToggled += (_, expanded) => SaveUiSettings(_uiSettings with { ResourceDetailsExpanded = expanded });
        Sidebar.ResourceDetailsExpanded = _uiSettings.ResourceDetailsExpanded;
        UiText.Instance.LanguageChanged += OnLanguageChanged;
        SizeChanged += (_, _) => ApplySidebarMode();

        _diagnosticsOptions = MemoryDiagnosticsOptions.FromEnvironment();
        _memoryDiagnostics = MemoryDiagnosticsService.TryCreate(
            Dispatcher,
            CaptureAccountMemoryDiagnostics,
            CurrentLayoutDiagnosticName,
            _diagnosticsOptions);
        _restartDiagnostics = _diagnosticsOptions.Enabled
            ? new SessionRestartDiagnosticsLogger(_diagnosticsOptions.OutputDirectory)
            : null;
        RestartSessionButton.Visibility = _diagnosticsOptions.Enabled ? Visibility.Visible : Visibility.Collapsed;

        _accountEmail = licensingSession.Email ?? string.Empty;
        AccountInitial.Text = _accountEmail.Length > 0 ? _accountEmail[..1].ToUpperInvariant() : "?";
        UpdatePlanDisplay();
        ConfigureEntitlements();
        _toolbarVisible = _settings.ToolbarVisible;
        ApplyToolbarVisibility();
        RestoreWindowSettings();
        _selectedAccount = EntitlementPolicy.CanUseAccount(_settings.SelectedAccount, _maxSessions) ? _settings.SelectedAccount : 1;
        _duoAccount1 = Math.Clamp(_settings.DuoAccount1, 1, Math.Min(_maxSessions, LegacyPositionCount));
        _duoAccount2 = Math.Clamp(_settings.DuoAccount2, 1, Math.Min(_maxSessions, LegacyPositionCount));
        if (_duoAccount1 == _duoAccount2) _duoAccount2 = _duoAccount1 == 1 ? 2 : 1;
        _duoOrientation = Enum.TryParse(_settings.DuoOrientation, true, out DuoOrientation orientation)
            ? orientation
            : DuoOrientation.Horizontal;
        _threeLayout = WorkspaceLayoutPolicy.ParseThreeSessionLayout(_settings.ThreeSessionLayout);
        _threeLargeAccount = EntitlementPolicy.CanUseAccount(_settings.ThreeLargeAccount, _maxSessions)
            ? _settings.ThreeLargeAccount
            : 1;
        UpdateDuoOrientationButton();
        UpdateThreeLayoutButton();
        LayoutMode preferred = Enum.TryParse(_settings.PreferredLayout, true, out LayoutMode parsed) ? parsed : LayoutMode.Solo;
        ApplyLayout(EntitlementPolicy.EnforceLayout(preferred, _maxSessions));
        InitializeCapacityChrome();
        StartEntitlementValidation();
        if (AppConfig.IsOwnerPreview) Title = "DRIFTR 2.0 Owner Preview";
        UpdateLocalizedChrome();
        ApplySidebarMode();
        RefreshSidebar();
        Loaded += MainWindow_Loaded;
    }

    public LicensingSession LicensingSession => _licensingSession;
    public event EventHandler? SignOutRequested;
    public event EventHandler? SignOutEverywhereRequested;
    public event EventHandler? DeactivateRequested;

    /// <summary>The window's session layer (read by diagnostics and the runtime probe).</summary>
    public SessionServices SessionServices => _sessionServices;

    /// <summary>The session workspace: the only path that starts or stops sessions (read by the runtime probe).</summary>
    public SessionWorkspace<CoreWebView2Environment> Workspace => _workspace;

    /// <summary>The game library (read by the runtime probe).</summary>
    public GameLibrary Library => _library;

    /// <summary>The sidebar's state (read by the runtime probe).</summary>
    public SidebarModel SidebarState => _sidebarModel;

    /// <summary>The panel showing a position (1-4), if any.</summary>
    public BrowserPanel? PanelAt(int position) =>
        position >= 1 && position <= _positionCount && _workspace.ProfileAt(position) is string profileId &&
        _panelsByProfile.TryGetValue(profileId, out BrowserPanel? panel)
            ? panel
            : null;

    /// <summary>The panel of a saved profile, if it has been created.</summary>
    public BrowserPanel? PanelOf(string profileId) => _panelsByProfile.GetValueOrDefault(profileId);

    private static readonly PanelPlacement HiddenPlacement = new(false, 0, 0, 1, 1);
    private readonly Dictionary<int, ContentControl> _extraPlaceholders = [];

    /// <summary>
    /// Whether a layout position may be used. Positions 1-4 follow the licence entitlement exactly as before
    /// (FREE: position 1; PRO and lifetime: 1-4). Positions above 4 exist only in the experimental capacity build.
    /// </summary>
    private bool CanUsePosition(int position) =>
        position >= 1 && position <= Math.Min(_maxSessions, _positionCount);

    /// <summary>The positions a new start may take before it runs in the background (production: the plan's 1-4).</summary>
    private int NewStartPositionLimit
    {
        get
        {
            int? experimental = null;
            GridStartPositionLimit(ref experimental);
            return experimental ?? Math.Min(_maxSessions, LegacyPositionCount);
        }
    }

    // The synthetic fixture is still fully excluded from non-experimental builds.
    partial void ConfigureExperimentalCapacity(ref SessionServices? services, bool liveLicensing);
    partial void KeepsExperimentalCapacity(ref bool keeps);

    private SessionCapacity CapacityFor(LicenseValidationResponse license) =>
        SessionCapacity.FromAuthenticatedLicense(license, _licenseCoordinator?.UsesOfficialLicenseEndpoint == true);

    private static SolidColorBrush MakeBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private void NormalizeSettings()
    {
        string[] names = _settings.AccountNames ?? [];
        double[] zooms = _settings.AccountZoomLevels ?? [];
        int[] accents = _settings.AccountAccentIndexes ?? [];
        _settings.DetachedAccounts ??= [];
        _settings.DetachedWindows ??= [];
        foreach (DetachedWindowSettings bounds in _settings.DetachedWindows
                     .Where(bounds => EntitlementPolicy.CanUseAccount(bounds.AccountNumber, _maxSessions)))
        {
            _savedDetachedBounds[bounds.AccountNumber] = bounds;
        }
        _settings.AccountNames = Enumerable.Range(0, 4).Select(index =>
        {
            string value = index < names.Length ? names[index].Trim() : string.Empty;
            return string.IsNullOrWhiteSpace(value) ? $"Account {index + 1}" : value[..Math.Min(value.Length, 24)];
        }).ToArray();
        _settings.AccountZoomLevels = Enumerable.Range(0, 4).Select(index =>
            index < zooms.Length && double.IsFinite(zooms[index]) ? Math.Round(Math.Clamp(zooms[index], .5, 1.5), 1) : 1.0).ToArray();
        _settings.AccountAccentIndexes = Enumerable.Range(0, 4).Select(index =>
            index < accents.Length ? ((accents[index] % 4) + 4) % 4 : index).ToArray();
    }

    // ------------------------------------------------------------------ library

    private GameLibrarySnapshot LoadLibrarySnapshot()
    {
        try
        {
            LibraryLoadResult result = _libraryStore.Load(
                () => LegacyLibraryMapping.CreateInitial(_settings, HasLegacyBrowserData),
                snapshot => LegacyLibraryMapping.EnsureCompatible(snapshot, _settings));
            _librarySavingEnabled = result.CanSave;
            _libraryNotice = result.Status switch
            {
                LibraryLoadStatus.RecoveredFromBackup =>
                    "DRIFTR restored your game library from its backup copy. " + PreservedText(result),
                LibraryLoadStatus.RebuiltAfterDamage =>
                    "DRIFTR could not read your game library and rebuilt it from your DRIFTR accounts. " + PreservedText(result),
                LibraryLoadStatus.NewerVersion =>
                    "Your game library was saved by a newer version of DRIFTR. It is shown read-only and left unchanged; changes made now are not saved.",
                _ => null
            };
            return result.Snapshot;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LibraryException)
        {
            _librarySavingEnabled = false;
            _libraryNotice = $"DRIFTR could not open your game library ({exception.GetType().Name}). Your DRIFTR accounts are shown; " +
                             "games and accounts added now are not saved. No file was deleted.";
            return LegacyLibraryMapping.CreateInitial(_settings, HasLegacyBrowserData);
        }
    }

    /// <summary>DRIFTR 1.x browser data on this computer (read-only check): only then is the 1.x game created.</summary>
    private static bool HasLegacyBrowserData => LegacyLibraryMapping.HasLegacyBrowserData(AppConfig.GetProfileDirectory);

    private static string PreservedText(LibraryLoadResult result) => result.PreservedFiles.Count == 0
        ? "No account browser data was changed."
        : $"The unreadable file was kept as {string.Join(", ", result.PreservedFiles.Select(Path.GetFileName))}. No account browser data was changed.";

    private void RegisterProfile(LibraryProfile profile) =>
        _sessionServices.Profiles.Add(LegacyLibraryMapping.ToSavedProfile(profile, AppConfig.ProfilesDirectory, AppConfig.GetProfileDirectory));

    private async void SaveLibrary()
    {
        if (!_librarySavingEnabled) return;
        try
        {
            await _libraryStore.SaveAsync(_library.ToSnapshot());
        }
        catch (LibraryConflictException)
        {
            // Another DRIFTR window saved first. Never overwrite its changes: stop saving from this window.
            _librarySavingEnabled = false;
            if (_shutdownStarted || IsRuntimeProbe) return;
            MessageBox.Show(this,
                "Your game library was changed by another DRIFTR window. To keep those changes, this window no longer " +
                "saves library changes. Your accounts keep running. Close this window and reopen DRIFTR to continue with " +
                "the latest library.",
                "Game Library", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception)
        {
            if (_librarySaveWarningShown || _shutdownStarted) return;
            _librarySaveWarningShown = true;
            MessageBox.Show(this,
                $"DRIFTR could not save your game library ({exception.GetType().Name}). Your accounts keep running; " +
                "the previous library file is kept. DRIFTR will try again with your next change.",
                "Game Library", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string? StartUrlOf(string gameId) => _library.FindGame(gameId)?.StartUrl;

    private bool IsEntitled(string profileId) =>
        _sessionServices.Profiles.Find(profileId)?.LegacySlot is not int slot ||
        _sessionServices.Sessions.Capacity.AllowsLegacySlot(slot);

    // ------------------------------------------------------------------ panels

    /// <summary>Configures a panel for one saved profile. Validates the start address before anything is wired.</summary>
    private void AdoptPanel(BrowserPanel panel, string profileId)
    {
        LibraryProfile profile = _library.FindProfile(profileId)
                                 ?? throw new InvalidOperationException("The account is not in the game library.");
        if (StartUrlOf(profile.GameId) is string url) panel.SetHomeUrl(url);
        panel.SetAccountName(profile.DisplayName);
        panel.SetZoom(profile.Zoom);
        panel.SetAccentIndex(profile.AccentIndex);
        panel.SetToolbarVisible(_toolbarVisible);
        panel.UseSessionServices(_sessionServices, profileId);
        panel.SetSessionEnabled(IsEntitled(profileId));
        SubscribePanel(panel);
        _panelsByProfile[profileId] = panel;
    }

    /// <summary>The browser host for a profile: its existing panel, or a new one (hidden until placed).</summary>
    private BrowserPanel PanelForStart(SavedProfile profile)
    {
        if (!_panelsByProfile.TryGetValue(profile.Id, out BrowserPanel? panel) || panel.IsDisposed)
        {
            panel = new BrowserPanel { AccountNumber = _workspace.PositionOf(profile.Id) ?? 1, Visibility = Visibility.Collapsed };
            AdoptPanel(panel, profile.Id);
            BrowserGrid.Children.Add(panel);
        }
        if (!ReferenceEquals(panel, _layoutExemptPanel) &&
            (_workspace.PositionOf(profile.Id) is not int position || !_shownAccounts.Contains(position)))
        {
            // WPF WebView2 needs a measured, connected control before controller initialization.
            // Keep the staging panel outside the window until the session manager publishes its outcome.
            _backgroundStarts.Add(panel);
            panel.IsHitTestVisible = false;
            panel.RenderTransform = new TranslateTransform(-10000, -10000);
            panel.Visibility = Visibility.Visible;
        }
        return panel;
    }

    private sealed class PanelHostFactory(MainWindow window) : ISessionBrowserHostFactory<CoreWebView2Environment>
    {
        public ISessionBrowserHost<CoreWebView2Environment> Create(SavedProfile profile) => window.PanelForStart(profile);
    }

    /// <summary>Removes a stopped profile's panel (account removed from the library). Never touches browser data.</summary>
    private void DiscardPanel(string profileId)
    {
        if (!_panelsByProfile.Remove(profileId, out BrowserPanel? panel)) return;
        UnsubscribePanel(panel);
        foreach ((int position, DetachedBrowserWindow window) in _detachedWindows.ToArray())
            if (ReferenceEquals(window.Panel, panel)) DockAccount(position);
        BrowserGrid.Children.Remove(panel);
        // A DRIFTR 1.x panel name must not keep a discarded panel reachable (its game may have been removed).
        for (int slot = 1; slot <= ProfileRegistry.LegacySlotCount; slot++)
            if (ReferenceEquals(FindName($"Account{slot}Panel"), panel)) UnregisterName($"Account{slot}Panel");
        panel.Dispose();
    }

    private string DisplayNameOf(string profileId) =>
        _library.FindProfile(profileId)?.DisplayName ?? _sessionServices.Profiles.Find(profileId)?.DisplayName ?? "This account";

    private void SyncPanelPosition(BrowserPanel panel, int position)
    {
        if (panel.AccountNumber == position) return;
        panel.AccountNumber = position; // resets the label to "Account N"; restore the account's name
        panel.SetAccountName(DisplayNameOf(panel.ProfileId));
    }

    // ------------------------------------------------------------------ entitlement and plan

    private void ConfigureEntitlements()
    {
        UpdateNumberedButtons();
        DuoButton.IsEnabled = EntitlementPolicy.CanUseLayout(LayoutMode.Duo, _maxSessions);
        DuoOrientationButton.IsEnabled = DuoButton.IsEnabled;
        QuadButton.IsEnabled = EntitlementPolicy.CanUseLayout(LayoutMode.Quad, _maxSessions);
        ThreeLayoutButton.IsEnabled = EntitlementPolicy.CanUseLayout(LayoutMode.Three, _maxSessions);
        Sidebar.AvailablePositions = _maxSessions;
        foreach (BrowserPanel panel in _panelsByProfile.Values) panel.SetSessionEnabled(IsEntitled(panel.ProfileId));
        UpdateDuoOrientationButton();
    }

    private string CurrentPlanLabel => BillingPolicy.GetPlanLabel(_licensingSession.License with { MaxSessions = _maxSessions });

    private void UpdatePlanDisplay()
    {
        string plan = CurrentPlanLabel;
        bool pro = _maxSessions > 1;
        PlanLabel.Text = _maxSessions == LayoutSlots.MaxSlotCount ? "ULTRA" : pro ? "PRO" : "FREE";
        PlanLabel.Foreground = (Brush)FindResource(pro ? "Brush.Positive" : "Brush.TextSecondary");
        PlanBadge.BorderBrush = (Brush)FindResource(pro ? "Brush.Positive" : "Brush.StrokeStrong");
        PlanBadge.Background = (Brush)FindResource(pro ? "Brush.PositiveSubtle" : "Brush.Raised");
        int active = _sessionServices.Sessions.ActiveCount;
        PlanBadge.ToolTip = active > _maxSessions
            ? UiText.Instance.Format("account.capacityConflict", active, _maxSessions)
            : UiText.Instance.Format("account.planCapacity", plan, _maxSessions);
        _sidebarModel.PlanText = plan;
        UpgradeButton.Visibility = _licenseCoordinator is not null &&
                                   BillingPolicy.ShouldShowUpgrade(_licensingSession.License)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Applies a new entitlement. An upgrade starts the DRIFTR 1.x accounts that the plan adds (as 1.x did) when
    /// their position is free. A downgrade stops nothing: sessions above the new limit keep running until the user
    /// stops them, and no new session starts until the count is below the limit.
    /// </summary>
    internal void ApplyLicensingSession(LicensingSession session)
    {
        int previous = _maxSessions;
        _licensingSession = session;
        bool fixtureCapacity = false;
        KeepsExperimentalCapacity(ref fixtureCapacity);
        if (!fixtureCapacity)
        {
            SessionCapacity capacity = CapacityFor(session.License);
            _maxSessions = capacity.MaxSessions;
            if (_maxSessions == LayoutSlots.MaxSlotCount && _positionCount < LayoutSlots.MaxSlotCount)
            {
                _sessionServices.Slots.Resize(LayoutSlots.MaxSlotCount);
                _positionCount = LayoutSlots.MaxSlotCount;
                InitializeCapacityChrome();
            }
            _popOutState.UpdateMaxSessions(_maxSessions);
            _sessionServices.Sessions.UpdateCapacity(capacity);
        }
        ConfigureEntitlements();
        UpdatePlanDisplay();
        bool gridApplied = false;
        ReapplySessionGrid(ref gridApplied);
        if (!gridApplied) ApplyLayout(EntitlementPolicy.EnforceLayout(_layout, _maxSessions));
        if (_legacyStartup && _maxSessions > previous) StartLegacyAccounts();
        RefreshSidebar();
    }

    /// <summary>DRIFTR 1.x behaviour: each entitled Account N starts in position N when that position is free.</summary>
    private void StartLegacyAccounts()
    {
        for (int slot = 1; slot <= Math.Min(_maxSessions, LegacyPositionCount); slot++)
        {
            string profileId = SavedProfile.LegacyId(slot);
            if (_library.FindProfile(profileId) is null) continue; // no 1.x account in this slot (new or emptied library)
            if (_workspace.ProfileAt(slot) is not null) continue;
            if (_sessionServices.Sessions.CanStart(profileId) != SessionStartDecision.Started) continue;
            _ = StartAtPositionAsync(profileId, slot, reveal: false);
        }
    }

    private void UpgradeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_licenseCoordinator is null || !BillingPolicy.ShouldShowUpgrade(_licensingSession.License)) return;
        var dialog = new UpgradeDialog(_licenseCoordinator) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ConfirmedSession is not null)
        {
            ApplyLicensingSession(dialog.ConfirmedSession);
        }
    }

    private void RestoreWindowSettings()
    {
        if (double.IsFinite(_settings.WindowWidth) && _settings.WindowWidth >= MinWidth) Width = _settings.WindowWidth;
        if (double.IsFinite(_settings.WindowHeight) && _settings.WindowHeight >= MinHeight) Height = _settings.WindowHeight;
        if (_settings.WindowLeft is double left && _settings.WindowTop is double top && IsPositionVisible(left, top))
        {
            WindowStartupLocation = WindowStartupLocation.Manual; Left = left; Top = top;
        }
        if (_settings.IsMaximized) WindowState = WindowState.Maximized;
    }

    private static bool IsPositionVisible(double left, double top) => double.IsFinite(left) && double.IsFinite(top) &&
        left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
        top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80 &&
        left + 80 > SystemParameters.VirtualScreenLeft && top + 80 > SystemParameters.VirtualScreenTop;

    // ------------------------------------------------------------------ session commands (all through the workspace)

    /// <summary>
    /// Where a new start goes: the first empty position the plan shows, else the first position whose profile is
    /// not running (a failed or stopped placeholder), else the background. Never displaces a running session.
    /// </summary>
    private int? PositionForNewStart()
    {
        int visible = NewStartPositionLimit;
        if (_workspace.FirstEmptyPosition(visible) is int empty) return empty;
        for (int position = 1; position <= visible; position++)
        {
            string? occupant = _workspace.ProfileAt(position);
            if (occupant is not null && _workspace.IsReserved(occupant) &&
                _sessionServices.Sessions.GetStatus(occupant) is not ProfileSessionStatus.Starting)
                return position;
        }
        return null;
    }

    private Task<SessionOperationResult> StartProfileAsync(string profileId)
    {
        int? position = PositionForNewStart();
        return position is int target
            ? StartAtPositionAsync(profileId, target, reveal: true)
            : StartInBackgroundAsync(profileId);
    }

    private async Task<SessionOperationResult> StartAtPositionAsync(string profileId, int position, bool reveal)
    {
        if (reveal && !_detachedWindows.ContainsKey(position)) RevealPosition(position);
        SessionOperationResult result = await _workspace.StartAsync(profileId, position, NewStartPositionLimit);
        AfterStart(profileId, result);
        return result;
    }

    private async Task<SessionOperationResult> StartInBackgroundAsync(string profileId)
    {
        SessionOperationResult result = await _workspace.StartAsync(profileId, background: true);
        AfterStart(profileId, result);
        return result;
    }

    private void AfterStart(string profileId, SessionOperationResult result)
    {
        if (result.Succeeded)
        {
            _library.TouchProfile(profileId, DateTimeOffset.UtcNow);
            SaveLibrary();
        }
        else if (result.Outcome == SessionOperationOutcome.Failed)
        {
            PanelOf(profileId)?.ShowStartFailure(result.Detail);
        }
        else if (result.Outcome == SessionOperationOutcome.Rejected && result.Decision is SessionStartDecision decision && !_shutdownStarted)
        {
            ShowStartRejected(profileId, decision);
        }
        QueueRefresh();
    }

    internal string? LastStartRejection { get; private set; }

    private static bool IsRuntimeProbe => !AppConfig.IsPublicRelease &&
        string.Equals(Environment.GetEnvironmentVariable("DRIFTR_RUNTIME_PROBE"), "1", StringComparison.Ordinal);

    private void ShowStartRejected(string profileId, SessionStartDecision decision)
    {
        string name = DisplayNameOf(profileId);
        UiText text = UiText.Instance;
        string message = decision switch
        {
            SessionStartDecision.LimitReached => text.Format("account.start.limit", _maxSessions, name),
            SessionStartDecision.ProfileNotEntitled => text.Format("account.start.plan", name),
            SessionStartDecision.AlreadyActive => text.Format("account.start.active", name),
            SessionStartDecision.ShuttingDown => text["account.start.closing"],
            _ => text.Format("account.start.failed", name)
        };
        LastStartRejection = message;
        if (IsRuntimeProbe) return; // automation cannot answer a modal message box
        MessageBox.Show(this, message, text["account.start.title"], MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task RetryProfileAsync(string profileId)
    {
        SessionOperationResult result = await _workspace.RetryAsync(profileId);
        if (result.Outcome == SessionOperationOutcome.NotApplicable &&
            _sessionServices.Sessions.GetStatus(profileId) is ProfileSessionStatus.NotRunning or ProfileSessionStatus.Sleeping)
        {
            // A stopped panel's Start button: start it where it was shown, or like a new start.
            int? position = _workspace.PositionOf(profileId);
            result = position is int target
                ? await StartAtPositionAsync(profileId, target, reveal: false)
                : await StartProfileAsync(profileId);
            return;
        }
        AfterStart(profileId, result);
    }

    internal async Task StopProfileAsync(string profileId, bool confirm)
    {
        if (!_sessionServices.Sessions.IsActive(profileId)) return;
        if (confirm && MessageBox.Show(this,
                $"Stop {DisplayNameOf(profileId)}?\n\nIts browser closes and the session no longer counts toward your limit. " +
                "Anything open in it, including a game, is disconnected. Its sign-in and browser data are kept.",
                "Stop Account", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        await _workspace.StopAsync(profileId);
        QueueRefresh();
    }

    /// <summary>Brings a position on screen: focuses its pop-out window or shows it in the current layout.</summary>
    private void RevealPosition(int position)
    {
        if (!CanUsePosition(position)) return;
        if (_detachedWindows.TryGetValue(position, out DetachedBrowserWindow? detached))
        {
            if (detached.WindowState == WindowState.Minimized) detached.WindowState = WindowState.Normal;
            detached.Activate();
            return;
        }
        if (_shownAccounts.Contains(position)) { SelectAccount(position); return; }
        SelectPositionInLayout(position);
    }

    private void SelectPositionInLayout(int account)
    {
        if (_layout == LayoutMode.Duo)
        {
            int previouslySelected = _selectedAccount;
            if (account != _duoAccount1 && account != _duoAccount2)
            {
                if (previouslySelected == _duoAccount1) _duoAccount1 = account;
                else _duoAccount2 = account;
            }
            _selectedAccount = account;
            ShowDuo();
        }
        else if (_layout == LayoutMode.Three)
        {
            if (_workspaceThreeOmitted == account)
                _workspaceThreeOmitted = _selectedAccount == account ? _shownAccounts.First() : _selectedAccount;
            _threeLargeAccount = account;
            _selectedAccount = account;
            ShowThree();
        }
        else ShowSolo(account);
    }

    // ------------------------------------------------------------------ sidebar

    private async void Sidebar_ActionRequested(object? sender, SidebarActionEventArgs e)
    {
        if (_repairInProgress || _restartInProgress || _shutdownStarted) return;
        try
        {
            await HandleSidebarActionAsync(e);
        }
        catch (LibraryException exception)
        {
            MessageBox.Show(this, exception.Message, "Game Library", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            QueueRefresh();
        }
    }

    /// <summary>Runs a sidebar action exactly as a click would (used by the synthetic screenshot probe).</summary>
    internal async Task RunSidebarActionAsync(SidebarActionEventArgs e)
    {
        try { await HandleSidebarActionAsync(e); }
        finally { QueueRefresh(); }
    }

    private async Task HandleSidebarActionAsync(SidebarActionEventArgs e)
    {
        string id = e.Id ?? string.Empty;
        switch (e.Action)
        {
            case SidebarAction.AddGame: await AddGameAsync(); break;
            case SidebarAction.EditGame: EditGame(id); break;
            case SidebarAction.RemoveGame: RemoveGame(id); break;
            case SidebarAction.MoveGameUp: _library.MoveGame(id, -1); SaveLibrary(); break;
            case SidebarAction.MoveGameDown: _library.MoveGame(id, 1); SaveLibrary(); break;
            case SidebarAction.AddAccount: await AddAccountAsync(id); break;
            case SidebarAction.RenameAccount: RenameAccount(id); break;
            case SidebarAction.RemoveAccount: RemoveAccount(id); break;
            case SidebarAction.MoveAccountUp: _library.MoveProfile(id, -1); SaveLibrary(); break;
            case SidebarAction.MoveAccountDown: _library.MoveProfile(id, 1); SaveLibrary(); break;
            case SidebarAction.Start: await StartProfileAsync(id); break;
            case SidebarAction.Stop: await StopProfileAsync(id, confirm: true); break;
            case SidebarAction.Retry: await RetryProfileAsync(id); break;
            case SidebarAction.Select: SelectProfile(id); break;
            case SidebarAction.SelectGame: SelectGameGroup(id); break;
            case SidebarAction.ShowInPosition: _groupNavigation.SelectProfile(_library, id); ShowProfileInPosition(id, e.Position); break;
            case SidebarAction.MoveToBackground: _workspace.MoveToBackground(id); break;
            case SidebarAction.FavoriteGame: AddPremiumFavorite(new(Workspaces.FavoriteKind.Game, id)); break;
            case SidebarAction.FavoriteAccount: AddPremiumFavorite(new(Workspaces.FavoriteKind.Profile, id)); break;
            case SidebarAction.ToggleGame: _sidebarModel.SetExpanded(id, !_sidebarModel.IsExpanded(id)); RememberCollapsedGames(); RefreshSidebar(); break;
        }
    }

    /// <summary>
    /// Adds a game. A new game has no accounts yet, so DRIFTR asks for its first account right away (the user can
    /// cancel); see <see cref="AddAccountAsync"/>.
    /// </summary>
    private async Task AddGameAsync()
    {
        int color = _library.Games.Count % LibraryRules.ColorCount;
        var dialog = new GameEditorDialog(UiText.Instance["library.addGame.title"], null, null, color, addressOptional: false) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.GameUrl is null) return;
        LibraryGame game = AddGameCore(dialog.GameName, dialog.GameUrl, dialog.ColorIndex);
        await AddAccountAsync(game.Id);
    }

    /// <summary>Adds a validated game (the dialog's path; also used by the synthetic screenshot probe).</summary>
    internal LibraryGame AddGameCore(string name, string url, int colorIndex)
    {
        LibraryGame game = _library.AddGame(name, url, colorIndex);
        _sidebarModel.SetExpanded(game.Id, true);
        _groupNavigation.SelectGame(game.Id);
        SaveLibrary();
        QueueRefresh();
        return game;
    }

    /// <summary>
    /// Edits any game: name, address and colour. Every game is the user's own; the game holding the DRIFTR 1.x
    /// accounts shows the address it uses (stored from now on like any other).
    /// </summary>
    private void EditGame(string gameId)
    {
        if (_library.FindGame(gameId) is not { } game) return;
        string address = game.StartUrl ?? AppConfig.BrowserHomeUrl;
        var dialog = new GameEditorDialog(UiText.Instance["library.editGame.title"], game.DisplayName, address, game.ColorIndex, addressOptional: false) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.GameUrl is null) return;
        // An unchanged address of the built-in game stays unstored, so DRIFTR 2.0-2.1.0 read the library exactly as before.
        string? url = game.StartUrl is null && dialog.GameUrl == new Uri(address).AbsoluteUri ? null : dialog.GameUrl;
        EditGameCore(gameId, dialog.GameName, url, dialog.ColorIndex);
    }

    /// <summary>Applies a validated edit (the dialog's path; also used by the synthetic runtime probe). The id never changes.</summary>
    internal LibraryGame EditGameCore(string gameId, string name, string? url, int colorIndex)
    {
        LibraryGame updated = _library.UpdateGame(gameId, name, url, colorIndex);
        // Open browsers keep their current page; Home and the next start use the new address.
        foreach (LibraryProfile profile in _library.ProfilesOf(gameId))
            if (_panelsByProfile.TryGetValue(profile.Id, out BrowserPanel? panel) && updated.StartUrl is string start) panel.SetHomeUrl(start);
        SaveLibrary();
        QueueRefresh();
        return updated;
    }

    private void RemoveGame(string gameId)
    {
        if (_library.FindGame(gameId) is not { } game) return;
        UiText text = UiText.Instance;
        IReadOnlyList<LibraryProfile> profiles = _library.ProfilesOf(gameId);
        if (profiles.Any(profile => _sessionServices.Sessions.IsActive(profile.Id)))
        {
            MessageBox.Show(this, text.Format("library.removeGame.running", game.DisplayName), text["library.removeGame.title"],
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string accounts = profiles.Count == 0 ? text["library.removeGame.none"]
            : text.Format("library.removeGame.some", profiles.Count) + " " + text["library.removeGame.data"];
        string legacy = game.IsBuiltIn ? "\n\n" + text["library.removeGame.legacy"] : string.Empty;
        if (MessageBox.Show(this, text.Format("library.removeGame.confirm", game.DisplayName) + "\n\n" + accounts + legacy,
                text["library.removeGame.title"], MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        RemoveGameCore(gameId);
    }

    /// <summary>Removes a confirmed game and its saved accounts (also used by the synthetic runtime probe).</summary>
    internal IReadOnlyList<LibraryProfile> RemoveGameCore(string gameId)
    {
        IReadOnlyList<LibraryProfile> removed = _library.RemoveGame(gameId, _sessionServices.Sessions.IsActive);
        foreach (LibraryProfile profile in removed) ForgetProfile(profile.Id);
        SaveLibrary();
        QueueRefresh();
        return removed;
    }

    /// <summary>
    /// Adds an account to a game. The first account of the library is started at once, so a new user goes from
    /// "add game" to a running game in two dialogs; later accounts are only saved (no memory used until started).
    /// </summary>
    private async Task AddAccountAsync(string gameId)
    {
        if (_library.FindGame(gameId) is not { } game) return;
        UiText text = UiText.Instance;
        int next = _library.ProfilesOf(gameId).Count + 1;
        var dialog = new AccountNameDialog(text["library.addAccount.title"], text.Format("library.account.prompt", game.DisplayName),
            text.Format("library.account.default", next)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await AddAccountAndStartFirstAsync(gameId, dialog.AccountName);
    }

    /// <summary>
    /// Saves an account; the library's very first account also starts at once when no session is running (the
    /// dialog's path; also used by the synthetic runtime probe). The start goes through the session manager, so
    /// the FREE, PRO and ULTRA limits apply exactly as for any other start.
    /// </summary>
    internal async Task<LibraryProfile> AddAccountAndStartFirstAsync(string gameId, string name)
    {
        bool first = _library.Profiles.Count == 0;
        LibraryProfile profile = AddAccountCore(gameId, name);
        if (first && _sessionServices.Sessions.ActiveCount == 0) await StartProfileAsync(profile.Id);
        return profile;
    }

    /// <summary>Adds a saved account (the dialog's path; also used by the synthetic screenshot probe). Creates no browser.</summary>
    internal LibraryProfile AddAccountCore(string gameId, string name)
    {
        LibraryProfile profile = _library.AddProfile(gameId, name);
        try
        {
            RegisterProfile(profile);
        }
        catch (InvalidOperationException)
        {
            _library.RemoveProfile(profile.Id, _ => false);
            throw new LibraryException(LibraryErrorCode.StorageCollision, "That account could not be added because its storage is already in use. Nothing was changed.");
        }
        _sidebarModel.SetExpanded(gameId, true);
        SaveLibrary();
        QueueRefresh();
        return profile;
    }

    private void RenameAccount(string profileId)
    {
        if (_library.FindProfile(profileId) is not { } profile) return;
        UiText text = UiText.Instance;
        var dialog = new AccountNameDialog(text["library.renameAccount.title"], text["library.account.name"], profile.DisplayName) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        ApplyAccountName(profile, dialog.AccountName);
    }

    private void ApplyAccountName(LibraryProfile profile, string name)
    {
        _library.RenameProfile(profile.Id, name);
        if (profile.LegacySlot is int slot)
        {
            // Keep settings.json in step so DRIFTR 1.x shows the same name.
            _settings.AccountNames[slot - 1] = name[..Math.Min(name.Length, 24)];
        }
        if (_panelsByProfile.TryGetValue(profile.Id, out BrowserPanel? panel)) panel.SetAccountName(name);
        SaveLibrary();
    }

    private void RemoveAccount(string profileId)
    {
        if (_library.FindProfile(profileId) is not { LegacySlot: null } profile) return;
        UiText text = UiText.Instance;
        if (_sessionServices.Sessions.IsActive(profileId))
        {
            MessageBox.Show(this, text.Format("library.removeAccount.running", profile.DisplayName), text["library.removeAccount.title"],
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string folder = LibraryRules.LibraryProfileFolder(AppConfig.ProfilesDirectory, profile.StorageKey);
        if (MessageBox.Show(this,
                text.Format("library.removeAccount.confirm", profile.DisplayName) + "\n\n" + text["library.removeAccount.data"] + "\n" + folder,
                text["library.removeAccount.title"], MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        _library.RemoveProfile(profileId, _sessionServices.Sessions.IsActive);
        ForgetProfile(profileId);
        SaveLibrary();
    }

    /// <summary>Forgets a removed library account: position, panel and registry entry. Browser data is kept.</summary>
    private void ForgetProfile(string profileId)
    {
        _workspace.ForgetPosition(profileId);
        DiscardPanel(profileId);
        // A DRIFTR 1.x account leaves the library only with its game (the user removed that game).
        _sessionServices.Profiles.Remove(profileId, includingLegacy: true);
    }

    /// <summary>Selecting a game group (its sidebar row or rail tile): the numbered buttons now follow it.</summary>
    private void SelectGameGroup(string gameId)
    {
        if (_library.FindGame(gameId) is null) return;
        if (_groupNavigation.SelectGame(gameId)) UpdateHeaderButtons();
    }

    private void SelectProfile(string profileId)
    {
        _groupNavigation.SelectProfile(_library, profileId);
        if (_workspace.PositionOf(profileId) is int position)
        {
            RevealPosition(position);
            return;
        }
        if (_sessionServices.Sessions.GetStatus(profileId) == ProfileSessionStatus.Running)
            ShowProfileInPosition(profileId, _selectedAccount);
    }

    private void ShowProfileInPosition(string profileId, int position)
    {
        if (!CanUsePosition(position)) return;
        SessionOperationResult result = _workspace.Show(profileId, position);
        if (result.Succeeded) RevealPosition(position);
    }

    private void RefreshSidebar()
    {
        foreach ((string id, BrowserPanel panel) in _panelsByProfile)
            if (_library.FindProfile(id) is { } profile && _library.FindGame(profile.GameId) is { } game)
                panel.SetGameIdentity(game.DisplayName, game.ColorIndex);
        foreach (DetachedBrowserWindow detached in _detachedWindows.Values) detached.RenderTitle();
        SessionManager sessions = _sessionServices.Sessions;
        string? selected = _workspace.ProfileAt(_selectedAccount);
        _sidebarModel.Refresh(_library, new SidebarSessionView(
            sessions.GetStatus,
            id => sessions.Find(id)?.Presence,
            PlacementOf,
            sessions.CanStart,
            IsEntitled,
            sessions.ActiveCount,
            sessions.MaxSessions,
            selected,
            sessions.Counts()));
        RefreshArrangementProjection();
        RefreshCapacityChrome();
        UpdateNumberedButtons();
        RefreshWelcome();
    }

    /// <summary>
    /// The first-run guidance over the browser area while the library has no account: add a game, then its first
    /// account (which starts at once). Hidden as soon as any account exists; it never starts anything by itself.
    /// </summary>
    private void RefreshWelcome()
    {
        UiText text = UiText.Instance;
        _welcomeGameId = null;
        if (_library.Profiles.Count > 0)
        {
            WelcomePanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (_library.Games.FirstOrDefault() is { } game)
        {
            _welcomeGameId = game.Id;
            WelcomeGlyph.Text = ""; // contact
            WelcomeTitle.Text = text["welcome.account.title"];
            WelcomeBody.Text = text.Format("welcome.account.body", game.DisplayName);
            WelcomeActionText.Text = text["welcome.addAccount"];
        }
        else
        {
            WelcomeGlyph.Text = ""; // game
            WelcomeTitle.Text = text["welcome.title"];
            WelcomeBody.Text = text["welcome.body"];
            WelcomeActionText.Text = text["welcome.addGame"];
        }
        AutomationProperties.SetName(WelcomeAction, WelcomeActionText.Text);
        WelcomePanel.Visibility = Visibility.Visible;
    }

    private string? _welcomeGameId;

    private async void WelcomeAction_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_welcomeGameId is string gameId) await AddAccountAsync(gameId);
            else await AddGameAsync();
        }
        catch (LibraryException exception)
        {
            MessageBox.Show(this, LibraryText.Error(exception.Message), "DRIFTR", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { QueueRefresh(); }
    }

    private string PlacementOf(string profileId)
    {
        UiText text = UiText.Instance;
        if (_workspace.PositionOf(profileId) is not int position) return text["placement.none"];
        if (_detachedWindows.ContainsKey(position)) return text["placement.popout"];
        return _shownAccounts.Contains(position) ? text.Format("placement.position", position) : text.Format("placement.hidden", position);
    }

    /// <summary>Coalesces session and position changes into one layout and sidebar update.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued || _shutdownComplete) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            if (_shutdownComplete) return;
            if (!_repairInProgress && !_restartInProgress) DockChangedPopOuts();
            if (!_shutdownStarted) ShowCurrentLayoutAfterReplacement();
            RefreshSidebar();
        }, DispatcherPriority.Normal);
    }

    /// <summary>A pop-out window shows one position. When that position's profile changes, its window docks back.</summary>
    private void DockChangedPopOuts()
    {
        foreach ((int position, DetachedBrowserWindow window) in _detachedWindows.ToArray())
            if (!ReferenceEquals(PanelAt(position), window.Panel)) DockAccount(position, applyLayout: false);
    }

    // ------------------------------------------------------------------ top bar

    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string value } || !int.TryParse(value, out int number)) return;
        if (NumberedTarget(number) is not { IsEnabled: true } target) return;
        if (target.Position is not int account)
        {
            // A background session of the active group: shown in the selected position (nothing restarts).
            ShowProfileInPosition(target.ProfileId!, _selectedAccount);
            return;
        }
        if (_detachedWindows.TryGetValue(account, out DetachedBrowserWindow? detached))
        {
            if (detached.WindowState == WindowState.Minimized) detached.WindowState = WindowState.Normal;
            detached.Activate();
            return;
        }
        SelectPositionInLayout(account);
    }

    /// <summary>Numbered button or Ctrl+N (1-4) in the active game group.</summary>
    private GroupNavigationTarget? NumberedTarget(int number) =>
        number is >= 1 and <= GroupNavigation.ButtonCount ? NumberedTargets()[number - 1] : null;

    private IReadOnlyList<GroupNavigationTarget> NumberedTargets() =>
        _groupNavigation.Targets(
            _library,
            CanUsePosition(_selectedAccount) ? PanelAt(_selectedAccount)?.ProfileId : null,
            _workspace.PositionOf,
            id => _sessionServices.Sessions.GetStatus(id) == ProfileSessionStatus.Running,
            CanUsePosition,
            Math.Min(_maxSessions, GroupNavigation.ButtonCount));

    private void SoloButton_Click(object sender, RoutedEventArgs e) => ShowSolo(_selectedAccount);
    private void DuoButton_Click(object sender, RoutedEventArgs e) { if (DuoButton.IsEnabled) ShowDuo(); }
    private void DuoOrientationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!DuoOrientationButton.IsEnabled) return;
        _duoOrientation = _duoOrientation == DuoOrientation.Horizontal
            ? DuoOrientation.Vertical
            : DuoOrientation.Horizontal;
        UpdateDuoOrientationButton();
        if (_layout == LayoutMode.Duo) ShowDuo();
    }
    private void QuadButton_Click(object sender, RoutedEventArgs e) { if (QuadButton.IsEnabled) ShowQuad(); }
    private void ThreeLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_popOutState.DockedAccounts.Count != 3 && _layout != LayoutMode.Three) return;
        ThreeSessionLayout[] layouts = Enum.GetValues<ThreeSessionLayout>();
        _threeLayout = layouts[(Array.IndexOf(layouts, _threeLayout) + 1) % layouts.Length];
        UpdateThreeLayoutButton();
        ShowThree();
    }
    private void RestoreAllButton_Click(object sender, RoutedEventArgs e) => RestoreAllDetached();
    private async void RestartSessionButton_Click(object sender, RoutedEventArgs e)
    {
        int account = _selectedAccount;
        if (!_diagnosticsOptions.Enabled || _restartInProgress ||
            !CanUsePosition(account) || PanelAt(account) is not { IsBrowserInitialized: true }) return;
        if (MessageBox.Show(this,
                $"Restart the browser session in position {account}?\n\nThis will restart only this browser session. The website may require you to sign in again. Other DRIFTR sessions will remain running.",
                "Restart Session Diagnostic", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        try
        {
            RestartSessionButton.IsEnabled = false;
            SessionRestartResult result = await DiagnosticRestartSessionAsync(account);
            MessageBox.Show(this,
                $"Position {account} browser lifecycle restarted.\nOld process group exited: {result.Shutdown.AllCapturedProcessesExited}\n" +
                $"Warm-up working-set change: {result.ReclaimedWorkingSetBytes / 1048576d:+0.0;-0.0;0.0} MB " +
                $"({result.ReclaimedWorkingSetPercent:+0.0;-0.0;0.0}%)." +
                (result.Succeeded ? string.Empty : $"\nNavigation did not complete: {result.Error}") +
                "\n\nThis is diagnostic evidence, not a leak conclusion.",
                "Restart Session Diagnostic", MessageBoxButton.OK,
                result.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Position {account} could not be restarted. Other sessions were left running.\n\n{exception.Message}",
                "Restart Session Diagnostic", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RestartSessionButton.IsEnabled = true;
        }
    }
    private void ToolbarButton_Click(object sender, RoutedEventArgs e) => ToggleToolbars();
    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(isManual: true);
    private void SignOutButton_Click(object sender, RoutedEventArgs e) => SignOutRequested?.Invoke(this, EventArgs.Empty);

    private void SignOutEverywhereButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Sign out of DRIFTR on every device? Browser profiles will not be deleted.",
                "Sign Out Everywhere", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            SignOutEverywhereRequested?.Invoke(this, EventArgs.Empty);
    }

    private void DeactivateButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Deactivate this device and sign out? Your browser profiles will remain on this computer.",
                "Deactivate Device", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            DeactivateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ReloadAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Reload all open sessions?", "Reload Sessions", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            foreach (BrowserPanel panel in _panelsByProfile.Values.Where(panel => panel.IsBrowserInitialized).ToArray()) panel.Refresh();
    }

    // ------------------------------------------------------------------ panel events

    private int? PositionOfPanel(object? sender) =>
        sender is BrowserPanel panel && _workspace.PositionOf(panel.ProfileId) is int position &&
        ReferenceEquals(PanelAt(position), panel)
            ? position
            : null;

    private void Panel_Activated(object? sender, EventArgs e)
    {
        if (PositionOfPanel(sender) is int position && CanUsePosition(position)) SelectAccount(position, userSelection: true);
    }

    private void Panel_MaximizeRequested(object? sender, EventArgs e)
    {
        if (_repairInProgress) return;
        if (PositionOfPanel(sender) is not int position || !CanUsePosition(position)) return;
        if (_detachedWindows.TryGetValue(position, out DetachedBrowserWindow? detached))
        {
            detached.WindowState = detached.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }
        if (_layout == LayoutMode.Solo && _selectedAccount == position && _maxSessions >= LegacyPositionCount) ShowQuad();
        else ShowSolo(position);
    }

    private void Panel_PopOutRequested(object? sender, EventArgs e)
    {
        if (_repairInProgress) return;
        if (PositionOfPanel(sender) is int position) DetachAccount(position);
    }

    private void Panel_RenameRequested(object? sender, EventArgs e)
    {
        if (sender is not BrowserPanel panel || _library.FindProfile(panel.ProfileId) is not { } profile) return;
        var dialog = new AccountNameDialog("Rename Account", "Account name", profile.DisplayName) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            try { ApplyAccountName(profile, dialog.AccountName); }
            catch (LibraryException exception)
            {
                MessageBox.Show(this, exception.Message, "Rename Account", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            QueueRefresh();
        }
    }

    private async void Panel_RepairRequested(object? sender, EventArgs e)
    {
        if (_repairInProgress || _restartInProgress || PositionOfPanel(sender) is not int position ||
            sender is not BrowserPanel { IsBrowserInitialized: true } || !CanUsePosition(position)) return;
        SelectAccount(position);
        if (RepairWouldLoseSession)
        {
            MessageBox.Show(this,
                $"More sessions are open than your plan includes ({_sessionServices.Sessions.ActiveCount} of {_sessionServices.Sessions.MaxSessions}). " +
                "Repair closes this session and starts it again, and the new start would not be allowed. Stop another session first; nothing was changed.",
                "Repair Session", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new RepairSessionDialog(position) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        try
        {
            SessionRepairResult result = await RepairSessionAsync(position);
            string name = DisplayNameOf(PanelAt(position)?.ProfileId ?? string.Empty);
            string message = result.NavigationCompleted
                ? $"{name} was repaired. Temporary browser cache for this session was cleared.\n\nIf the website asks, sign in again."
                : $"{name}'s temporary browser cache was cleared, but its start page did not finish loading. Try Home or restart DRIFTR.";
            MessageBox.Show(this, message, "Repair Session", MessageBoxButton.OK,
                result.NavigationCompleted ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch
        {
            bool cacheWasCleared = PanelAt(position)?.RepairCacheClearCompleted == true;
            MessageBox.Show(this,
                cacheWasCleared
                    ? "DRIFTR cleared this session's temporary cache, but couldn't reopen the session. Restart DRIFTR and try again."
                    : "DRIFTR couldn't repair this session. Your browser data was not reset. Try again or restart DRIFTR.",
                "Repair Session", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void Panel_RetryRequested(object? sender, EventArgs e)
    {
        if (sender is not BrowserPanel panel || _repairInProgress || _restartInProgress || _shutdownStarted) return;
        await RetryProfileAsync(panel.ProfileId);
    }

    private void Panel_ZoomChanged(object? sender, EventArgs e)
    {
        if (sender is not BrowserPanel panel || _library.FindProfile(panel.ProfileId) is not { } profile) return;
        if (profile.LegacySlot is int slot) _settings.AccountZoomLevels[slot - 1] = panel.ZoomFactor;
        _library.SetProfileView(profile.Id, panel.ZoomFactor, panel.AccentIndex);
        SaveLibrary();
    }

    private void Panel_AccentChanged(object? sender, EventArgs e)
    {
        if (sender is not BrowserPanel panel || _library.FindProfile(panel.ProfileId) is not { } profile) return;
        if (profile.LegacySlot is int slot) _settings.AccountAccentIndexes[slot - 1] = panel.AccentIndex;
        _library.SetProfileView(profile.Id, panel.ZoomFactor, panel.AccentIndex);
        SaveLibrary();
        QueueRefresh();
    }

    private void Panel_ShortcutRequested(object? sender, BrowserShortcutEventArgs e) => e.Handled = HandleShortcut(e.Key, e.Modifiers);

    private void SelectAccount(int account, bool userSelection = false)
    {
        if (!CanUsePosition(account)) return;
        bool changed = _selectedAccount != account;
        _selectedAccount = account;
        BrowserPanel? selected = PanelAt(account);
        // Selecting an account makes its game group active. Layout refreshes re-select the same account; they
        // must not undo a group the user chose in the sidebar, so only a real change (or a click) moves it.
        string? profileId = selected?.ProfileId;
        if (userSelection || changed || profileId != _navigationProfileId)
            _groupNavigation.SelectProfile(_library, profileId);
        _navigationProfileId = profileId;
        foreach (BrowserPanel panel in _panelsByProfile.Values) panel.IsSelected = ReferenceEquals(panel, selected);
        UpdateHeaderButtons();
        if (changed) QueueRefresh();
    }

    private void SubscribePanel(BrowserPanel panel)
    {
        panel.Activated += Panel_Activated;
        panel.MaximizeRequested += Panel_MaximizeRequested;
        panel.PopOutRequested += Panel_PopOutRequested;
        panel.RenameRequested += Panel_RenameRequested;
        panel.RepairRequested += Panel_RepairRequested;
        panel.RetryRequested += Panel_RetryRequested;
        panel.ZoomChanged += Panel_ZoomChanged;
        panel.AccentChanged += Panel_AccentChanged;
        panel.ShortcutRequested += Panel_ShortcutRequested;
    }

    private void UnsubscribePanel(BrowserPanel panel)
    {
        panel.Activated -= Panel_Activated;
        panel.MaximizeRequested -= Panel_MaximizeRequested;
        panel.PopOutRequested -= Panel_PopOutRequested;
        panel.RenameRequested -= Panel_RenameRequested;
        panel.RepairRequested -= Panel_RepairRequested;
        panel.RetryRequested -= Panel_RetryRequested;
        panel.ZoomChanged -= Panel_ZoomChanged;
        panel.AccentChanged -= Panel_AccentChanged;
        panel.ShortcutRequested -= Panel_ShortcutRequested;
    }

    // ------------------------------------------------------------------ repair and diagnostic restart

    /// <summary>
    /// After a downgrade more sessions may run than the plan includes (nothing is stopped automatically). Repair
    /// stops a session and starts it again; that restart would be refused, so repair is not offered then.
    /// </summary>
    private bool RepairWouldLoseSession => _sessionServices.Sessions.ActiveCount > _sessionServices.Sessions.MaxSessions;

    /// <summary>
    /// Repair Session: stops the session in a position through the workspace (its position stays reserved), waits
    /// for its browser processes to exit, then starts the same profile in a fresh panel that clears the temporary
    /// disk cache before its first navigation. Sign-in data is kept. Other sessions are not touched.
    /// </summary>
    public async Task<SessionRepairResult> RepairSessionAsync(int accountNumber)
    {
        if (!CanUsePosition(accountNumber))
            throw new InvalidOperationException($"Position {accountNumber} is not available for this entitlement.");
        if (_repairInProgress || _restartInProgress)
            throw new InvalidOperationException("Another session lifecycle operation is already in progress.");
        if (RepairWouldLoseSession)
            throw new InvalidOperationException("More sessions are open than the plan includes; the repaired session could not start again.");

        BrowserPanel oldPanel = PanelAt(accountNumber)
                                ?? throw new InvalidOperationException($"Position {accountNumber} has no session.");
        if (!oldPanel.IsBrowserInitialized)
            throw new InvalidOperationException($"Position {accountNumber} is not initialized.");

        _repairInProgress = true;
        Guid repairId = Guid.NewGuid();
        string profileId = oldPanel.ProfileId;
        bool wasDetached = _detachedWindows.TryGetValue(accountNumber, out DetachedBrowserWindow? detachedWindow);
        DetachedWindowSettings? detachedBounds = wasDetached ? detachedWindow!.CaptureBounds() : null;
        string profileBefore = Path.GetFullPath(oldPanel.ProfilePath);
        AccountMemorySnapshot before = oldPanel.CaptureMemoryDiagnostics(wasDetached);
        AccountMemorySnapshot[] otherBefore = CaptureAccountMemoryDiagnostics()
            .Where(snapshot => snapshot.AccountNumber != accountNumber).ToArray();
        BrowserPanel? replacement = null;
        SetRepairUiState(true, accountNumber);
        await Dispatcher.Yield(DispatcherPriority.Render);

        try
        {
            if (wasDetached)
            {
                _savedDetachedBounds[accountNumber] = detachedBounds!;
                _detachedWindows.Remove(accountNumber);
                detachedWindow!.DockBackRequested -= DetachedWindow_DockBackRequested;
                _ = detachedWindow.ReleasePanel();
                detachedWindow.CloseWithoutDocking();
            }

            BrowserShutdownResult shutdown = await StopForReplacementAsync(profileId, before);
            RemoveReplacedPanel(oldPanel);
            if (!shutdown.AllCapturedProcessesExited)
                throw new InvalidOperationException(
                    $"The old position {accountNumber} WebView2 process group did not terminate naturally within the repair timeout.");

            replacement = CreateReplacementPanel(profileId, accountNumber, null, clearDiskCacheBeforeNavigation: true);
            replacement.IsEnabled = false;
            replacement.SetLifecycleControlsEnabled(false);
            // A WPF WebView2 initialized inside a detached top-level window may be torn down when
            // that source window later closes. Initialize it in the main visual tree, as normal
            // DRIFTR sessions are, and move it to a fresh detached host only after navigation.
            AttachReplacementPanel(profileId, replacement);
            if (wasDetached)
            {
                _layoutExemptPanel = replacement;
                replacement.Visibility = Visibility.Visible;
                replacement.Opacity = 0;
                replacement.IsHitTestVisible = false;
            }
            SessionOperationResult started = await _workspace.StartAsync(profileId, accountNumber, _positionCount);
            if (!started.Succeeded)
                throw new InvalidOperationException($"The repaired session could not start ({started.Outcome}).");
            await replacement.WaitForInitializationAsync(TimeSpan.FromSeconds(90));
            if (!replacement.RepairCacheClearCompleted)
                throw new InvalidOperationException("WebView2 did not confirm that the temporary disk cache was cleared.");

            string? navigationError = null;
            try { await replacement.WaitForFirstNavigationAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
            {
                navigationError = exception.Message;
            }

            if (wasDetached) MoveReplacementToDetachedWindow(accountNumber, replacement);

            AccountMemorySnapshot after = replacement.CaptureMemoryDiagnostics(wasDetached);
            VerifyIsolation(accountNumber, before, after, otherBefore);
            string profileAfter = Path.GetFullPath(replacement.ProfilePath);
            if (!StringComparer.OrdinalIgnoreCase.Equals(profileBefore, profileAfter))
                throw new InvalidOperationException("The replacement browser profile path changed unexpectedly.");

            return new SessionRepairResult(repairId, accountNumber, wasDetached, profileBefore, profileAfter,
                before, after, shutdown, true, navigationError is null, navigationError);
        }
        catch
        {
            if (replacement is null)
            {
                replacement = CreateReplacementPanel(profileId, accountNumber, null);
                AttachReplacementPanel(profileId, replacement);
            }
            if (wasDetached && !_detachedWindows.ContainsKey(accountNumber) && ReferenceEquals(PanelAt(accountNumber), replacement))
                MoveReplacementToDetachedWindow(accountNumber, replacement);
            if (!replacement.IsBrowserInitialized) replacement.ShowRepairFailure();
            throw;
        }
        finally
        {
            if (ReferenceEquals(_layoutExemptPanel, replacement)) RestoreLayoutExemptPanel();
            _repairInProgress = false;
            SetRepairUiState(false, accountNumber);
            UpdateHeaderButtons();
            QueueRefresh();
        }
    }

    private void RestoreLayoutExemptPanel()
    {
        if (_layoutExemptPanel is { } panel)
        {
            panel.Opacity = 1;
            panel.IsHitTestVisible = true;
        }
        _layoutExemptPanel = null;
    }

    /// <summary>
    /// Stops a profile through the workspace, keeping its position, and reports whether the browser processes
    /// captured before the stop have exited (the orchestrator waits for the browser process up to its timeout).
    /// </summary>
    private async Task<BrowserShutdownResult> StopForReplacementAsync(string profileId, AccountMemorySnapshot before)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        int[] captured = before.Processes.Select(process => process.ProcessId).Distinct().ToArray();
        string? error = null;
        try { await _workspace.StopAsync(profileId, keepPosition: true); }
        catch (Exception exception) { error = exception.GetType().Name; }
        int[] remaining = captured.Where(BrowserPanel.IsProcessAlive).ToArray();
        for (int attempt = 0; remaining.Length > 0 && attempt < 20; attempt++)
        {
            await Task.Delay(100);
            remaining = remaining.Where(BrowserPanel.IsProcessAlive).ToArray();
        }
        bool browserExited = before.BrowserProcessId is not int browser || !BrowserPanel.IsProcessAlive(browser);
        return new BrowserShutdownResult(started, DateTimeOffset.UtcNow, browserExited, remaining.Length == 0, captured, remaining, error);
    }

    private void RemoveReplacedPanel(BrowserPanel oldPanel)
    {
        UnsubscribePanel(oldPanel);
        if (_panelsByProfile.TryGetValue(oldPanel.ProfileId, out BrowserPanel? current) && ReferenceEquals(current, oldPanel))
            _panelsByProfile.Remove(oldPanel.ProfileId);
        BrowserGrid.Children.Remove(oldPanel);
        oldPanel.Dispose();
    }

    private void SetRepairUiState(bool repairing, int accountNumber)
    {
        AppTopBar.IsEnabled = !repairing;
        Sidebar.IsEnabled = !repairing;
        foreach (BrowserPanel panel in _panelsByProfile.Values)
        {
            panel.SetLifecycleControlsEnabled(!repairing);
            if (ReferenceEquals(panel, PanelAt(accountNumber))) panel.IsEnabled = !repairing;
        }
        foreach (DetachedBrowserWindow detached in _detachedWindows.Values)
            detached.SetDockingEnabled(!repairing);
    }

    public async Task<SessionRestartResult> DiagnosticRestartSessionAsync(int accountNumber)
    {
        if (!_diagnosticsOptions.Enabled)
            throw new InvalidOperationException("Session restart is available only when DRIFTR_MEMORY_DIAGNOSTICS=1.");
        if (!CanUsePosition(accountNumber))
            throw new InvalidOperationException($"Position {accountNumber} is not available for this entitlement.");
        if (_restartInProgress || _repairInProgress)
            throw new InvalidOperationException("Another diagnostic session restart is already in progress.");
        if (RepairWouldLoseSession)
            throw new InvalidOperationException("More sessions are open than the plan includes; the restarted session could not start again.");
        BrowserPanel oldPanel = PanelAt(accountNumber)
                                ?? throw new InvalidOperationException($"Position {accountNumber} has no session.");

        _restartInProgress = true;
        Guid restartId = Guid.NewGuid();
        string profileId = oldPanel.ProfileId;
        bool wasDetached = _detachedWindows.TryGetValue(accountNumber, out DetachedBrowserWindow? detachedWindow);
        string profileBefore = Path.GetFullPath(oldPanel.ProfilePath);
        string? navigationTarget = oldPanel.CaptureSafeNavigationTarget();
        AccountMemorySnapshot before = oldPanel.CaptureMemoryDiagnostics(wasDetached);
        AccountMemorySnapshot[] otherBefore = CaptureAccountMemoryDiagnostics()
            .Where(snapshot => snapshot.AccountNumber != accountNumber).ToArray();
        int[] oldProcessIds = before.Processes.Select(process => process.ProcessId).Distinct().ToArray();
        _restartDiagnostics!.Write(restartId, "before-restart", accountNumber, CurrentLayoutDiagnosticName(),
            wasDetached, profileBefore, before, oldProcessIds, oldProcessIds);
        _memoryDiagnostics?.CaptureSample();

        BrowserPanel? replacement = null;
        BrowserShutdownResult? shutdown = null;
        try
        {
            if (wasDetached)
            {
                _detachedWindows.Remove(accountNumber);
                detachedWindow!.DockBackRequested -= DetachedWindow_DockBackRequested;
                _savedDetachedBounds[accountNumber] = detachedWindow.CaptureBounds();
                _ = detachedWindow.ReleasePanel();
                detachedWindow.CloseWithoutDocking();
            }
            shutdown = await StopForReplacementAsync(profileId, before);
            RemoveReplacedPanel(oldPanel);
            _restartDiagnostics.Write(restartId, "after-old-environment-disposal", accountNumber,
                CurrentLayoutDiagnosticName(), wasDetached, profileBefore, null, oldProcessIds, shutdown.RemainingProcessIds,
                error: shutdown.Error);
            _memoryDiagnostics?.CaptureSample();
            if (!shutdown.AllCapturedProcessesExited)
                throw new InvalidOperationException(
                    $"The old position {accountNumber} WebView2 process group did not terminate naturally within the diagnostic timeout. " +
                    $"No replacement environment was created. Remaining PIDs: {string.Join(", ", shutdown.RemainingProcessIds)}.");

            replacement = CreateReplacementPanel(profileId, accountNumber, navigationTarget);
            AttachReplacementPanel(profileId, replacement);
            SessionOperationResult started = await _workspace.StartAsync(profileId, accountNumber, _positionCount);
            if (!started.Succeeded)
                throw new InvalidOperationException($"The restarted session could not start ({started.Outcome}).");
            if (wasDetached) MoveReplacementToDetachedWindow(accountNumber, replacement);
            await replacement.WaitForInitializationAsync(TimeSpan.FromSeconds(90));
            AccountMemorySnapshot afterCreation = replacement.CaptureMemoryDiagnostics(wasDetached);
            _restartDiagnostics.Write(restartId, "after-new-environment-creation", accountNumber,
                CurrentLayoutDiagnosticName(), wasDetached, replacement.ProfilePath, afterCreation, oldProcessIds, []);
            _memoryDiagnostics?.CaptureSample();

            string? navigationError = null;
            try { await replacement.WaitForFirstNavigationAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
            {
                navigationError = exception.Message;
            }
            AccountMemorySnapshot afterLoad = replacement.CaptureMemoryDiagnostics(wasDetached);
            VerifyIsolation(accountNumber, before, afterLoad, otherBefore);
            if (!StringComparer.OrdinalIgnoreCase.Equals(profileBefore, Path.GetFullPath(replacement.ProfilePath)))
                throw new InvalidOperationException("The replacement browser profile path changed unexpectedly.");

            long beforeBytes = before.Processes.Sum(process => process.WorkingSetBytes ?? 0);
            long afterBytes = afterLoad.Processes.Sum(process => process.WorkingSetBytes ?? 0);
            long reclaimed = beforeBytes - afterBytes;
            double? percent = beforeBytes > 0 ? reclaimed * 100d / beforeBytes : null;
            _restartDiagnostics.Write(restartId, navigationError is null ? "after-page-load" : "navigation-failed",
                accountNumber, CurrentLayoutDiagnosticName(), wasDetached, replacement.ProfilePath, afterLoad,
                oldProcessIds, [], reclaimed, percent, navigationError);
            _memoryDiagnostics?.CaptureSample();
            _ = CaptureDeferredRestartSamplesAsync(restartId, replacement, wasDetached, oldProcessIds, beforeBytes,
                _restartSamplingCancellation.Token);

            return new SessionRestartResult(restartId, accountNumber, wasDetached, profileBefore,
                Path.GetFullPath(replacement.ProfilePath), before, afterCreation, afterLoad, shutdown,
                navigationError is null, navigationError);
        }
        catch (Exception exception)
        {
            if (replacement is null)
            {
                replacement = CreateReplacementPanel(profileId, accountNumber, null);
                AttachReplacementPanel(profileId, replacement);
            }
            _restartDiagnostics.Write(restartId, "failed", accountNumber, CurrentLayoutDiagnosticName(), wasDetached,
                profileBefore, replacement.CaptureMemoryDiagnostics(wasDetached), oldProcessIds,
                shutdown?.RemainingProcessIds ?? oldProcessIds, error: exception.Message);
            throw;
        }
        finally
        {
            _restartInProgress = false;
            UpdateHeaderButtons();
            QueueRefresh();
        }
    }

    /// <summary>A fresh panel for a profile whose previous panel was stopped and removed (repair or restart).</summary>
    private BrowserPanel CreateReplacementPanel(string profileId, int position, string? navigationTarget,
        bool clearDiskCacheBeforeNavigation = false)
    {
        var panel = new BrowserPanel { AccountNumber = position };
        panel.SetInitialNavigationTarget(navigationTarget);
        if (clearDiskCacheBeforeNavigation) panel.ConfigureRepairInitialization();
        AdoptPanel(panel, profileId);
        return panel;
    }

    private void AttachReplacementPanel(string profileId, BrowserPanel panel)
    {
        if (_sessionServices.Profiles.Find(profileId)?.LegacySlot is int slot)
        {
            // DRIFTR 1.x names stay addressable (automation and diagnostics find Account{N}Panel).
            string name = $"Account{slot}Panel";
            if (FindName(name) is not null) UnregisterName(name);
            RegisterName(name, panel);
            switch (slot)
            {
                case 1: Account1Panel = panel; break;
                case 2: Account2Panel = panel; break;
                case 3: Account3Panel = panel; break;
                case 4: Account4Panel = panel; break;
            }
        }
        panel.IsSelected = _workspace.PositionOf(profileId) == _selectedAccount;
        BrowserGrid.Children.Add(panel);
        ShowCurrentLayoutAfterReplacement();
    }

    private void ShowCurrentLayoutAfterReplacement()
    {
        bool gridApplied = false;
        ReapplySessionGrid(ref gridApplied);
        if (gridApplied) return;
        switch (_layout)
        {
            case LayoutMode.Duo: ShowDuo(); break;
            case LayoutMode.Three: ShowThree(); break;
            case LayoutMode.Quad: ShowQuad(); break;
            default: ShowSolo(_selectedAccount); break;
        }
    }

    private void MoveReplacementToDetachedWindow(int accountNumber, BrowserPanel panel)
    {
        if (ReferenceEquals(_layoutExemptPanel, panel)) RestoreLayoutExemptPanel();
        BrowserGrid.Children.Remove(panel);
        panel.Opacity = 1;
        panel.IsHitTestVisible = true;
        panel.Visibility = Visibility.Visible;
        panel.SetDetached(true);
        SyncPanelPosition(panel, accountNumber);
        DetachedWindowSettings bounds = WindowBoundsPolicy.Normalize(
            _savedDetachedBounds.GetValueOrDefault(accountNumber),
            accountNumber,
            DisplayBoundsProvider.GetDisplays());
        var replacementWindow = new DetachedBrowserWindow(panel, bounds);
        replacementWindow.DockBackRequested += DetachedWindow_DockBackRequested;
        _detachedWindows.Add(accountNumber, replacementWindow);
        _policySource?.NotifyPresentationChanged();   // Phase 5E.2 (R4): protected before it is shown
        replacementWindow.Show();
        UpdateDetachedControls();
    }

    private void VerifyIsolation(int accountNumber, AccountMemorySnapshot before, AccountMemorySnapshot after,
        IReadOnlyList<AccountMemorySnapshot> otherBefore)
    {
        if (before.BrowserPanelIdentity == after.BrowserPanelIdentity ||
            before.BrowserControlIdentity == after.BrowserControlIdentity ||
            before.EnvironmentIdentity == after.EnvironmentIdentity)
            throw new InvalidOperationException("The target account did not receive new panel, WebView, and environment identities.");

        AccountMemorySnapshot[] otherAfter = CaptureAccountMemoryDiagnostics()
            .Where(snapshot => snapshot.AccountNumber != accountNumber).ToArray();
        bool unchanged = otherBefore.Count == otherAfter.Length && otherBefore.Zip(otherAfter).All(pair =>
            pair.First.BrowserPanelIdentity == pair.Second.BrowserPanelIdentity &&
            pair.First.BrowserControlIdentity == pair.Second.BrowserControlIdentity &&
            pair.First.EnvironmentIdentity == pair.Second.EnvironmentIdentity &&
            (!pair.First.BrowserProcessId.HasValue || pair.First.BrowserProcessId == pair.Second.BrowserProcessId));
        if (!unchanged)
        {
            string differences = string.Join("; ", otherBefore.Zip(otherAfter)
                .Where(pair => pair.First.BrowserPanelIdentity != pair.Second.BrowserPanelIdentity ||
                               pair.First.BrowserControlIdentity != pair.Second.BrowserControlIdentity ||
                               pair.First.EnvironmentIdentity != pair.Second.EnvironmentIdentity ||
                               (pair.First.BrowserProcessId.HasValue && pair.First.BrowserProcessId != pair.Second.BrowserProcessId))
                .Select(pair => $"Position {pair.First.AccountNumber}: panel {pair.First.BrowserPanelIdentity}->{pair.Second.BrowserPanelIdentity}, " +
                                $"webview {pair.First.BrowserControlIdentity}->{pair.Second.BrowserControlIdentity}, " +
                                $"environment {pair.First.EnvironmentIdentity}->{pair.Second.EnvironmentIdentity}, " +
                                $"browser PID {pair.First.BrowserProcessId}->{pair.Second.BrowserProcessId}"));
            throw new InvalidOperationException($"A non-target account identity changed. {differences}");
        }
    }

    private async Task CaptureDeferredRestartSamplesAsync(Guid restartId, BrowserPanel panel, bool wasDetached,
        IReadOnlyList<int> oldProcessIds, long beforeBytes, CancellationToken cancellationToken)
    {
        foreach ((TimeSpan delay, string stage) in new[]
                 { (TimeSpan.FromMinutes(1), "one-minute"), (TimeSpan.FromMinutes(4), "five-minute") })
        {
            try { await Task.Delay(delay, cancellationToken); }
            catch (OperationCanceledException) { return; }
            if (panel.IsDisposed || !ReferenceEquals(PanelAt(panel.AccountNumber), panel)) return;
            AccountMemorySnapshot snapshot = panel.CaptureMemoryDiagnostics(wasDetached);
            long afterBytes = snapshot.Processes.Sum(process => process.WorkingSetBytes ?? 0);
            long reclaimed = beforeBytes - afterBytes;
            double? percent = beforeBytes > 0 ? reclaimed * 100d / beforeBytes : null;
            _restartDiagnostics?.Write(restartId, stage, panel.AccountNumber, CurrentLayoutDiagnosticName(),
                wasDetached, panel.ProfilePath, snapshot, oldProcessIds, [], reclaimed, percent);
            _memoryDiagnostics?.CaptureSample();
        }
    }

    // ------------------------------------------------------------------ layouts

    private void ApplyLayout(LayoutMode layout)
    {
        if (layout == LayoutMode.Duo) ShowDuo();
        else if (layout == LayoutMode.Three) ShowThree();
        else if (layout == LayoutMode.Quad) ShowQuad();
        else ShowSolo(_selectedAccount);
    }

    private void ShowSolo(int account)
    {
        LeaveSessionGrid();
        if (!CanUsePosition(account)) account = 1;
        IReadOnlyList<int> docked = _popOutState.DockedAccounts;
        // Pop-outs exist only for positions 1-4; a grid position above 4 is always in the main window and can be shown alone.
        if (account <= LegacyPositionCount && !docked.Contains(account))
        {
            if (docked.Count == 0) { ShowDockedLayout(); return; }
            account = docked[0];
        }
        _layout = LayoutMode.Solo;
        SelectAccount(account);
        ApplyPanelPlacements(WorkspaceLayoutPolicy.Solo(account, _positionCount));
        UpdateHeaderButtons();
    }

    private void ShowDuo()
    {
        LeaveSessionGrid();
        if (!EntitlementPolicy.CanUseLayout(LayoutMode.Duo, _maxSessions)) { ShowSolo(1); return; }
        IReadOnlyList<int> docked = _popOutState.DockedAccounts;
        if (docked.Count < 2) { ShowDockedLayout(); return; }
        _layout = LayoutMode.Duo;
        if (_duoAccount1 == _duoAccount2) _duoAccount2 = _duoAccount1 == 1 ? 2 : 1;
        int first = docked.Contains(_duoAccount1) ? _duoAccount1 : docked[0];
        int second = docked.Contains(_duoAccount2) && _duoAccount2 != first
            ? _duoAccount2
            : docked.First(account => account != first);
        ApplyPanelPlacements(WorkspaceLayoutPolicy.Duo(first, second, _duoOrientation));
        SelectAccount(_selectedAccount == first || _selectedAccount == second ? _selectedAccount : first);
        UpdateHeaderButtons();
    }

    private void ShowQuad()
    {
        LeaveSessionGrid();
        if (!EntitlementPolicy.CanUseLayout(LayoutMode.Quad, _maxSessions)) { ShowSolo(1); return; }
        if (_popOutState.DetachedAccounts.Count > 0) { ShowDockedLayout(); return; }
        _layout = LayoutMode.Quad;
        ApplyPanelPlacements(WorkspaceLayoutPolicy.Quad());
        SelectAccount(_selectedAccount);
        UpdateHeaderButtons();
    }

    private void ShowThree()
    {
        LeaveSessionGrid();
        IReadOnlyList<int> docked = _popOutState.DockedAccounts;
        bool workspaceThree = docked.Count == 4 && _workspaceThreeOmitted is int;
        if (workspaceThree)
            docked = docked.Where(position => position != _workspaceThreeOmitted).ToArray();
        if (docked.Count != 3) { ShowDockedLayout(); return; }
        _layout = LayoutMode.Three;
        int largeAccount = docked.Contains(_threeLargeAccount)
            ? _threeLargeAccount
            : docked.Contains(_selectedAccount) ? _selectedAccount : docked[0];
        ApplyPanelPlacements(WorkspaceLayoutPolicy.Three(docked, largeAccount, _threeLayout));
        SelectAccount(workspaceThree && docked.Contains(_selectedAccount) ? _selectedAccount : largeAccount);
        UpdateThreeLayoutButton();
        UpdateHeaderButtons();
    }

    private static void SetElementLayout(FrameworkElement element, bool visible, int row, int column, int rowSpan, int columnSpan)
    {
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        Grid.SetRow(element, row); Grid.SetColumn(element, column); Grid.SetRowSpan(element, rowSpan); Grid.SetColumnSpan(element, columnSpan);
    }

    private FrameworkElement EmptyPlaceholder(int position) => position switch
    {
        1 => EmptyPosition1,
        2 => EmptyPosition2,
        3 => EmptyPosition3,
        4 => EmptyPosition4,
        _ => ExtraEmptyPlaceholder(position)
    };

    /// <summary>
    /// The placeholder of a position beyond 4 reuses
    /// the premium empty-position style and its "Choose account" menu.
    /// </summary>
    private ContentControl ExtraEmptyPlaceholder(int position)
    {
        if (_extraPlaceholders.TryGetValue(position, out ContentControl? existing)) return existing;
        var placeholder = new ContentControl
        {
            Tag = position.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Visibility = Visibility.Collapsed,
            Style = (Style)FindResource("EmptyPositionStyle"),
            Content = UiText.Instance.Format("empty.title", position)
        };
        AutomationProperties.SetAutomationId(placeholder, $"EmptyPosition{position}");
        BrowserGrid.Children.Add(placeholder);
        _extraPlaceholders[position] = placeholder;
        return placeholder;
    }

    /// <summary>
    /// Places the panels of the profiles at positions 1-4 by a layout (index = position - 1). An empty position shows
    /// a placeholder. Panels of sessions without a position (background), and of stopped profiles, are collapsed:
    /// their browsers keep running (or stay closed) exactly as before. Presentation only: nothing starts or stops.
    /// </summary>
    private void ApplyPanelPlacements(IReadOnlyList<PanelPlacement> placements)
    {
        PanelPlacement[] visiblePlacements = placements.Where(placement => placement.Visible).ToArray();
        int rowCount = visiblePlacements.Length == 0 ? 2 : visiblePlacements.Max(placement => placement.Row + placement.RowSpan);
        int columnCount = visiblePlacements.Length == 0 ? 2 : visiblePlacements.Max(placement => placement.Column + placement.ColumnSpan);
        ConfigureBrowserGrid(rowCount, columnCount);
        var placed = new HashSet<BrowserPanel>();
        var shown = new HashSet<int>();
        for (int index = 0; index < _positionCount; index++)
        {
            int position = index + 1;
            BrowserPanel? panel = PanelAt(position);
            FrameworkElement placeholder = EmptyPlaceholder(position);
            if (panel is not null) placed.Add(panel);
            if (_detachedWindows.ContainsKey(position))
            {
                placeholder.Visibility = Visibility.Collapsed;
                shown.Add(position);
                continue;
            }
            PanelPlacement placement = index < placements.Count ? placements[index] : HiddenPlacement;
            bool visible = placement.Visible && CanUsePosition(position);
            if (visible) shown.Add(position);
            if (panel is not null)
            {
                SyncPanelPosition(panel, position);
                if (!ReferenceEquals(panel, _layoutExemptPanel) && !_backgroundStarts.Contains(panel))
                    SetElementLayout(panel, visible, placement.Row, placement.Column, placement.RowSpan, placement.ColumnSpan);
                placeholder.Visibility = Visibility.Collapsed;
            }
            else
            {
                SetElementLayout(placeholder, visible, placement.Row, placement.Column, placement.RowSpan, placement.ColumnSpan);
            }
        }
        foreach (BrowserPanel panel in _panelsByProfile.Values)
            if (!placed.Contains(panel) && !ReferenceEquals(panel, _layoutExemptPanel) && !_backgroundStarts.Contains(panel) &&
                BrowserGrid.Children.Contains(panel))
                panel.Visibility = Visibility.Collapsed;
        _shownAccounts = shown;
        QueueArrangementCheckpoint();
        UpdateSessionPresence();
        // Phase 5E.2 (R4): presence events cover visible/background changes; this also covers a layout that changes only
        // pop-out membership, so policy protection never waits for the monitor's next tick.
        _policySource?.NotifyPresentationChanged();
        UpdateDetachedControls();
    }

    /// <summary>
    /// A session is Visible when its position is shown by the layout or in a pop-out window, and Background
    /// otherwise (no position, or a position the current layout hides). Bookkeeping only: nothing starts, stops or
    /// changes on screen, and a minimized DRIFTR window does not change it.
    /// </summary>
    private void UpdateSessionPresence()
    {
        foreach (SessionHandle handle in _sessionServices.Sessions.ActiveSessions)
        {
            bool shown = _workspace.PositionOf(handle.Profile.Id) is int position && _shownAccounts.Contains(position);
            handle.SetPresence(shown ? SessionPresence.Visible : SessionPresence.Background);
        }
    }

    private void OnSessionStateChanged(object? sender, SessionHandle handle)
    {
        if (handle.State is SessionState.Running or SessionState.Failed or SessionState.Stopped &&
            PanelOf(handle.Profile.Id) is BrowserPanel panel && _backgroundStarts.Remove(panel))
        {
            panel.Visibility = Visibility.Collapsed;
            panel.ClearValue(RenderTransformProperty);
            panel.ClearValue(IsHitTestVisibleProperty);
        }
        if (handle.State == SessionState.Running && _workspace.PositionOf(handle.Profile.Id) is int position)
            handle.SetPresence(_shownAccounts.Contains(position) ? SessionPresence.Visible : SessionPresence.Background);
        QueueRefresh();
    }

    private void ConfigureBrowserGrid(int rowCount, int columnCount)
    {
        BrowserGrid.RowDefinitions.Clear();
        BrowserGrid.ColumnDefinitions.Clear();
        for (int row = 0; row < Math.Max(1, rowCount); row++)
            BrowserGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        for (int column = 0; column < Math.Max(1, columnCount); column++)
            BrowserGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(EmptyWorkspace, 0);
        Grid.SetColumn(EmptyWorkspace, 0);
        Grid.SetRowSpan(EmptyWorkspace, Math.Max(1, rowCount));
        Grid.SetColumnSpan(EmptyWorkspace, Math.Max(1, columnCount));
    }

    private void ShowDockedLayout()
    {
        LeaveSessionGrid();
        IReadOnlyList<int> docked = _popOutState.DockedAccounts;
        _layout = docked.Count switch
        {
            >= 4 => LayoutMode.Quad,
            3 => LayoutMode.Three,
            2 => LayoutMode.Duo,
            _ => LayoutMode.Solo
        };
        int largeAccount = docked.Contains(_threeLargeAccount)
            ? _threeLargeAccount
            : docked.Contains(_selectedAccount) ? _selectedAccount : docked.FirstOrDefault();
        ApplyPanelPlacements(WorkspaceLayoutPolicy.Docked(docked, _duoOrientation, _threeLayout, largeAccount));
        if (docked.Count > 0)
        {
            SelectAccount(docked.Count == 3 ? largeAccount : docked.Contains(_selectedAccount) ? _selectedAccount : docked[0]);
        }
        UpdateThreeLayoutButton();
        UpdateHeaderButtons();
    }

    // ------------------------------------------------------------------ startup

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        StartConfiguredSessions();
        StartResourceMonitor();
        Dispatcher.BeginInvoke(() =>
        {
            if (_shutdownStarted) return;
            if (_legacyStartup)
            {
                _popOutState.Restore(_settings.DetachedAccounts);
                int[] accounts = _popOutState.DetachedAccounts.Order().ToArray();
                _popOutState.RestoreAll();
                foreach (int account in accounts) DetachAccount(account);
            }
            _memoryDiagnostics?.Start();
            bool probe = string.Equals(Environment.GetEnvironmentVariable("DRIFTR_RUNTIME_PROBE"), "1", StringComparison.Ordinal);
            if (!probe) ReportPendingUpdate();
            if (!probe) _ = CheckForUpdatesAsync(isManual: false);
            if (_libraryNotice is not null && !probe)
                MessageBox.Show(this, _libraryNotice, "Game Library", MessageBoxButton.OK, MessageBoxImage.Information);
        }, DispatcherPriority.ContextIdle);
    }

    /// <summary>
    /// Totals for the sidebar every 5 seconds: process discovery on the UI thread (WebView2 requires it), counter
    /// reads on the thread pool. A tick is skipped while the previous sample is still running.
    /// </summary>
    private void StartResourceMonitor()
    {
        try
        {
            _systemMemory = new Win32SystemMemoryReader();
            int processors = Win32ProcessCounterReader.SystemLogicalProcessorCount;
            var sampler = new ResourceSampler(new WebView2ProcessSource(_sessionServices.Environments, services: _sessionServices),
                new Win32ProcessCounterReader(), _systemMemory, () => _sessionServices.Sessions.Counts(), logicalProcessors: processors,
                // Read-only cross-check of WebView2's process lists, on the worker thread (see ResourceProcessCensus).
                processTree: new Win32ProcessTreeReader());
            _resourceMonitor = new ResourceMonitor(sampler, Dispatcher, TimeSpan.FromSeconds(5), historyLimit: 24);
            _resourceMonitor.Sampled += (_, snapshot) => _sidebarModel.Resources.Apply(snapshot, processors);
            // Three missed intervals: the figures are labelled out of date instead of being shown as current.
            _resourceMonitor.Ticked += (_, _) => _sidebarModel.Resources.CheckFreshness(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(16));
            _resourceMonitor.Start();
            StartShadowPolicy(_resourceMonitor);
            _ = _resourceMonitor.SampleAsync();
        }
        catch (Exception)
        {
            // Measurement is optional; the sidebar keeps showing "Unavailable".
            _sidebarModel.Resources.MarkUnavailable();
        }
    }

    /// <summary>
    /// Phase 5E.1: the shadow-mode policy consumes the same monitor feed and the authoritative session events. No sampler,
    /// timer or browser access of its own; failure to start leaves monitoring unaffected.
    /// </summary>
    private void StartShadowPolicy(IResourceSnapshotFeed feed)
    {
        try
        {
            _policySource = new SessionManagerPolicySource(_sessionServices,
                profileId => _workspace.PositionOf(profileId) is int position && _detachedWindows.ContainsKey(position),
                () => WindowState == WindowState.Minimized);
            _resourcePolicy = new ResourcePolicyService(feed, _policySource, new StopwatchPolicyClock());
            _resourcePolicy.ApplyPreferences(_uiSettings.ResourceControls);
            _resourcePolicy.Start();
#if DRIFTR_OWNER_PREVIEW
            StartOwnerPreviewMemory(_resourcePolicy);
#elif !DRIFTR_EXPERIMENTAL_CAPACITY
            // DRIFTR 2.1: every plan. Inert until the user confirms Balanced or Conservative (Performance is the default).
            // The experimental capacity build leaves arming to its isolated probes.
            StartMemoryOptimization(_resourcePolicy);
#endif
        }
        catch (Exception)
        {
            _resourcePolicy?.Dispose();
            _policySource?.Dispose();
            _resourcePolicy = null;
            _policySource = null;
        }
    }

    private async Task CheckForUpdatesAsync(bool isManual)
    {
        if (AppConfig.IsOwnerPreview)
        {
            if (isManual) MessageBox.Show(this, UiText.Instance["account.previewUpdates"], "DRIFTR", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!isManual && !UpdateChecker.ShouldCheckAutomatically(_settings.LastUpdateCheckUtc, now)) return;
        if (isManual && _updateCheckRunning) return;
        // A download, a verified installer or a pending confirmation is shown as it is; no new check is needed.
        if (isManual && UpdateWorkInProgress) { ShowUpdateDialog(activate: true); return; }
        if (isManual) _updateCheckRunning = true;
        try
        {
            // HttpClient I/O proceeds asynchronously; this path never gates browser or layout initialization.
            UpdateCheckResult result = await _updateChecker.CheckAsync(_updateCheckCancellation.Token);
            if (_shutdownStarted) return;
            _settings.LastUpdateCheckUtc = now;
            _settingsService.Save(_settings);
            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Update is not null)
            {
                string version = result.Update.Version.ToString();
                if (!isManual && !UpdateChecker.ShouldNotifyAutomatically(_settings.LastNotifiedVersion, result.Update.Version,
                        _settings.UpdateRemindAfterUtc, now)) return;
                _settings.LastNotifiedVersion = version;
                _settings.UpdateRemindAfterUtc = null;
                _settingsService.Save(_settings);
                // 2.2.0: a signed release is offered for download and in-place installation; otherwise the release page.
                await OfferUpdateAsync(result, isManual);
            }
            else if (isManual && result.Status == UpdateCheckStatus.UpToDate)
            {
                MessageBox.Show(this, string.Format(UiText.Instance["update.upToDate"], result.CurrentVersion),
                    UiText.Instance["account.updates"], MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (isManual)
            {
                MessageBox.Show(this, UiText.Instance["update.checkFailed"], UiText.Instance["account.updates"],
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) when (_shutdownStarted)
        {
        }
        catch
        {
            if (isManual && !_shutdownStarted)
                MessageBox.Show(this, UiText.Instance["update.checkFailed"], UiText.Instance["account.updates"],
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (isManual) _updateCheckRunning = false;
        }
    }

    private IReadOnlyList<AccountMemorySnapshot> CaptureAccountMemoryDiagnostics() => Enumerable.Range(1, _positionCount)
        .Select(position => (position, panel: PanelAt(position)))
        .Where(item => item.panel is not null && (CanUsePosition(item.position) || item.panel.IsBrowserInitialized))
        .Select(item => item.panel!.CaptureMemoryDiagnostics(_detachedWindows.ContainsKey(item.position)))
        .ToArray();

    // ------------------------------------------------------------------ pop-out windows

    private void DetachAccount(int accountNumber)
    {
        if (PanelAt(accountNumber) is not { } panel || !BrowserGrid.Children.Contains(panel)) return;
        if (!_popOutState.Detach(accountNumber)) return;

        BrowserGrid.Children.Remove(panel);
        panel.Visibility = Visibility.Visible;
        panel.SetDetached(true);
        SyncPanelPosition(panel, accountNumber);
        DetachedWindowSettings bounds = WindowBoundsPolicy.Normalize(
            _savedDetachedBounds.GetValueOrDefault(accountNumber),
            accountNumber,
            DisplayBoundsProvider.GetDisplays());
        var window = new DetachedBrowserWindow(panel, bounds);
        window.DockBackRequested += DetachedWindow_DockBackRequested;
        _detachedWindows.Add(accountNumber, window);
        // Phase 5E.2 (R4): the session counts as popped out (protected, O8) before its window is shown.
        _policySource?.NotifyPresentationChanged();
        try
        {
            window.Show();
            ShowDockedLayout();
        }
        catch
        {
            _detachedWindows.Remove(accountNumber);
            _popOutState.Dock(accountNumber);
            _ = window.ReleasePanel();
            window.CloseWithoutDocking();
            panel.SetDetached(false);
            BrowserGrid.Children.Add(panel);
            ShowDockedLayout();
            MessageBox.Show(this,
                $"{panel.AccountName} could not be moved to a separate window. It has been restored to the main workspace.",
                "Pop Out", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        QueueRefresh();
    }

    private void DetachedWindow_DockBackRequested(object? sender, EventArgs e)
    {
        if (sender is DetachedBrowserWindow window) DockAccount(window.AccountNumber);
    }

    private void DockAccount(int accountNumber, bool applyLayout = true)
    {
        if (!_detachedWindows.Remove(accountNumber, out DetachedBrowserWindow? window)) return;
        _savedDetachedBounds[accountNumber] = window.CaptureBounds();
        window.DockBackRequested -= DetachedWindow_DockBackRequested;
        BrowserPanel panel = window.ReleasePanel();
        panel.SetDetached(false);
        _popOutState.Dock(accountNumber);
        if (!panel.IsDisposed && !BrowserGrid.Children.Contains(panel)) BrowserGrid.Children.Add(panel);
        window.CloseWithoutDocking();
        if (applyLayout) ShowDockedLayout();
        else _policySource?.NotifyPresentationChanged();   // Phase 5E.2 (R4); a layout notifies by itself
        QueueRefresh();
    }

    private void RestoreAllDetached()
    {
        foreach (int account in _detachedWindows.Keys.Order().ToArray()) DockAccount(account);
        _popOutState.RestoreAll();
        if (_maxSessions >= 4) ShowQuad();
        else ShowSolo(1);
    }

    private void UpdateDetachedControls()
    {
        bool anyDetached = _detachedWindows.Count > 0;
        RestoreAllButton.Visibility = anyDetached ? Visibility.Visible : Visibility.Collapsed;
        EmptyWorkspace.Visibility = _popOutState.DockedAccounts.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateLayoutControlVisibility();
    }

    private void UpdateDuoOrientationButton()
    {
        bool horizontal = _duoOrientation == DuoOrientation.Horizontal;
        DuoOrientationIcon.Data = (System.Windows.Media.Geometry)FindResource(horizontal ? "Icon.DuoH" : "Icon.DuoV");
        string tip = UiText.Instance[horizontal ? "layout.duo.horizontal" : "layout.duo.vertical"];
        DuoOrientationButton.ToolTip = tip;
        AutomationProperties.SetName(DuoOrientationButton, tip);
    }

    private void UpdateThreeLayoutButton()
    {
        ThreeLayoutText.Text = UiText.Instance[$"layout.three.{_threeLayout}"];
        ThreeLayoutButton.ToolTip = UiText.Instance["layout.three"];
        AutomationProperties.SetName(ThreeLayoutButton, $"{ThreeLayoutText.Text}. {UiText.Instance["layout.three"]}");
    }

    private void UpdateLayoutControlVisibility()
    {
        int dockedCount = _popOutState.DockedAccounts.Count;
        SoloButton.Visibility = dockedCount is 1 or 4 ? Visibility.Visible : Visibility.Collapsed;
        DuoButton.Visibility = dockedCount is 2 or 4 ? Visibility.Visible : Visibility.Collapsed;
        DuoOrientationButton.Visibility = dockedCount is 2 or 4 ? Visibility.Visible : Visibility.Collapsed;
        ThreeLayoutButton.Visibility = dockedCount == 3 || _layout == LayoutMode.Three ? Visibility.Visible : Visibility.Collapsed;
        QuadButton.Visibility = dockedCount == 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string CurrentLayoutDiagnosticName() => _layout == LayoutMode.Three
        ? _threeLayout.ToString()
        : _layout.ToString();

    private void UpdateHeaderButtons()
    {
        UpdateNumberedButtons();
        Ui.SetIsActive(SoloButton, _layout == LayoutMode.Solo);
        Ui.SetIsActive(DuoButton, _layout == LayoutMode.Duo);
        Ui.SetIsActive(DuoOrientationButton, false);
        Ui.SetIsActive(QuadButton, _layout == LayoutMode.Quad);
        Ui.SetIsActive(ThreeLayoutButton, _layout == LayoutMode.Three);
        RestartSessionButton.IsEnabled = _diagnosticsOptions.Enabled && !_restartInProgress &&
                                         !_repairInProgress &&
                                         CanUsePosition(_selectedAccount);
        UpdateLayoutControlVisibility();
        RefreshCapacityChrome();
    }

    /// <summary>Numbered buttons: enabled, highlighted and described for the active game group.</summary>
    private void UpdateNumberedButtons()
    {
        if (_accountButtons.Length == 0 || _library is null || _workspace is null) return;
        IReadOnlyList<GroupNavigationTarget> targets = NumberedTargets();
        string group = targets[0].GameId is string gameId && _library.FindGame(gameId) is { } game ? game.DisplayName : string.Empty;
        for (int index = 0; index < _accountButtons.Length && index < targets.Count; index++)
        {
            GroupNavigationTarget target = targets[index];
            Button button = _accountButtons[index];
            bool locked = target.Availability == GroupNavigationAvailability.Locked;
            button.IsEnabled = target.IsEnabled;
            button.Content = locked ? $"{target.Number} 🔒" : $"{target.Number}";
            Ui.SetIsActive(button, target.IsSelected);
            string tip = target.Availability switch
            {
                GroupNavigationAvailability.Locked => UiText.Instance.Format("top.position.locked", target.Number),
                GroupNavigationAvailability.NoAccount => UiText.Instance.Format("top.group.none", target.Number, group),
                GroupNavigationAvailability.NotRunning => UiText.Instance.Format("top.group.notRunning", target.Number, group, target.DisplayName ?? string.Empty),
                GroupNavigationAvailability.Background => UiText.Instance.Format("top.group.background", target.Number, group, target.DisplayName ?? string.Empty),
                _ => UiText.Instance.Format("top.group.account", target.Number, group, target.DisplayName ?? string.Empty),
            };
            button.ToolTip = tip;
            ToolTipService.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, tip);
        }
    }

    private void ToggleToolbars() { _toolbarVisible = !_toolbarVisible; ApplyToolbarVisibility(); }
    private void ApplyToolbarVisibility()
    {
        foreach (BrowserPanel panel in _panelsByProfile.Values) panel.SetToolbarVisible(_toolbarVisible);
        string toolbarTip = UiText.Instance[_toolbarVisible ? "top.toolbars.on" : "top.toolbars.off"];
        ToolbarButton.ToolTip = toolbarTip;
        AutomationProperties.SetName(ToolbarButton, toolbarTip);
        Ui.SetIsActive(ToolbarButton, _toolbarVisible);
        _settings.ToolbarVisible = _toolbarVisible;
    }

    private void ToggleFullscreen()
    {
        if (_isFullscreen)
        {
            WindowStyle = WindowStyle.SingleBorderWindow; AppTopBar.Visibility = Visibility.Visible;
            TopBarRow.Height = new GridLength(46); WindowState = _windowStateBeforeFullscreen; _isFullscreen = false;
            ApplySidebarMode();
        }
        else
        {
            _windowStateBeforeFullscreen = WindowState; WindowStyle = WindowStyle.None;
            AppTopBar.Visibility = Visibility.Collapsed; TopBarRow.Height = new GridLength(0);
            WindowState = WindowState.Maximized; _isFullscreen = true;
            ApplySidebarMode();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => e.Handled = HandleShortcut(e.Key, Keyboard.Modifiers);
    private bool HandleShortcut(Key key, ModifierKeys modifiers)
    {
        if (_repairInProgress) return false;
        bool experimental = false;
        HandleCapacityShortcut(key, modifiers, ref experimental);
        if (experimental) return true;
        BrowserPanel? selected = PanelAt(_selectedAccount);
        if ((modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (modifiers == ModifierKeys.Control)
            {
                int? number = key switch { Key.D1 or Key.NumPad1 => 1, Key.D2 or Key.NumPad2 => 2, Key.D3 or Key.NumPad3 => 3, Key.D4 or Key.NumPad4 => 4, _ => null };
                if (number.HasValue && NumberedTarget(number.Value) is { IsEnabled: true } target)
                {
                    if (target.Position is int position) { ShowSolo(position); return true; }
                    ShowProfileInPosition(target.ProfileId!, _selectedAccount);
                    ShowSolo(_selectedAccount);
                    return true;
                }
                if (key == Key.S) { ShowSolo(_selectedAccount); return true; }
                if (key == Key.D && DuoButton.IsEnabled) { ShowDuo(); return true; }
                if (key == Key.Q && QuadButton.IsEnabled) { ShowQuad(); return true; }
                if (key == Key.T) { ToggleToolbars(); return true; }
                if (key == Key.B && !_isFullscreen) { SetSidebarMode(SidebarLayout.ToggleHidden(_uiSettings.SidebarMode)); return true; }
                if (key == Key.OemComma) { OpenSettings(); return true; }
                if (key is Key.OemMinus or Key.Subtract) { selected?.ZoomOut(); return selected is not null; }
                if (key is Key.D0 or Key.NumPad0) { selected?.ResetZoom(); return selected is not null; }
            }
            if (key is Key.OemPlus or Key.Add) { selected?.ZoomIn(); return selected is not null; }
        }
        if (modifiers == ModifierKeys.None && key == Key.F5) { selected?.Refresh(); return selected is not null; }
        if (modifiers == ModifierKeys.None && key == Key.F11) { ToggleFullscreen(); return true; }
        return false;
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        SaveArrangementOnClose();
        if (_isFullscreen) ToggleFullscreen();
        Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _settings.WindowLeft = bounds.Left; _settings.WindowTop = bounds.Top;
        _settings.WindowWidth = bounds.Width; _settings.WindowHeight = bounds.Height;
        _settings.IsMaximized = WindowState == WindowState.Maximized;
        _settings.LastView = _layout == LayoutMode.Solo ? $"Account{_selectedAccount}" : _layout.ToString();
        _settings.PreferredLayout = _layout.ToString();
        _settings.SelectedAccount = _selectedAccount;
        _settings.DuoAccount1 = _duoAccount1; _settings.DuoAccount2 = _duoAccount2;
        _settings.DuoOrientation = _duoOrientation.ToString();
        _settings.ThreeSessionLayout = _threeLayout.ToString();
        _settings.ThreeLargeAccount = _threeLargeAccount;
        _settings.DetachedAccounts = _detachedWindows.Keys.Order().ToArray();
        _settings.DetachedWindows = _detachedWindows.Values.Select(window => window.CaptureBounds()).ToArray();
        _settings.ToolbarVisible = _toolbarVisible;
        _settingsService.Save(_settings);
        if (_librarySavingEnabled)
        {
            try { _libraryStore.SaveNow(_library.ToSnapshot()); }
            catch (Exception) { /* the previous library file is kept */ }
        }
        UiText.Instance.LanguageChanged -= OnLanguageChanged;
        SaveUiSettings(_uiSettings with { CollapsedGameIds = _sidebarModel.CollapsedGameIds.ToArray() });
        _settingsWindow?.Close();
        _resourceManagerWindow?.Close();
        _updateDownloadCancellation?.Cancel();
        _updateDialog?.Close();
        _restartSamplingCancellation.Cancel();
        _updateCheckCancellation.Cancel();
        _memoryDiagnostics?.Stop();
        // The policy stops before monitoring and before any session is stopped: nothing is decided during shutdown.
        _resourcePolicy?.Dispose();
        _policySource?.Dispose();
        _resourceMonitor?.Dispose();
        _systemMemory?.Dispose();
        _sessionServices.Sessions.BeginShutdown();
        IsEnabled = false; Hide();
        foreach (DetachedBrowserWindow detached in _detachedWindows.Values.ToArray())
        {
            detached.DockBackRequested -= DetachedWindow_DockBackRequested;
            detached.CloseWithoutDocking();
        }
        _detachedWindows.Clear();
        try { await _workspace.ShutdownAsync(); }
        finally
        {
            foreach (BrowserPanel panel in _panelsByProfile.Values.ToArray()) panel.Dispose();
            // An update the user confirmed starts only now, after every session has stopped and been saved.
            LaunchPendingUpdate();
            _updateService?.Dispose();
            _releaseProvider.Dispose(); _updateCheckCancellation.Dispose(); _shutdownComplete = true; Close();
        }
    }
}
