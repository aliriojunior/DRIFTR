using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PokeQuad.Controls;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;

namespace PokeQuad;

/// <summary>
/// DRIFTR 2.0 Phase 4A presentation: sidebar modes and width, interface language, the account menu, Settings, the
/// Resource Manager preview and the empty-position menu. Everything here is presentation only. The single path to
/// start or show a session is unchanged: <see cref="StartAtPositionAsync"/> and <see cref="ShowProfileInPosition"/>
/// call the session workspace, which applies the session manager's entitlement and capacity checks. Resizing,
/// collapsing or hiding the sidebar and switching language never start, stop, reload or recreate a browser.
/// </summary>
public partial class MainWindow
{
    private const int EmptyMenuPerGame = 8;
    private const int EmptyMenuTotal = 30;

    // ------------------------------------------------------------------ probe and test surface

    /// <summary>Full panel toolbars are shown (Ctrl+T).</summary>
    internal bool ToolbarsVisible => _toolbarVisible;
    internal UiSettings UiSettingsState => _uiSettings;
    internal void SetSidebarModeForProbe(SidebarMode mode) => SetSidebarMode(mode);
    internal void SetSidebarWidthForProbe(double width) { SaveUiSettings(_uiSettings with { SidebarWidth = width }); ApplySidebarMode(); }
    internal void SetLanguageForProbe(UiLanguage language) => SetLanguage(language);
    internal void SetSidebarDensityForProbe(SidebarDensity density) => SetSidebarDensity(density);
    internal ContextMenu BuildEmptyPositionMenuForProbe(int position) => BuildEmptyPositionMenu(position);
    internal ContextMenu BuildAccountMenuForProbe() => BuildAccountMenu();
    internal SettingsWindow OpenSettingsForProbe() { OpenSettings(); return _settingsWindow!; }
    internal ResourceManagerWindow OpenResourceManagerForProbe() { OpenResourceManager(); return _resourceManagerWindow!; }
    internal void ToggleFullscreenForProbe() => ToggleFullscreen();
    internal void SelectAccountForProbe(int position) => SelectAccount(position);
    internal bool IsFullscreen => _isFullscreen;

    // ------------------------------------------------------------------ language

