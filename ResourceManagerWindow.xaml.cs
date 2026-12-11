using System.Windows;
using System.Windows.Controls;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;

namespace PokeQuad;

/// <summary>Shows the existing resource monitor and manages optimization preferences.</summary>
public partial class ResourceManagerWindow : Window
{
    private readonly ResourceManagerModel _model;

    public ResourceManagerWindow(SidebarModel sidebar, IResourceSnapshotFeed? feed, ResourcePolicyService? policy = null,
        ResourceControlPreferences? preferences = null, Func<ResourceControlPreferences, bool>? savePreferences = null)
        : this(new ResourceManagerModel(feed, new SidebarResourceDirectory(sidebar), policy: policy,
            preferences: preferences, savePreferences: savePreferences))
    {
    }

    /// <summary>For synthetic fixtures: any model (attached or not). The window still detaches it when it closes.</summary>
    internal ResourceManagerWindow(ResourceManagerModel model)
    {
        InitializeComponent();
        // DRIFTR 2.1: the Optimization section is public; the shadow-policy diagnostics inside it are not.
        if (Config.AppConfig.IsPublicRelease) ShadowPolicyDiagnostics.Visibility = Visibility.Collapsed;
        _model = model;
        DataContext = model;
        model.Attach();
        InitializeResourceControls();
        Closed += (_, _) => model.Detach();
    }

    internal ResourceManagerModel Model => _model;

    internal bool HasResourceControls => ModeGrid.Children.OfType<RadioButton>().Count() == 3;

    /// <summary>Overview, Games, Accounts, Diagnostics or Modes.</summary>
    internal void ShowSection(string section)
    {
        foreach (ListBoxItem item in SectionList.Items)
            if (item.Visibility == Visibility.Visible && (string)item.Tag == section) SectionList.SelectedItem = item;
    }

    internal string CurrentSection => (SectionList.SelectedItem as ListBoxItem)?.Tag as string ?? "Overview";

    private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OverviewSection is null) return;   // during InitializeComponent
        string section = CurrentSection;
        OverviewSection.Visibility = section == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        GamesSection.Visibility = section == "Games" ? Visibility.Visible : Visibility.Collapsed;
        AccountsSection.Visibility = section == "Accounts" ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsSection.Visibility = section == "Diagnostics" ? Visibility.Visible : Visibility.Collapsed;
        ModesSection.Visibility = section == "Modes" ? Visibility.Visible : Visibility.Collapsed;
        // The sort applies to the two lists only; elsewhere the footer would describe something that is not on screen.
        SortStatus.Visibility = section is "Games" or "Accounts" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out ResourceSortKey key)) _model.SortBy(key);
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => _model.SearchText = string.Empty;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
