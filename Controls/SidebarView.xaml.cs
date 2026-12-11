using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PokeQuad.Library;
using PokeQuad.Presentation;

namespace PokeQuad.Controls;

public enum SidebarAction
{
    AddGame,
    EditGame,
    RemoveGame,
    MoveGameUp,
    MoveGameDown,
    AddAccount,
    RenameAccount,
    RemoveAccount,
    MoveAccountUp,
    MoveAccountDown,
    Start,
    Stop,
    Retry,
    /// <summary>Show the account: focus its position or window, or bring a background session into the selected position.</summary>
    Select,
    ShowInPosition,
    MoveToBackground,
    ToggleGame,
    /// <summary>The user selected a game group (or a stopped account of it): the numbered buttons follow that group.</summary>
    SelectGame,
    FavoriteGame,
    FavoriteAccount
}

public sealed class SidebarActionEventArgs(SidebarAction action, string? id, int position = 0) : EventArgs
{
    public SidebarAction Action { get; } = action;
    public string? Id { get; } = id;
    public int Position { get; } = position;
}

/// <summary>
/// The Game Library sidebar. It only displays <see cref="SidebarModel"/> and raises <see cref="ActionRequested"/>;
/// the window performs every action through the session workspace and the library. Expanding or collapsing a game
/// only changes rows: no session or browser control is created, moved or closed.
/// Keyboard: arrows move, Enter shows or starts, Space or Left/Right toggles a game, F2 renames, Delete removes,
/// Ctrl+Up/Down reorders.
/// </summary>
public partial class SidebarView : UserControl
{
    public SidebarView()
    {
        InitializeComponent();
    }