    private void SetLanguage(UiLanguage language)
    {
        SaveUiSettings(_uiSettings with { Language = language });
        UiText.Instance.Language = language; // raises LanguageChanged → OnLanguageChanged
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_shutdownComplete) return;
        UpdatePlanDisplay();
        UpdateLocalizedChrome();
        _sidebarModel.Resources.Relocalize();
        foreach (BrowserPanel panel in _panelsByProfile.Values) panel.Relocalize();
        RefreshSidebar();
        RefreshArrangementNotice();
    }

    /// <summary>Texts set from code (tooltips that include names, empty-position titles). Bound texts follow by themselves.</summary>
    private void UpdateLocalizedChrome()
    {
        UpdateHeaderButtons();
        UpdateDuoOrientationButton();
        UpdateThreeLayoutButton();
        ApplyToolbarVisibility();
        EmptyPosition1.Content = UiText.Instance.Format("empty.title", 1);
        EmptyPosition2.Content = UiText.Instance.Format("empty.title", 2);
        EmptyPosition3.Content = UiText.Instance.Format("empty.title", 3);
        EmptyPosition4.Content = UiText.Instance.Format("empty.title", 4);
        foreach ((int position, ContentControl placeholder) in _extraPlaceholders)
            placeholder.Content = UiText.Instance.Format("empty.title", position);
    }

    // ------------------------------------------------------------------ UI settings

    private void SaveUiSettings(UiSettings next)
    {
        UiSettings normalized = next.Normalize();
        if (normalized.SameAs(_uiSettings)) return;
        _uiSettings = normalized;
        _uiSettingsStore.Save(_uiSettings); // best effort: a failed save only loses the look
    }

    // ------------------------------------------------------------------ sidebar

    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    /// <summary>Top-bar button and rail button: expanded ⇄ icons; in a compact window icons ⇄ hidden.</summary>
    private void ToggleSidebar() =>
        SetSidebarMode(SidebarLayout.ToggleFor(_uiSettings.SidebarMode, ActualWidth > 0 ? ActualWidth : Width));

    private void SetSidebarMode(SidebarMode mode)
    {
        SaveUiSettings(_uiSettings with { SidebarMode = mode });
        ApplySidebarMode();
    }

    /// <summary>Comfortable or compact rows: only the row templates change (same row objects, no browser touched).</summary>
    private void SetSidebarDensity(SidebarDensity density)
    {
        SaveUiSettings(_uiSettings with { SidebarDensity = density });
        Sidebar.Density = _uiSettings.SidebarDensity;
    }

    /// <summary>
    /// Sizes the sidebar column for the current mode. Only the column width and the sidebar's own template change;
    /// the browser grid simply gets more or less room. No session state is read or written.
    /// </summary>
    private void ApplySidebarMode()
    {
        if (SidebarColumn is null) return;
        double windowWidth = ActualWidth > 0 ? ActualWidth : Width;
        SidebarMode mode = _isFullscreen ? SidebarMode.Hidden : SidebarLayout.EffectiveMode(_uiSettings.SidebarMode, windowWidth);
        double width = SidebarLayout.ColumnWidth(mode, _uiSettings.SidebarWidth, windowWidth);
        SidebarColumn.MinWidth = 0;
        SidebarColumn.MaxWidth = double.PositiveInfinity;
        SidebarColumn.Width = new GridLength(width);
        if (mode == SidebarMode.Expanded)
        {
            SidebarColumn.MinWidth = SidebarLayout.MinimumWidth;
            SidebarColumn.MaxWidth = SidebarLayout.MaximumFor(windowWidth);
        }
        Sidebar.Visibility = mode == SidebarMode.Hidden ? Visibility.Collapsed : Visibility.Visible;
        Sidebar.Mode = mode == SidebarMode.Rail ? SidebarMode.Rail : SidebarMode.Expanded;
        Sidebar.Density = _uiSettings.SidebarDensity;
        SidebarSplitter.Visibility = mode == SidebarMode.Expanded ? Visibility.Visible : Visibility.Collapsed;
        Ui.SetIsActive(SidebarToggleButton, false);
        ApplyResponsiveChrome(windowWidth);
    }

    /// <summary>The sidebar mode currently shown (may be the rail in a compact window while the preference is Expanded).</summary>
    internal SidebarMode EffectiveSidebarMode => _isFullscreen ? SidebarMode.Hidden : SidebarLayout.EffectiveMode(_uiSettings.SidebarMode, ActualWidth > 0 ? ActualWidth : Width);

    /// <summary>
    /// Narrow windows (small screens or 125–150 % scaling) drop secondary labels from the top bar; every action keeps
    /// its icon, tooltip and accessible name. Presentation only.
    /// </summary>
    private void ApplyResponsiveChrome(double windowWidth)
    {
        if (Wordmark is null) return;
        Wordmark.Visibility = windowWidth < 1000 ? Visibility.Collapsed : Visibility.Visible;
        bool labels = windowWidth >= 1240;
        RestoreAllText.Visibility = labels ? Visibility.Visible : Visibility.Collapsed;
        RestartSessionText.Visibility = labels ? Visibility.Visible : Visibility.Collapsed;
        ThreeLayoutText.Visibility = windowWidth < 1120 ? Visibility.Collapsed : Visibility.Visible;
        Sidebar.CanExpand = !SidebarLayout.IsCompact(windowWidth);
    }

    private void RememberSidebarWidth()
    {
        if (_uiSettings.SidebarMode != SidebarMode.Expanded || SidebarColumn.ActualWidth <= 0) return;
        SaveUiSettings(_uiSettings with { SidebarWidth = SidebarColumn.ActualWidth });
    }

    private void SidebarSplitter_DragCompleted(object sender, DragCompletedEventArgs e) => RememberSidebarWidth();

    private void SidebarSplitter_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) RememberSidebarWidth();
    }

    private void SidebarSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        SaveUiSettings(_uiSettings with { SidebarWidth = SidebarLayout.DefaultWidth });
        ApplySidebarMode();
    }

    private void Sidebar_GameTileClicked(object? sender, string gameId)
    {
        SelectGameGroup(gameId);
        if (!_sidebarModel.IsExpanded(gameId)) _sidebarModel.SetExpanded(gameId, true);
        SetSidebarMode(SidebarMode.Expanded);
        RefreshSidebar();
        Sidebar.ScrollToGame(gameId);
    }

    private void RememberCollapsedGames() =>
        SaveUiSettings(_uiSettings with { CollapsedGameIds = _sidebarModel.CollapsedGameIds.ToArray() });

    // ------------------------------------------------------------------ account menu

    private void AccountMenuButton_Click(object sender, RoutedEventArgs e)
    {
        ContextMenu menu = BuildAccountMenu();
        menu.PlacementTarget = AccountMenuButton;
        menu.IsOpen = true;
    }

    /// <summary>Every 1.x account action (updates, device, sign-out) plus Reset layout, in one menu.</summary>
    private ContextMenu BuildAccountMenu()
    {
        UiText text = UiText.Instance;
        var menu = new ContextMenu();
        Ui.AlignBelowRight(menu);
        menu.Items.Add(new MenuItem { Header = text["account.signedInAs"], Style = (Style)FindResource("MenuItem.Heading") });
        menu.Items.Add(new MenuItem { Header = string.IsNullOrEmpty(_accountEmail) ? "—" : _accountEmail, IsEnabled = false, Name = "AccountEmailItem" });
        menu.Items.Add(new MenuItem { Header = text.Format("account.plan", BillingPolicy.GetPlanLabel(_licensingSession.License)), IsEnabled = false });
        if (UpgradeButton.Visibility == Visibility.Visible)
            menu.Items.Add(Item("account.upgrade", Glyphs.Star, "UpgradeMenuItem", () => UpgradeButton_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        MenuItem updates = Item("account.updates", Glyphs.Sync, "CheckForUpdatesMenuItem", () => CheckUpdatesButton_Click(this, new RoutedEventArgs()));
        updates.IsEnabled = !_updateCheckRunning;
        menu.Items.Add(updates);
        MenuItem reset = Item("account.resetLayout", Glyphs.Refresh, "ResetLayoutMenuItem", () => ReloadAllButton_Click(this, new RoutedEventArgs()));
        reset.ToolTip = text["account.resetLayout.tooltip"];
        menu.Items.Add(reset);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("account.device", Glyphs.Lock, "DeactivateDeviceMenuItem", () => DeactivateButton_Click(this, new RoutedEventArgs())));
        menu.Items.Add(Item("account.signOut", Glyphs.ChevronLeft, "SignOutMenuItem", () => SignOutButton_Click(this, new RoutedEventArgs())));
        menu.Items.Add(Item("account.signOutAll", Glyphs.Contact, "SignOutEverywhereMenuItem", () => SignOutEverywhereButton_Click(this, new RoutedEventArgs())));
        return menu;
    }

    private static MenuItem Item(string key, string glyph, string name, Action action)
    {
        var item = new MenuItem { Header = UiText.Instance[key], Name = name };
        Ui.SetGlyph(item, glyph);
        AutomationProperties.SetAutomationId(item, name);
        item.Click += (_, _) => action();
        return item;
    }

    // ------------------------------------------------------------------ settings and resource manager

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(new SettingsHost(this)) { Owner = this };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void ResourceManagerButton_Click(object sender, RoutedEventArgs e) => OpenResourceManager();

    /// <summary>
    /// One Resource Manager per application. Reopening focuses the existing window (restoring it if minimized). The
    /// window reads the existing monitor's feed; it never creates a sampler, and closing it does not stop monitoring.
    /// </summary>
    private void OpenResourceManager(string section = "Overview")
    {
        // Not IsLoaded: a window that was created but has not loaded yet is still the single instance.
        if (_resourceManagerWindow is not null)
        {
            if (_resourceManagerWindow.WindowState == WindowState.Minimized) _resourceManagerWindow.WindowState = WindowState.Normal;
            if (section == "Modes") _resourceManagerWindow.ShowSection(section);
            _resourceManagerWindow.Activate();
            return;
        }
        _resourceManagerWindow = new ResourceManagerWindow(_sidebarModel, _resourceMonitor, _resourcePolicy,
            _uiSettings.ResourceControls, SaveResourceControls) { Owner = this };
        _resourceManagerWindow.ShowSection(section);
        _resourceManagerWindow.Closed += (_, _) => _resourceManagerWindow = null;
        _resourceManagerWindow.Show();
    }

    private bool SaveResourceControls(Resources.Policy.ResourceControlPreferences preferences)
    {
        if (!preferences.IsValid) return false;
        UiSettings next = _uiSettings with { ResourceControls = preferences };
        // An emergency action takes effect even if disk persistence fails.
        if (preferences.Disabled) _resourcePolicy?.ApplyPreferences(preferences);
        bool saved = _uiSettingsStore.Save(next);
        if (saved || preferences.Disabled) _uiSettings = next;
        if (saved && !preferences.Disabled) _resourcePolicy?.ApplyPreferences(preferences);
        return saved;
    }

    /// <summary>Settings saves only the mode (after its own confirmation); an open Resource Manager follows.</summary>
    private bool SaveResourceControlsFromSettings(Resources.Policy.PolicyMode mode)
    {
        Resources.Policy.ResourceControlPreferences next = _uiSettings.ResourceControls with { Mode = mode };
        bool saved = SaveResourceControls(next);
        if (saved) _resourceManagerWindow?.ReloadResourceControls(next);
        return saved;
    }

    /// <summary>Probe evidence: open Resource Manager windows of this application and the monitor's handler counts.</summary>
    internal int ResourceManagerWindowCountForProbe => Application.Current.Windows.OfType<ResourceManagerWindow>().Count();
    internal (int Sampled, int Ticked) ResourceSubscribersForProbe => _resourceMonitor?.SubscriberCounts ?? (0, 0);
    /// <summary>Probe evidence (Phase 5E.1): the shadow-mode policy service, or null when monitoring is unavailable.</summary>
    internal Resources.Policy.ResourcePolicyService? ShadowPolicyForProbe => _resourcePolicy;

    /// <summary>Settings talks to the window only through this adapter (no access to sessions or the library).</summary>
    private sealed class SettingsHost(MainWindow window) : ISettingsHost
    {
        public UiLanguage Language => window._uiSettings.Language;
        public void SetLanguage(UiLanguage language) => window.SetLanguage(language);
        public SidebarMode SidebarMode => window._uiSettings.SidebarMode;
        public void SetSidebarMode(SidebarMode mode) => window.SetSidebarMode(mode);
        public SidebarDensity SidebarDensity => window._uiSettings.SidebarDensity;
        public void SetSidebarDensity(SidebarDensity density) => window.SetSidebarDensity(density);
        public void ResetSidebarWidth() { window.SaveUiSettings(window._uiSettings with { SidebarWidth = SidebarLayout.DefaultWidth }); window.ApplySidebarMode(); }
        public bool ToolbarsVisible => window._toolbarVisible;
        public void SetToolbarsVisible(bool visible) { if (visible != window._toolbarVisible) window.ToggleToolbars(); }
        public int MaxSessions => window._maxSessions;
        public string PlanLabel => window.CurrentPlanLabel;
        public bool DiagnosticsEnabled => window._diagnosticsOptions.Enabled;
        public string Version => typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
                                 ?? typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "—";
        public void ResetLayout() => window.ReloadAllButton_Click(window, new RoutedEventArgs());
        public void CheckForUpdates() => window.CheckUpdatesButton_Click(window, new RoutedEventArgs());
        public void OpenResourceManager() => window.OpenResourceManager(Config.AppConfig.IsPublicRelease ? "Overview" : "Modes");
        public Resources.Policy.PolicyMode? MemoryMode => window._resourcePolicy is null ? null : window._uiSettings.ResourceControls.Mode;
        public string MemoryStatus => ResourceControlsModel.StatusText(window._resourcePolicy, window._resourcePolicy?.ActualView, UiText.Instance);
        public bool SetMemoryMode(Resources.Policy.PolicyMode mode) => window.SaveResourceControlsFromSettings(mode);
        public StartupMode StartupMode => window.StartupSettings.Mode;
        public string? StartupWorkspaceId => window.StartupSettings.WorkspaceId;
        public IReadOnlyList<WorkspaceChoice> StartupWorkspaces => window._savedWorkspaces
            .Select(item => new WorkspaceChoice(item.Id, item.Name)).ToArray();
        public bool CanRetryStartup => !window.ArrangementCommands.IsActivating && window.GetRetryTarget() is not null;
        public string SaveStartup(StartupMode mode, string? id)
        {
            try
            {
                if (window.ArrangementCommands.IsActivating) return UiText.Instance["arr.issue.Busy"];
                window.ConfigureStartup(mode, id);
                return UiText.Instance["arr.settings.saved"];
            }
            catch (Exception error) when (IsArrangementError(error)) { return window.DescribeArrangementError(error); }
        }
        public async Task<string?> RetryStartupAsync(Window owner)
        {
            try
            {
                return window.GetRetryTarget() is { } target ? await window.ReviewWorkspaceAsync(owner, target, retry: true) : null;
            }
            catch (Exception error) when (IsArrangementError(error)) { return window.DescribeArrangementError(error); }
        }
    }

    // ------------------------------------------------------------------ empty positions

    private void EmptyPosition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } button || !int.TryParse(tag, out int position)) return;
        ContextMenu menu = BuildEmptyPositionMenu(position);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// Accounts that can be placed in an empty position: running background sessions (shown here, nothing starts)
    /// and saved accounts the session manager would allow to start now (started here through the workspace).
    /// </summary>
    private ContextMenu BuildEmptyPositionMenu(int position)
    {
        UiText text = UiText.Instance;
        SessionManager sessions = _sessionServices.Sessions;
        var menu = new ContextMenu();
        if (!CanUsePosition(position) || _workspace.ProfileAt(position) is not null)
        {
            menu.Items.Add(new MenuItem { Header = text.Format("top.position.locked", position), IsEnabled = false });
            return menu;
        }

        LibraryProfile[] background = _library.Profiles
            .Where(profile => sessions.GetStatus(profile.Id) is ProfileSessionStatus.Running &&
                              !(_workspace.PositionOf(profile.Id) is int at && _shownAccounts.Contains(at)))
            .ToArray();
        if (background.Length > 0)
        {
            menu.Items.Add(new MenuItem { Header = text["empty.menu.background"], Style = (Style)FindResource("MenuItem.Heading") });
            foreach (LibraryProfile profile in background.Take(EmptyMenuPerGame))
            {
                string id = profile.Id;
                MenuItem item = Item("empty.menu.showHere", Glyphs.FullScreen, "ShowHere_" + id.Replace('-', '_'), () => { ShowProfileInPosition(id, position); QueueRefresh(); });
                item.Header = text.Format("empty.menu.showHere", profile.DisplayName);
                item.ToolTip = _library.FindGame(profile.GameId)?.DisplayName;
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(new MenuItem { Header = text["empty.menu.saved"], Style = (Style)FindResource("MenuItem.Heading") });
        int added = 0, hidden = 0;
        SessionStartDecision? blocked = null;
        foreach (LibraryGame game in _library.Games)
        {
            LibraryProfile[] startable = _library.ProfilesOf(game.Id)
                .Where(profile => sessions.GetStatus(profile.Id) is ProfileSessionStatus.NotRunning or ProfileSessionStatus.Sleeping)
                .Where(profile =>
                {
                    SessionStartDecision decision = sessions.CanStart(profile.Id);
                    if (decision != SessionStartDecision.Started && decision != SessionStartDecision.ProfileNotEntitled) blocked ??= decision;
                    return decision == SessionStartDecision.Started;
                })
                .ToArray();
            if (startable.Length == 0) continue;
            int room = Math.Min(EmptyMenuPerGame, EmptyMenuTotal - added);
            if (room <= 0) { hidden += startable.Length; continue; }
            foreach (LibraryProfile profile in startable.Take(room))
            {
                string id = profile.Id;
                MenuItem item = Item("sidebar.start", Glyphs.Play, "StartHere_" + id.Replace('-', '_'), () => _ = StartAtPositionAsync(id, position, reveal: true));
                item.Header = $"{profile.DisplayName}  ·  {game.DisplayName}";
                item.ToolTip = text["sidebar.start.tooltip"];
                menu.Items.Add(item);
                added++;
            }
            hidden += Math.Max(0, startable.Length - room);
        }
        if (added == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = blocked is SessionStartDecision decision ? StatePresentation.Blocked(decision, _maxSessions) : text["empty.menu.none"],
                IsEnabled = false
            });
        }
        if (hidden > 0)
        {
            MenuItem more = Item("empty.menu.more", Glyphs.ChevronRight, "EmptyMore", () => SetSidebarMode(SidebarMode.Expanded));
            more.Header = text.Format("empty.menu.more", hidden);
            menu.Items.Add(more);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("empty.menu.library", Glyphs.Menu, "OpenLibrary", () => SetSidebarMode(SidebarMode.Expanded)));
        return menu;
    }
}

