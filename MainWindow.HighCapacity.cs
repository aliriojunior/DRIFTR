using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;

namespace PokeQuad;

/// <summary>Entitlement-controlled grids and session navigation over the shared workspace.</summary>
public partial class MainWindow
{
    private SessionGrid? _sessionGrid;
#if DRIFTR_EXPERIMENTAL_CAPACITY
    private Border? _experimentalBadge;
    private TextBlock? _experimentalBadgeText;
#endif
    private Border? _gridGroup;

    private void StartEntitlementValidation()
    {
        if (_licenseCoordinator is not { UsesOfficialLicenseEndpoint: true } coordinator) return;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        Closed += (_, _) => timer.Stop();
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                LicensingSession refreshed = await coordinator.RevalidateEntitlementAsync(_updateCheckCancellation.Token);
                if (!_shutdownStarted && refreshed != _licensingSession) ApplyLicensingSession(refreshed);
            }
            catch (OperationCanceledException) when (_shutdownStarted) { }
            catch (LicensingException exception)
            {
                bool denied = exception.Kind is LicensingErrorKind.SessionExpired or LicensingErrorKind.Authentication
                    or LicensingErrorKind.DeviceLimit or LicensingErrorKind.LicenseUnavailable;
                if (!_shutdownStarted && (denied || _maxSessions == LayoutSlots.MaxSlotCount) && _maxSessions > 1)
                {
                    // Keep games open while the official API is unavailable.
                    ApplyLicensingSession(_licensingSession with { License = _licensingSession.License with { Valid = false } });
                }
            }
            finally
            {
                if (!_shutdownStarted) timer.Start();
            }
        };
        timer.Start();
    }
    private readonly Dictionary<SessionGrid, Button> _sessionGridButtons = [];
    private Button? _sessionOverviewButton;
    private TextBlock? _sessionOverviewText;

    internal SessionGrid? CurrentSessionGrid => _sessionGrid;

    private bool CanShowGrid(SessionGrid grid) => (int)grid <= Math.Min(_maxSessions, _positionCount);

    private void GridStartPositionLimit(ref int? limit)
    {
        // In a grid a new start takes the first empty cell on screen, then runs in the background; it never switches
        // the layout to SOLO to reveal a position the grid does not show.
        if (_sessionGrid is SessionGrid grid && CanShowGrid(grid)) limit = (int)grid;
    }

    private void LeaveSessionGrid() => _sessionGrid = null;

    private void CaptureSessionGrid(ref ArrangementGrid? grid)
    {
        if (_sessionGrid is SessionGrid shown) grid = SessionGridLayout.ToArrangement(shown);
    }

    /// <summary>Re-applies a saved grid (schema 2) after its sessions were placed in positions 1 to its cell count.</summary>
    private void ApplyArrangementGrid(SessionArrangement arrangement, ref bool applied)
    {
        if (arrangement.Grid is not { } saved || SessionGridLayout.FromArrangement(saved) is not SessionGrid grid ||
            !CanShowGrid(grid)) return;
        _selectedAccount = Math.Clamp(arrangement.SelectedPosition, 1, (int)grid);
        ShowSessionGrid(grid);
        SelectAccount(_selectedAccount);
        UpdateHeaderButtons();
        QueueRefresh();
        applied = true;
    }

    private void ReapplySessionGrid(ref bool applied)
    {
        if (_sessionGrid is not SessionGrid grid || !CanShowGrid(grid)) return;
        ShowSessionGrid(grid);
        applied = true;
    }

    /// <summary>
    /// Shows the first N positions in an entitled grid. Pop-outs are docked first (grids are main-window only).
    /// Presentation only: the same browser controls move between cells; nothing starts, stops or reloads.
    /// </summary>
    internal bool ShowSessionGrid(SessionGrid grid)
    {
        if (!CanShowGrid(grid)) return false;
        foreach (int position in _detachedWindows.Keys.ToArray()) DockAccount(position, applyLayout: false);
        _popOutState.RestoreAll();
        _sessionGrid = grid;
        _layout = LayoutMode.Quad;
        ApplyPanelPlacements(SessionGridLayout.Placements(grid, _positionCount));
        SelectAccount(_shownAccounts.Contains(_selectedAccount) ? _selectedAccount : 1);
        UpdateHeaderButtons();
        return true;
    }

    private void InitializeCapacityChrome()
    {
        if (_sessionOverviewButton is not null || _positionCount <= LegacyPositionCount) return;
        // The planner starts a large workspace in bounded batches (see Experimental-Capacity-v2.md for the
        // measurements behind the value). Production keeps the Phase 4B default of one start at a time.
        _arrangementActivation.StartConcurrency = CapacityStartConcurrency;

#if DRIFTR_EXPERIMENTAL_CAPACITY
        if (_experimentalCapacity is not null)
        {
            _experimentalBadgeText = new TextBlock
            {
                FontSize = (double)FindResource("Type.Caption"),
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Brush.Warning")
            };
            _experimentalBadge = new Border
            {
                Style = (Style)FindResource("Pill"),
                Margin = new Thickness(8, 0, 0, 0),
                BorderBrush = (Brush)FindResource("Brush.Warning"),
                Background = (Brush)FindResource("Brush.WarningSubtle"),
                Child = _experimentalBadgeText
            };
            AutomationProperties.SetAutomationId(_experimentalBadge, "ExperimentalCapacityBadge");
            TopCenterGroup.Children.Add(_experimentalBadge);
        }
#endif

        var grids = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (SessionGrid grid in Enum.GetValues<SessionGrid>())
        {
            SessionGrid target = grid;
            var button = new Button
            {
                Style = (Style)FindResource("Button.Segment"),
                Content = ((int)grid).ToString(CultureInfo.InvariantCulture)
            };
            AutomationProperties.SetAutomationId(button, $"SessionGrid{(int)grid}");
            button.Click += (_, _) => ShowSessionGrid(target);
            grids.Children.Add(button);
            _sessionGridButtons[grid] = button;
        }
        var gridGroup = _gridGroup = new Border
        {
            Margin = new Thickness(8, 0, 0, 0),
            Background = (Brush)FindResource("Brush.Raised"),
            BorderBrush = (Brush)FindResource("Brush.Warning"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            Child = grids
        };
        AutomationProperties.SetAutomationId(gridGroup, "SessionGrids");

        _sessionOverviewText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        _sessionOverviewButton = new Button
        {
            Style = (Style)FindResource("Button.Ghost"),
            Margin = new Thickness(6, 0, 0, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Style = (Style)FindResource("Text.Icon"), FontSize = 12, Text = "", Margin = new Thickness(0, 0, 6, 0) },
                    _sessionOverviewText
                }
            }
        };
        AutomationProperties.SetAutomationId(_sessionOverviewButton, "CapacitySessionOverview");
        _sessionOverviewButton.Click += (_, _) => OpenSessionOverview();

        TopCenterGroup.Children.Add(gridGroup);
        TopCenterGroup.Children.Add(_sessionOverviewButton);
        AppTopBar.SizeChanged += (_, _) => FitCapacityChrome();
        TopLeftGroup.SizeChanged += (_, _) => FitCapacityChrome();
        TopRightGroup.SizeChanged += (_, _) => FitCapacityChrome();
        RefreshCapacityChrome();
    }

    /// <summary>Concurrent starts for a large workspace in the experimental build (measured; see the Phase 4D report).</summary>
    internal const int CapacityStartConcurrency = 4;

    private void RefreshCapacityChrome()
    {
        if (_sessionOverviewText is null) return;
        _gridGroup!.Visibility = _maxSessions > LegacyPositionCount ? Visibility.Visible : Visibility.Collapsed;
        SessionCounts counts = _sessionServices.Sessions.Counts();
        (int shown, int unshown) = CapacityShownCounts();
#if DRIFTR_EXPERIMENTAL_CAPACITY
        if (_experimentalBadgeText is not null)
        {
            _experimentalBadgeText.Text = CapacityText.Format("badge", counts.MaxSessions);
            _experimentalBadge!.ToolTip = CapacityText.Get("badge.tooltip");
        }
#endif
        string layout = _sessionGrid is SessionGrid grid ? GridName(grid) : _layout.ToString().ToUpperInvariant();
        _overviewTexts =
        [
            CapacityText.Format("overview", counts.Active, counts.MaxSessions, shown, unshown, counts.Failed, layout),
            CapacityText.Format("overview.short", counts.Active, counts.MaxSessions, shown),
            CapacityText.Format("overview.count", counts.Active, counts.MaxSessions),
            ""
        ];
        string help = CapacityText.Format("overview.help", counts.Running, counts.Starting, shown, unshown,
            counts.Failed, Math.Max(0, counts.MaxSessions - counts.Active), layout);
        _sessionOverviewButton!.ToolTip = help;
        AutomationProperties.SetName(_sessionOverviewButton, help);
        foreach ((SessionGrid option, Button button) in _sessionGridButtons)
        {
            button.Visibility = CanShowGrid(option) ? Visibility.Visible : Visibility.Collapsed;
            bool active = _sessionGrid == option;
            Ui.SetIsActive(button, active);
            string name = CapacityText.Format("grid.tooltip", GridName(option));
            button.ToolTip = name;
            AutomationProperties.SetName(button, name);
        }
        if (_sessionGrid is not null) Ui.SetIsActive(QuadButton, false);
        FitCapacityChrome();
    }

    private string[] _overviewTexts = ["", "", "", ""];

    /// <summary>
    /// Narrow windows (for example 1280 DIP wide, a 1080p display at 150 %): the overview label shortens step by step
    /// (full, running and visible, count, icon only) until the top bar fits. The full text stays in the tooltip and
    /// accessible name; nothing else in the top bar changes.
    /// </summary>
    private void FitCapacityChrome()
    {
        if (_sessionOverviewText is null) return;
        Thickness bar = ((FrameworkElement)TopCenterGroup.Parent).Margin;
        double available = AppTopBar.ActualWidth - bar.Left - bar.Right - TopLeftGroup.ActualWidth - TopRightGroup.ActualWidth;
        for (int detail = 0; detail < _overviewTexts.Length; detail++)
        {
            _sessionOverviewText.Text = _overviewTexts[detail];
            _sessionOverviewText.Visibility = _overviewTexts[detail].Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (available <= 0) return; // not laid out yet: keep the full text until the first SizeChanged
            // A text change only invalidates the text block; invalidate its ancestors so Measure is not a cached size.
            for (DependencyObject? node = _sessionOverviewText; node is UIElement element; node = VisualTreeHelper.GetParent(node))
            {
                element.InvalidateMeasure();
                if (ReferenceEquals(node, TopCenterGroup)) break;
            }
            TopCenterGroup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (TopCenterGroup.DesiredSize.Width <= available) return;
        }
    }

    /// <summary>
    /// Running or faulted sessions that are Visible and the rest (no position, or a position the current layout
    /// hides). Read from each session's presence, which <c>UpdateSessionPresence</c> keeps in step with the layout;
    /// it is not a second session state.
    /// </summary>
    internal (int Shown, int Unshown) CapacityShownCounts()
    {
        SessionHandle[] live = LiveSessions();
        int shown = live.Count(IsShown);
        return (shown, live.Length - shown);
    }

    private SessionHandle[] LiveSessions() => _sessionServices.Sessions.ActiveSessions
        .Where(handle => handle.State is SessionState.Running or SessionState.Faulted).ToArray();

    private static bool IsShown(SessionHandle handle) => handle.Presence == SessionPresence.Visible;

    /// <summary>Empty on-screen cells of the current layout, in reading order.</summary>
    private int[] EmptyShownPositions() => _shownAccounts.Order()
        .Where(position => position <= _positionCount && CanUsePosition(position) && _workspace.ProfileAt(position) is null)
        .ToArray();

    /// <summary>
    /// Explicit owner action: shows running sessions that are not on screen in the empty cells of the current layout
    /// (sessions without a position first). Each move is the ordinary show-in-position move: nothing starts, stops
    /// or reloads. Returns how many sessions were shown.
    /// </summary>
    internal int FillEmptyCellsWithBackgroundSessions()
    {
        int[] empty = EmptyShownPositions();
        string[] candidates = LiveSessions().Where(handle => handle.State == SessionState.Running && !IsShown(handle))
            .OrderBy(handle => _workspace.PositionOf(handle.Profile.Id) ?? 0)
            .Select(handle => handle.Profile.Id).ToArray();
        int moved = 0;
        foreach ((int position, string id) in empty.Zip(candidates))
            if (_workspace.Show(id, position).Succeeded) moved++;
        if (moved > 0)
        {
            ShowCurrentLayoutAfterReplacement();
            QueueRefresh();
        }
        return moved;
    }

    private static string GridName(SessionGrid grid)
    {
        (int columns, int rows) = SessionGridLayout.Shape(grid);
        return $"{grid.ToString().ToUpperInvariant()} {columns} × {rows}";
    }

    /// <summary>
    /// Running, visible, background and failed sessions in one menu. Choosing a background or hidden session shows
    /// it in the selected position (the session there moves to the background); nothing starts or stops.
    /// </summary>
    private void OpenSessionOverview()
    {
        if (_sessionOverviewButton is null) return;
        ContextMenu menu = BuildSessionOverviewMenu();
        menu.PlacementTarget = _sessionOverviewButton;
        Ui.AlignBelowRight(menu);
        menu.IsOpen = true;
    }

    internal ContextMenu BuildSessionOverviewMenu()
    {
        SessionManager sessions = _sessionServices.Sessions;
        var menu = new ContextMenu();
        AutomationProperties.SetAutomationId(menu, "CapacitySessionOverviewMenu");
        SessionHandle[] active = sessions.ActiveSessions.ToArray();
        void Heading(string key, int count) =>
            menu.Items.Add(new MenuItem { Header = CapacityText.Format(key, count), Style = (Style)FindResource("MenuItem.Heading") });

        // The session manager's presence: Visible on screen, Background otherwise (including hidden positions).
        SessionHandle[] live = LiveSessions();
        SessionHandle[] visible = live.Where(IsShown).ToArray();
        SessionHandle[] background = live.Where(handle => !IsShown(handle)).ToArray();
        SessionHandle[] transitioning = active.Where(handle => handle.State is SessionState.Starting or SessionState.Stopping).ToArray();
        string[] failed = _library.Profiles.Select(profile => profile.Id)
            .Where(id => sessions.GetStatus(id) == ProfileSessionStatus.Failed).ToArray();

        // Discoverable route to every position: the same list as Ctrl+G.
        var goTo = new MenuItem { Header = CapacityText.Get("goto.menu"), Name = "OverviewGoTo", InputGestureText = "Ctrl+G" };
        AutomationProperties.SetAutomationId(goTo, "OverviewGoTo");
        foreach (MenuItem item in GoToPositionItems()) goTo.Items.Add(item);
        menu.Items.Add(goTo);
        menu.Items.Add(new Separator());
        Heading("overview.visible", visible.Length);
        foreach (SessionHandle handle in visible.OrderBy(handle => _workspace.PositionOf(handle.Profile.Id) ?? int.MaxValue))
        {
            string id = handle.Profile.Id;
            int position = _workspace.PositionOf(id) ?? 0;
            menu.Items.Add(OverviewItem(CapacityText.Format("overview.at", DisplayNameOf(id), GameNameOf(id), position),
                "Overview_" + id.Replace('-', '_'), () => SelectAccount(position)));
        }
        Heading("overview.background", background.Length);
        foreach (SessionHandle handle in background)
        {
            string id = handle.Profile.Id;
            menu.Items.Add(OverviewItem(CapacityText.Format("overview.show", DisplayNameOf(id), GameNameOf(id), _selectedAccount),
                "Overview_" + id.Replace('-', '_'), () => { ShowProfileInPosition(id, _selectedAccount); QueueRefresh(); }));
        }
        int fill = Math.Min(EmptyShownPositions().Length, background.Count(handle => handle.State == SessionState.Running));
        if (fill > 0)
            menu.Items.Add(OverviewItem(CapacityText.Format("overview.fill", fill), "OverviewFill",
                () => FillEmptyCellsWithBackgroundSessions()));
        if (transitioning.Length > 0)
        {
            Heading("overview.transitioning", transitioning.Length);
            foreach (SessionHandle handle in transitioning)
                menu.Items.Add(new MenuItem { Header = $"{DisplayNameOf(handle.Profile.Id)} · {GameNameOf(handle.Profile.Id)}", IsEnabled = false });
        }
        if (failed.Length > 0)
        {
            Heading("overview.failed", failed.Length);
            foreach (string id in failed)
                menu.Items.Add(OverviewItem(CapacityText.Format("overview.retry", DisplayNameOf(id), GameNameOf(id)),
                    "OverviewRetry_" + id.Replace('-', '_'), () => _ = RetryProfileAsync(id)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = CapacityText.Format("overview.capacity", sessions.ActiveCount, sessions.MaxSessions),
            IsEnabled = false
        });
        return menu;
    }

    // ------------------------------------------------------------------ go to position (Ctrl+G)

    private ContextMenu? _goToPositionMenu;

    /// <summary>
    /// Ctrl+G opens "Go to position": every cell of the current layout, with the account in it. Ctrl+1-4 keep their
    /// production meaning (SOLO at that position); positions 5-16 are reached here, by arrow keys or the digits 1-9.
    /// Ctrl+G is not used by DRIFTR, and like Ctrl+S, Ctrl+D or Ctrl+T it takes precedence over the page.
    /// </summary>
    private void HandleCapacityShortcut(Key key, ModifierKeys modifiers, ref bool handled)
    {
        if (_sessionOverviewButton is null || modifiers != ModifierKeys.Control || key != Key.G) return;
        OpenGoToPosition();
        handled = true;
    }

    private void OpenGoToPosition()
    {
        if (_sessionOverviewButton is null) return;
        ContextMenu menu = BuildGoToPositionMenu();
        menu.PlacementTarget = _sessionOverviewButton;
        Ui.AlignBelowRight(menu);
        // Keyboard users land on the selected cell; arrows move between cells, Enter selects, Esc closes.
        menu.Opened += (_, _) => menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.IsChecked)?.Focus();
        _goToPositionMenu = menu;
        menu.IsOpen = true;
    }

    internal ContextMenu BuildGoToPositionMenu()
    {
        var menu = new ContextMenu();
        AutomationProperties.SetAutomationId(menu, "GoToPositionMenu");
        menu.Items.Add(new MenuItem { Header = CapacityText.Get("goto.heading"), Style = (Style)FindResource("MenuItem.Heading") });
        foreach (MenuItem item in GoToPositionItems()) menu.Items.Add(item);
        return menu;
    }

    private IEnumerable<MenuItem> GoToPositionItems()
    {
        foreach (int position in _shownAccounts.Where(CanUsePosition).Order())
        {
            string? id = _workspace.ProfileAt(position);
            // Digits 1-9 are access keys; names are escaped so an underscore in a name is shown, not used as a key.
            string header = (position <= 9 ? "_" : "") + (id is null
                ? CapacityText.Format("goto.empty", position)
                : CapacityText.Format("goto.item", position, Escape(DisplayNameOf(id)), Escape(GameNameOf(id))));
            MenuItem item = OverviewItem(header, $"GoToPosition{position}", () => SelectAccount(position));
            item.IsChecked = position == _selectedAccount;
            yield return item;
        }
        static string Escape(string text) => text.Replace("_", "__", StringComparison.Ordinal);
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    internal bool HandleShortcutForProbe(Key key, ModifierKeys modifiers) => HandleShortcut(key, modifiers);
    internal bool GoToPositionMenuOpenForProbe => _goToPositionMenu?.IsOpen == true;
    internal void CloseGoToPositionMenuForProbe() { if (_goToPositionMenu is not null) _goToPositionMenu.IsOpen = false; }
    internal int SelectedPositionForProbe => _selectedAccount;

#endif

    private MenuItem OverviewItem(string header, string name, Action action)
    {
        var item = new MenuItem { Header = header, Name = name };
        AutomationProperties.SetAutomationId(item, name);
        item.Click += (_, _) => action();
        return item;
    }

    private string GameNameOf(string profileId) =>
        _library.FindProfile(profileId) is { } profile ? _library.FindGame(profile.GameId)?.DisplayName ?? "" : "";
}