    public event EventHandler<SidebarActionEventArgs>? ActionRequested;
    /// <summary>The user asked to switch between the expanded library and the icon rail.</summary>
    public event EventHandler? ModeToggleRequested;
    /// <summary>A game tile in the icon rail was clicked (the window expands the sidebar at that game).</summary>
    public event EventHandler<string>? GameTileClicked;
    public event EventHandler? OpenResourceManagerRequested;
    public event EventHandler<bool>? ResourceDetailsToggled;

    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode), typeof(SidebarMode), typeof(SidebarView),
        new PropertyMetadata(SidebarMode.Expanded, (d, _) => ((SidebarView)d).ApplyMode()));

    /// <summary>Expanded library or icon rail. Switching only swaps templates; the row models are kept.</summary>
    public SidebarMode Mode
    {
        get => (SidebarMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public static readonly DependencyProperty DensityProperty = DependencyProperty.Register(
        nameof(Density), typeof(SidebarDensity), typeof(SidebarView), new PropertyMetadata(SidebarDensity.Comfortable));

    /// <summary>
    /// Comfortable or compact rows. Row templates react through triggers: the same row objects and containers are
    /// kept, so focus, selection and scrolling survive and no browser is touched.
    /// </summary>
    public SidebarDensity Density
    {
        get => (SidebarDensity)GetValue(DensityProperty);
        set => SetValue(DensityProperty, value);
    }

    private bool _resourceDetailsExpanded = true;

    public bool ResourceDetailsExpanded
    {
        get => _resourceDetailsExpanded;
        set
        {
            _resourceDetailsExpanded = value;
            ResourceDetails.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ResourceCompact.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            ResourceChevron.Text = value ? Glyphs.ChevronDown : Glyphs.ChevronRight;
        }
    }

    /// <summary>False in compact windows: the rail's expand button is hidden because the full library does not fit.</summary>
    public bool CanExpand
    {
        get => ExpandSidebarButton.Visibility == Visibility.Visible;
        set => ExpandSidebarButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the reserved Favorites and Workspaces areas (design preview only; not interactive).</summary>
    public bool ShowReservedSections
    {
        get => ReservedSections.Visibility == Visibility.Visible;
        set => ReservedSections.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyMode()
    {
        bool rail = Mode == SidebarMode.Rail;
        ExpandedView.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        RailView.Visibility = rail ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Brings a game's row into view and gives it keyboard focus.</summary>
    public void ScrollToGame(string gameId)
    {
        object? row = RowsList.Items.OfType<SidebarGameRow>().FirstOrDefault(game => game.GameId == gameId);
        if (row is null) return;
        RowsList.ScrollIntoView(row);
        RowsList.SelectedItem = row;
    }

    private void CollapseSidebar_Click(object sender, RoutedEventArgs e) => ModeToggleRequested?.Invoke(this, EventArgs.Empty);
    private void RailGame_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf<SidebarGameRow>(sender) is { } game) GameTileClicked?.Invoke(this, game.GameId);
    }
    private void OpenResourceManager_Click(object sender, RoutedEventArgs e) => OpenResourceManagerRequested?.Invoke(this, EventArgs.Empty);
    private void ToggleResources_Click(object sender, RoutedEventArgs e)
    {
        ResourceDetailsExpanded = !ResourceDetailsExpanded;
        ResourceDetailsToggled?.Invoke(this, ResourceDetailsExpanded);
    }

    // Right-click on a row opens the same menu as its ⋯ button.
    private void RowsList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        ListBoxItem? container = ItemsControl.ContainerFromElement(RowsList, source) as ListBoxItem;
        if (container?.DataContext is SidebarGameRow game) { OpenGameMenu(game, container); e.Handled = true; }
        else if (container?.DataContext is SidebarAccountRow account) { OpenAccountMenu(account, container); e.Handled = true; }
    }


    /// <summary>Positions offered by "Show in position" (the plan's visible positions).</summary>
    public int AvailablePositions { get; set; } = 1;

    private void Raise(SidebarAction action, string? id, int position = 0) =>
        ActionRequested?.Invoke(this, new SidebarActionEventArgs(action, id, position));

    private static T? RowOf<T>(object sender) where T : SidebarRow => (sender as FrameworkElement)?.Tag as T;

    private void AddGame_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.AddGame, null);
    private void ToggleGame_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.ToggleGame, RowOf<SidebarGameRow>(sender)?.GameId);
    private void AddAccount_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.AddAccount, RowOf<SidebarGameRow>(sender)?.GameId);
    private void Start_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.Start, RowOf<SidebarAccountRow>(sender)?.ProfileId);
    private void Stop_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.Stop, RowOf<SidebarAccountRow>(sender)?.ProfileId);
    private void Retry_Click(object sender, RoutedEventArgs e) => Raise(SidebarAction.Retry, RowOf<SidebarAccountRow>(sender)?.ProfileId);

    private void GameMenu_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf<SidebarGameRow>(sender) is { } row) OpenGameMenu(row, sender);
    }

    private void OpenGameMenu(SidebarGameRow row, object target)
    {
        UiText text = UiText.Instance;
        var menu = new ContextMenu();
        menu.Items.Add(Item(text["menu.addAccount"], Glyphs.Add, () => Raise(SidebarAction.AddAccount, row.GameId)));
        menu.Items.Add(Item(text["arr.favorite"], "\uE734", () => Raise(SidebarAction.FavoriteGame, row.GameId)));
        menu.Items.Add(Item(text[row.IsBuiltIn ? "menu.renameGame" : "menu.editGame"], Glyphs.Edit, () => Raise(SidebarAction.EditGame, row.GameId)));
        menu.Items.Add(Item(text["menu.moveUp"], string.Empty, () => Raise(SidebarAction.MoveGameUp, row.GameId), "Ctrl+↑"));
        menu.Items.Add(Item(text["menu.moveDown"], string.Empty, () => Raise(SidebarAction.MoveGameDown, row.GameId), "Ctrl+↓"));
        if (!row.IsBuiltIn)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(text["menu.removeGame"], string.Empty, () => Raise(SidebarAction.RemoveGame, row.GameId), "Del"));
        }
        Open(menu, target);
    }

    private void AccountMenu_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf<SidebarAccountRow>(sender) is { } row) OpenAccountMenu(row, sender);
    }

    private void OpenAccountMenu(SidebarAccountRow row, object target)
    {
        UiText text = UiText.Instance;
        var menu = new ContextMenu();
        menu.Items.Add(Item(text["arr.favorite"], "\uE734", () => Raise(SidebarAction.FavoriteAccount, row.ProfileId)));
        bool running = row.State is SidebarSessionState.Running or SidebarSessionState.Background;
        if (running)
        {
            for (int position = 1; position <= AvailablePositions; position++)
            {
                int targetPosition = position;
                menu.Items.Add(Item(text.Format("menu.showIn", targetPosition), Glyphs.FullScreen,
                    () => Raise(SidebarAction.ShowInPosition, row.ProfileId, targetPosition),
                    targetPosition <= 4 ? $"Ctrl+{targetPosition}" : null)); // Ctrl+1-4 only; positions 5-16 are experimental
            }
            if (row.State == SidebarSessionState.Running)
                menu.Items.Add(Item(text["menu.background"], string.Empty, () => Raise(SidebarAction.MoveToBackground, row.ProfileId)));
            menu.Items.Add(new Separator());
        }
        if (row.CanStart) menu.Items.Add(Item(text["menu.start"], Glyphs.Play, () => Raise(SidebarAction.Start, row.ProfileId), "Enter"));
        if (row.CanRetry) menu.Items.Add(Item(text["menu.retry"], Glyphs.Refresh, () => Raise(SidebarAction.Retry, row.ProfileId)));
        if (row.CanStop) menu.Items.Add(Item(text["menu.stop"], Glyphs.Stop, () => Raise(SidebarAction.Stop, row.ProfileId)));
        if (!row.CanStart && row.State == SidebarSessionState.Stopped && row.BlockedText.Length > 0)
            menu.Items.Add(new MenuItem { Header = row.BlockedText, IsEnabled = false });
        menu.Items.Add(Item(text["menu.rename"], Glyphs.Edit, () => Raise(SidebarAction.RenameAccount, row.ProfileId), "F2"));
        menu.Items.Add(Item(text["menu.moveUp"], string.Empty, () => Raise(SidebarAction.MoveAccountUp, row.ProfileId), "Ctrl+↑"));
        menu.Items.Add(Item(text["menu.moveDown"], string.Empty, () => Raise(SidebarAction.MoveAccountDown, row.ProfileId), "Ctrl+↓"));
        if (!row.IsLegacy)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(text["menu.remove"], string.Empty, () => Raise(SidebarAction.RemoveAccount, row.ProfileId), "Del"));
        }
        Open(menu, target);
    }

    private static MenuItem Item(string header, string glyph, Action action, string? gesture = null)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty };
        Ui.SetGlyph(item, glyph);
        item.Click += (_, _) => action();
        return item;
    }

    private static void Open(ContextMenu menu, object target)
    {
        menu.PlacementTarget = target as UIElement;
        menu.IsOpen = true;
    }

    private void RowsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        SidebarRow? row = RowsList.SelectedItem as SidebarRow;
        if (row is null) return;
        bool control = Keyboard.Modifiers == ModifierKeys.Control;
        // Context-menu key or Shift+F10: the row's menu (Start, Stop, Background, Show in position, Rename, Remove).
        if (e.Key == Key.Apps || (e.Key == Key.F10 || e.SystemKey == Key.F10) && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            var container = RowsList.ItemContainerGenerator.ContainerFromItem(row) as UIElement;
            if (row is SidebarGameRow gameRow) OpenGameMenu(gameRow, container ?? RowsList);
            else if (row is SidebarAccountRow accountRow) OpenAccountMenu(accountRow, container ?? RowsList);
            e.Handled = true;
            return;
        }
        switch (row, e.Key)
        {
            case (SidebarGameRow game, Key.Enter or Key.Space):
                Raise(SidebarAction.ToggleGame, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.Left) when game.IsExpanded:
                Raise(SidebarAction.ToggleGame, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.Right) when !game.IsExpanded:
                Raise(SidebarAction.ToggleGame, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.F2):
                Raise(SidebarAction.EditGame, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.Delete) when !game.IsBuiltIn:
                Raise(SidebarAction.RemoveGame, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.Up) when control:
                Raise(SidebarAction.MoveGameUp, game.GameId); e.Handled = true; break;
            case (SidebarGameRow game, Key.Down) when control:
                Raise(SidebarAction.MoveGameDown, game.GameId); e.Handled = true; break;
            case (SidebarAccountRow account, Key.Enter):
                Raise(account.CanStart ? SidebarAction.Start : account.CanRetry ? SidebarAction.Retry : SidebarAction.Select, account.ProfileId);
                e.Handled = true; break;
            case (SidebarAccountRow account, Key.F2):
                Raise(SidebarAction.RenameAccount, account.ProfileId); e.Handled = true; break;
            case (SidebarAccountRow account, Key.Delete) when !account.IsLegacy:
                Raise(SidebarAction.RemoveAccount, account.ProfileId); e.Handled = true; break;
            case (SidebarAccountRow account, Key.Up) when control:
                Raise(SidebarAction.MoveAccountUp, account.ProfileId); e.Handled = true; break;
            case (SidebarAccountRow account, Key.Down) when control:
                Raise(SidebarAction.MoveAccountDown, account.ProfileId); e.Handled = true; break;
        }
    }

    private void RowsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowsList.SelectedItem is SidebarAccountRow account && account.State is SidebarSessionState.Running or SidebarSessionState.Background)
            Raise(SidebarAction.Select, account.ProfileId);
    }

    private void RowsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Single click on a running account shows it; selecting a stopped account only highlights it.
        if (Mouse.LeftButton == MouseButtonState.Pressed && RowsList.SelectedItem is SidebarAccountRow account &&
            account.State is SidebarSessionState.Running or SidebarSessionState.Background)
        {
            Raise(SidebarAction.Select, account.ProfileId);
            return;
        }
        // A user selection (click or keyboard) of a game row, or of a stopped account, makes that game group active
        // for the numbered buttons. Programmatic selection (refreshes) changes nothing.
        bool user = Mouse.LeftButton == MouseButtonState.Pressed || RowsList.IsKeyboardFocusWithin;
        if (!user) return;
        if (RowsList.SelectedItem is SidebarGameRow game) Raise(SidebarAction.SelectGame, game.GameId);
        else if (RowsList.SelectedItem is SidebarAccountRow stopped) Raise(SidebarAction.SelectGame, stopped.GameId);
    }
}

