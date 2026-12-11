using System.Windows;
using System.Windows.Controls;
using PokeQuad.Presentation;
using PokeQuad.Resources.Policy;
using PokeQuad.Workspaces;

namespace PokeQuad;

/// <summary>
/// DRIFTR settings. Every option here is a presentation preference or an existing 1.x command reached through
/// <see cref="ISettingsHost"/>; the window has no access to sessions, profiles, the library or licensing.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly ISettingsHost _host;
    private bool _syncing;

    public SettingsWindow(ISettingsHost host)
    {
        _host = host;
        InitializeComponent();
        UiText.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => UiText.Instance.LanguageChanged -= OnLanguageChanged;
        Activated += (_, _) => Sync();
        Sync();
    }

    /// <summary>Selects a section by name (General, Appearance, Sessions, Resources, Advanced, About).</summary>
    public void ShowSection(string section)
    {
        foreach (ListBoxItem item in SectionList.Items)
            if ((string)item.Tag == section) SectionList.SelectedItem = item;
    }

    internal string CurrentSection => (SectionList.SelectedItem as ListBoxItem)?.Tag as string ?? "General";

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        StartupNotice.Text = string.Empty;
        Sync();
    }

    /// <summary>Reflects the host's current state without raising any change back to it.</summary>
    private void Sync()
    {
        _syncing = true;
        try
        {
            UiText text = UiText.Instance;
            EnglishChoice.IsChecked = _host.Language == UiLanguage.English;
            PortugueseChoice.IsChecked = _host.Language == UiLanguage.Portuguese;
            SidebarExpandedChoice.IsChecked = _host.SidebarMode == SidebarMode.Expanded;
            SidebarRailChoice.IsChecked = _host.SidebarMode == SidebarMode.Rail;
            SidebarHiddenChoice.IsChecked = _host.SidebarMode == SidebarMode.Hidden;
            DensityComfortableChoice.IsChecked = _host.SidebarDensity == SidebarDensity.Comfortable;
            DensityCompactChoice.IsChecked = _host.SidebarDensity == SidebarDensity.Compact;
            ToolbarsSwitch.IsChecked = _host.ToolbarsVisible;
            PlanText.Text = _host.PlanLabel;
            SessionsText.Text = _host.MaxSessions == 1 ? text["settings.sessions.plan.one"] : text.Format("settings.sessions.plan", _host.MaxSessions);
            DiagnosticsText.Text = text[_host.DiagnosticsEnabled ? "settings.advanced.diagnostics.on" : "settings.advanced.diagnostics.off"];
            DiagnosticsIcon.Foreground = (System.Windows.Media.Brush)FindResource(_host.DiagnosticsEnabled ? "Brush.Warning" : "Brush.TextTertiary");
            VersionText.Text = text.Format("settings.version", _host.Version);
            StartupModeChoice.ItemsSource = Enum.GetValues<StartupMode>()
                .Select(mode => new StartupChoice(mode, text["arr.mode." + mode])).ToArray();
            StartupModeChoice.SelectedValue = _host.StartupMode;
            StartupWorkspaceChoice.ItemsSource = _host.StartupWorkspaces;
            StartupWorkspaceChoice.SelectedValue = _host.StartupWorkspaceId;
            RetryStartupButton.IsEnabled = _host.CanRetryStartup;
            SyncMemoryMode();
            UpdateStartupPicker();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, SectionList) || WorkspacesSection is null) return; // during InitializeComponent
        string section = CurrentSection;
        GeneralSection.Visibility = Show(section == "General");
        AppearanceSection.Visibility = Show(section == "Appearance");
        SessionsSection.Visibility = Show(section == "Sessions");
        WorkspacesSection.Visibility = Show(section == "Workspaces");
        ResourcesSection.Visibility = Show(section == "Resources");
        AdvancedSection.Visibility = Show(section == "Advanced");
        AboutSection.Visibility = Show(section == "About");
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Language_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _host.SetLanguage(ReferenceEquals(sender, PortugueseChoice) ? UiLanguage.Portuguese : UiLanguage.English);
    }

    private void SidebarMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out SidebarMode mode)) return;
        _host.SetSidebarMode(mode);
    }

    private void Density_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out SidebarDensity density)) return;
        _host.SetSidebarDensity(density);
    }

    private void StartupMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStartupPicker();

    private void UpdateStartupPicker()
    {
        if (StartupWorkspaceChoice is not null)
            StartupWorkspaceChoice.IsEnabled = StartupModeChoice.SelectedValue is StartupMode.OpenWorkspace;
    }

    private void SaveStartup_Click(object sender, RoutedEventArgs e)
    {
        if (StartupModeChoice.SelectedValue is not StartupMode mode) return;
        string? id = mode == StartupMode.OpenWorkspace ? StartupWorkspaceChoice.SelectedValue as string : null;
        StartupNotice.Text = mode == StartupMode.OpenWorkspace && id is null
            ? UiText.Instance["arr.settings.pick"] : _host.SaveStartup(mode, id);
        Sync();
    }

    private async void RetryStartup_Click(object sender, RoutedEventArgs e)
    {
        RetryStartupButton.IsEnabled = false;
        SaveStartupButton.IsEnabled = false;
        try { StartupNotice.Text = await _host.RetryStartupAsync(this) ?? ""; }
        finally
        {
            if (IsLoaded)
            {
                SaveStartupButton.IsEnabled = true;
                Sync();
            }
        }
    }

    private sealed record StartupChoice(StartupMode Mode, string Label);

    private void ResetWidth_Click(object sender, RoutedEventArgs e) => _host.ResetSidebarWidth();

    private void Toolbars_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _host.SetToolbarsVisible(ToolbarsSwitch.IsChecked == true);
    }

    private void SyncMemoryMode()
    {
        PolicyMode? mode = _host.MemoryMode;
        MemoryModeChoices.IsEnabled = mode is not null;
        MemoryPerformanceChoice.IsChecked = mode == PolicyMode.Performance;
        MemoryBalancedChoice.IsChecked = mode == PolicyMode.Balanced;
        MemoryConservativeChoice.IsChecked = mode == PolicyMode.Conservative;
        MemoryStatusText.Text = mode is null ? UiText.Instance["settings.memory.unavailable"] : _host.MemoryStatus;
    }

    /// <summary>Balanced and Conservative are saved only after the user confirms them; declining keeps the saved mode.</summary>
    private void MemoryMode_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out PolicyMode mode) ||
            _host.MemoryMode is not PolicyMode current) return;
        if (mode != current && MemoryOptimizationConsent.Confirm(this, current, mode)) _host.SetMemoryMode(mode);
        _syncing = true;
        try { SyncMemoryMode(); }
        finally { _syncing = false; }
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e) => _host.ResetLayout();
    private void OpenResourceManager_Click(object sender, RoutedEventArgs e) => _host.OpenResourceManager();
    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => _host.CheckForUpdates();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