internal static class CapacityText
{
    private static readonly Dictionary<string, (string English, string Portuguese)> Texts = new(StringComparer.Ordinal)
    {
#if DRIFTR_EXPERIMENTAL_CAPACITY
        ["badge"] = ("EXPERIMENTAL · {0}", "EXPERIMENTAL · {0}"),
        ["badge.tooltip"] = ("Development-only experimental capacity with synthetic accounts. Not a DRIFTR plan.",
            "Capacidade experimental somente para desenvolvimento, com contas sintéticas. Não é um plano do DRIFTR."),
#endif
        ["grid.tooltip"] = ("{0} layout", "Layout {0}"),
        ["overview"] = ("{0}/{1} running · {2} visible · {3} background · {4} failed · {5}",
            "{0}/{1} em execução · {2} visíveis · {3} em segundo plano · {4} com falha · {5}"),
        ["overview.short"] = ("{0}/{1} running · {2} visible", "{0}/{1} em execução · {2} visíveis"),
        ["overview.count"] = ("{0}/{1}", "{0}/{1}"),
        ["overview.help"] = ("Session overview. {0} running, {1} starting, {2} visible, {3} in the background, {4} failed, {5} free. Layout {6}. Ctrl+G: go to position.",
            "Visão geral das sessões. {0} em execução, {1} iniciando, {2} visíveis, {3} em segundo plano, {4} com falha, {5} livres. Layout {6}. Ctrl+G: ir para a posição."),
        ["overview.visible"] = ("Visible ({0})", "Visíveis ({0})"),
        ["overview.background"] = ("Background ({0})", "Segundo plano ({0})"),
        ["overview.transitioning"] = ("Starting or stopping ({0})", "Iniciando ou parando ({0})"),
        ["overview.failed"] = ("Failed ({0})", "Com falha ({0})"),
        ["overview.at"] = ("{0} · {1} — position {2}", "{0} · {1} — posição {2}"),
        ["overview.show"] = ("{0} · {1} — show in position {2}", "{0} · {1} — mostrar na posição {2}"),
        ["overview.fill"] = ("Show {0} background sessions in the empty cells", "Mostrar {0} sessões em segundo plano nas células vazias"),
        ["overview.retry"] = ("{0} · {1} — retry", "{0} · {1} — tentar novamente"),
        ["goto.menu"] = ("Go to position", "Ir para a posição"),
        ["goto.heading"] = ("Go to position (Ctrl+G)", "Ir para a posição (Ctrl+G)"),
        ["goto.item"] = ("{0} · {1} · {2}", "{0} · {1} · {2}"),
        ["goto.empty"] = ("{0} · empty", "{0} · vazia"),
        ["overview.capacity"] = ("{0} of {1} sessions in use", "{0} de {1} sessões em uso"),
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
        // Phase 5E.2 experimental actual lane (Resource Manager › Optimization). Never present in a production build.
#if DRIFTR_OWNER_PREVIEW
        ["actual.title"] = ("Private preview · confirmed WebView2 memory targets", "Prévia privada · níveis de memória confirmados do WebView2"),
#else
        ["actual.title"] = ("EXPERIMENTAL · actual WebView2 memory targets · isolated synthetic fixture only",
            "EXPERIMENTAL · níveis reais de memória do WebView2 · somente no ambiente sintético isolado"),
#endif
        ["actual.status"] = ("{0} · {1} · Low confirmed {2} · Normal confirmed {3} · refused {4} · failed {5} · {6}",
            "{0} · {1} · Low confirmado {2} · Normal confirmado {3} · recusados {4} · falhas {5} · {6}"),
        ["actual.mode.Performance"] = ("Performance", "Desempenho"),
        ["actual.mode.Balanced"] = ("Balanced", "Equilibrado"),
        ["actual.mode.Conservative"] = ("Conservative", "Conservador"),
        ["actual.armed"] = ("adapter armed", "adaptador ativo"),
        ["actual.disarmed"] = ("disabled (Normal only)", "desativado (somente Normal)"),
        ["actual.ok"] = ("no lockout", "sem bloqueio"),
        ["actual.locked"] = ("automatic lockout engaged", "bloqueio automático ativado"),
        ["actual.unsupported"] = ("API unsupported by this runtime", "API não suportada por este runtime"),
        ["actual.session"] = ("Session {0}", "Sessão {0}"),
        ["actual.target.Normal"] = ("Normal", "Normal"),
        ["actual.target.Low"] = ("Low", "Low"),
        ["actual.target.unknown"] = ("unknown", "desconhecido"),
        ["actual.none"] = ("—", "—"),
        ["actual.default"] = ("runtime default", "padrão do runtime"),
        ["actual.unresolved"] = ("UNRESOLVED (not confirmed)", "NÃO RESOLVIDO (não confirmado)"),
        ["actual.latency"] = ("{0:0.###} ms to confirmation", "{0:0.###} ms até a confirmação"),
        ["actual.transition"] = ("{0} · session {1} → {2} · {3} · {4} · {5:0.###} ms", "{0} · sessão {1} → {2} · {3} · {4} · {5:0.###} ms"),
        ["actual.header"] = ("Requested · pending · confirmed by readback · reason", "Solicitado · pendente · confirmado por leitura · motivo"),
#endif
    };

    public static IReadOnlyCollection<string> Keys => Texts.Keys;

    public static string Get(string key, UiLanguage? language = null)
    {
        (string english, string portuguese) = Texts[key];
        return (language ?? UiText.Instance.Language) == UiLanguage.Portuguese ? portuguese : english;
    }

    public static string Format(string key, params object[] values)
    {
        CultureInfo culture = UiText.Instance.Language == UiLanguage.Portuguese ? CultureInfo.GetCultureInfo("pt-BR") : CultureInfo.InvariantCulture;
        return string.Format(culture, Get(key), values);
    }
}
