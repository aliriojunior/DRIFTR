using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Workspaces;

namespace PokeQuad.Controls;

internal enum ArrangementAction { OpenFavorite, RemoveFavorite, FavoriteUp, FavoriteDown, Save, Open, Rename, Update, Duplicate, Delete }
internal sealed record ArrangementRequest(ArrangementAction Action, Favorite? Favorite = null, SavedWorkspace? Workspace = null);

public sealed record FavoriteDisplay(Favorite Favorite, SidebarRow? Row, string Label)
{
    public bool Available => Row is not null;
    public bool HasAccount => Row is SidebarAccountRow;
    public bool HasGame => Row is SidebarGameRow;
    public string Tooltip => Available ? Label : $"{Label} ({Favorite.Id})";
}

public partial class ArrangementSections : UserControl
{
    public ArrangementSections() => InitializeComponent();

    internal event EventHandler<ArrangementRequest>? Requested;
    internal IReadOnlyList<FavoriteDisplay> Favorites { get; private set; } = [];
    internal IReadOnlyList<SavedWorkspace> Workspaces { get; private set; } = [];

    internal void Update(IReadOnlyList<FavoriteDisplay> favorites, IReadOnlyList<SavedWorkspace> workspaces)
    {
        if (!Favorites.SequenceEqual(favorites) ||
            (favorites.Any(item => !item.Available) && _language != UiText.Instance.Language))
        {
            Favorites = favorites;
            FavoritesList.ItemsSource = favorites;
        }
        if (!Workspaces.SequenceEqual(workspaces))
        {
            Workspaces = workspaces;
            WorkspacesList.ItemsSource = workspaces;
        }
        FavoritesHint.Visibility = Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _language = UiText.Instance.Language;
    }

    private UiLanguage _language;
    internal void SetBusy(bool busy) => IsEnabled = !busy;
    internal void SetNotice(string notice)
    {
        Notice.Text = notice;
        Notice.ToolTip = notice;
        Notice.Visibility = notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(Notice, notice);
    }

    private void Send(ArrangementRequest request) => Requested?.Invoke(this, request);
    private void Save_Click(object sender, RoutedEventArgs e) => Send(new(ArrangementAction.Save));
    private void OpenFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FavoriteDisplay row }) Send(new(ArrangementAction.OpenFavorite, row.Favorite));
    }

    private void OpenWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SavedWorkspace row }) Send(new(ArrangementAction.Open, Workspace: row));
    }

    private void FavoriteMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FavoriteDisplay row } button) return;
        ShowMenu(button, new(ArrangementAction.FavoriteUp, row.Favorite), new(ArrangementAction.FavoriteDown, row.Favorite),
            new(ArrangementAction.RemoveFavorite, row.Favorite));
    }

    private void WorkspaceMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SavedWorkspace row } button) return;
        ShowMenu(button, new(ArrangementAction.Rename, Workspace: row), new(ArrangementAction.Update, Workspace: row),
            new(ArrangementAction.Duplicate, Workspace: row), new(ArrangementAction.Delete, Workspace: row));
    }

    private void ShowMenu(Button button, params ArrangementRequest[] requests)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (ArrangementRequest request in requests)
        {
            var item = new MenuItem { Header = UiText.Instance["arr.action." + request.Action] };
            item.Click += (_, _) => Send(request);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