/// <summary>What the Settings window may change. Presentation preferences and existing commands only.</summary>
public sealed record WorkspaceChoice(string Id, string Name);

public interface ISettingsHost
{
    UiLanguage Language { get; }
    void SetLanguage(UiLanguage language);
    SidebarMode SidebarMode { get; }
    void SetSidebarMode(SidebarMode mode);
    SidebarDensity SidebarDensity { get; }
    void SetSidebarDensity(SidebarDensity density);
    void ResetSidebarWidth();
    bool ToolbarsVisible { get; }
    void SetToolbarsVisible(bool visible);
    int MaxSessions { get; }
    string PlanLabel { get; }
    bool DiagnosticsEnabled { get; }
    string Version { get; }
    void ResetLayout();
    void CheckForUpdates();
    void OpenResourceManager();
    /// <summary>The saved memory optimization mode, or null when optimization settings are unavailable in this run.</summary>
    Resources.Policy.PolicyMode? MemoryMode { get; }
    string MemoryStatus { get; }
    /// <summary>Saves a mode the user already confirmed (Balanced, Conservative) or chose (Performance).</summary>
    bool SetMemoryMode(Resources.Policy.PolicyMode mode);
    StartupMode StartupMode { get; }
    string? StartupWorkspaceId { get; }
    IReadOnlyList<WorkspaceChoice> StartupWorkspaces { get; }
    bool CanRetryStartup { get; }
    string SaveStartup(StartupMode mode, string? id);
    Task<string?> RetryStartupAsync(Window owner);
}