// ---------------------------------------------------------------------- converters

public sealed class GameColorConverter : IValueConverter
{
    private static readonly Brush[] Colors =
    [
        Make(0xFF, 0x4A, 0x32), Make(0x67, 0xC9, 0xA5), Make(0x68, 0x9D, 0xDC), Make(0xAE, 0x84, 0xCE),
        Make(0xCD, 0x99, 0x5B), Make(0xE1, 0x69, 0x74), Make(0x5F, 0xB8, 0xC9), Make(0xB7, 0xC2, 0x5E)
    ];

    public static Brush For(int index) => Colors[LibraryRules.NormalizeColor(index)];
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => For(value is int index ? index : 0);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    internal static Brush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class AccentBrushConverter : IValueConverter
{
    internal static readonly Brush[] Accents =
        [GameColorConverter.Make(0x4C, 0xD3, 0xA4), GameColorConverter.Make(0x7E, 0xA8, 0xF5), GameColorConverter.Make(0xB4, 0x8C, 0xE0), GameColorConverter.Make(0xE0, 0xA4, 0x5C)];

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Accents[LibraryRules.NormalizeAccent(value is int index ? index : 0)];
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class GameSubtleColorConverter : IValueConverter
{
    private static readonly Brush[] Cache = Enumerable.Range(0, LibraryRules.ColorCount).Select(index =>
    {
        Color color = ((SolidColorBrush)GameColorConverter.For(index)).Color;
        var brush = new SolidColorBrush(Color.FromArgb(0x26, color.R, color.G, color.B));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Cache[LibraryRules.NormalizeColor(value is int index ? index : 0)];
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Session state colours: mint running, blue background, amber starting/stopping, rose failed, grey saved.</summary>
public sealed class SessionStateBrushConverter : IValueConverter
{
    internal static readonly Brush Stopped = GameColorConverter.Make(0x4B, 0x52, 0x61);
    internal static readonly Brush Busy = GameColorConverter.Make(0xE9, 0xB4, 0x4C);
    internal static readonly Brush Open = GameColorConverter.Make(0x4C, 0xD3, 0xA4);
    internal static readonly Brush Background = GameColorConverter.Make(0x7E, 0xA8, 0xF5);
    internal static readonly Brush Failed = GameColorConverter.Make(0xF2, 0x69, 0x7A);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        SidebarSessionState.Starting or SidebarSessionState.Stopping => Busy,
        SidebarSessionState.Running => Open,
        SidebarSessionState.Background => Background,
        SidebarSessionState.Failed => Failed,
        _ => Stopped
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class CapacitySegmentBrushConverter : IValueConverter
{
    private static readonly Brush Free = GameColorConverter.Make(0x25, 0x2B, 0x36);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is CapacitySegment segment
        ? segment.Kind switch
        {
            CapacitySegmentKind.Running => segment.IsOverLimit ? SessionStateBrushConverter.Busy : SessionStateBrushConverter.Open,
            CapacitySegmentKind.Starting or CapacitySegmentKind.Stopping => SessionStateBrushConverter.Busy,
            CapacitySegmentKind.Faulted => SessionStateBrushConverter.Failed,
            _ => Free
        }
        : Free;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ResourceStateBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ResourceDisplayState.Live => SessionStateBrushConverter.Open,
        ResourceDisplayState.Partial or ResourceDisplayState.Stale => SessionStateBrushConverter.Busy,
        ResourceDisplayState.Unavailable => SessionStateBrushConverter.Failed,
        _ => SessionStateBrushConverter.Stopped
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class PositiveToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int number && number > 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NonEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class SuffixConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && text.Length > 0 ? " · " + text : string.Empty;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
