using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PokeQuad.Library;
using PokeQuad.Sessions;

namespace PokeQuad.Presentation;

/// <summary>
/// One cell of the session capacity bar. Running browsers, browsers that are starting or stopping, crashed browsers
/// that still hold their slot, and free slots are drawn differently, so "4 of 4 in use" never hides that one of the
/// four browsers is not actually running. Cells beyond the plan limit (after a downgrade) are flagged.
/// </summary>
public enum CapacitySegmentKind
{
    Running,
    Starting,
    Stopping,
    Faulted,
    Free
}

public sealed record CapacitySegment(CapacitySegmentKind Kind, bool IsOverLimit);

public static class CapacityPresentation
{
    public static IReadOnlyList<CapacitySegment> Segments(SessionCounts? counts, int active, int limit)
    {
        var kinds = new List<CapacitySegmentKind>();
        if (counts is null)
        {
            kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Running, Math.Max(0, active)));
        }
        else
        {
            kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Running, counts.Running));
            kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Starting, counts.Starting));
            kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Stopping, counts.Stopping));
            kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Faulted, counts.Faulted));
        }
        kinds.AddRange(Enumerable.Repeat(CapacitySegmentKind.Free, Math.Max(0, limit - kinds.Count)));
        return kinds.Select((kind, index) => new CapacitySegment(kind, index >= limit)).ToArray();
    }

    /// <summary>"3 browsers running · 1 stopped unexpectedly (slot held until repaired)", in the given language.</summary>
    public static string Describe(SessionCounts? counts, UiLanguage language)
    {
        if (counts is null) return string.Empty;
        CultureInfo culture = language == UiLanguage.Portuguese ? CultureInfo.GetCultureInfo("pt-BR") : CultureInfo.InvariantCulture;
        string T(string key) => UiText.Get(key, language);
        string F(string key, int value) => string.Format(culture, T(key), value);
        var parts = new List<string>();
        if (counts.Active == 0) parts.Add(T("capacity.none"));
        if (counts.Running > 0) parts.Add(counts.Running == 1 ? T("capacity.running.one") : F("capacity.running", counts.Running));
        if (counts.Starting > 0) parts.Add(F("capacity.starting", counts.Starting));
        if (counts.Stopping > 0) parts.Add(F("capacity.stopping", counts.Stopping));
        if (counts.Faulted > 0) parts.Add(F("capacity.faulted", counts.Faulted));
        if (counts.Failed > 0) parts.Add(F("capacity.failed", counts.Failed));
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// How a game is recognised without any network request: a deterministic two-letter monogram on the game's
/// library colour. No favicon is fetched and no external image service is used.
/// </summary>
public static class GameIdentity
{
    public static string Initials(string? name)
    {
        string[] words = (name ?? string.Empty)
            .Split([' ', '-', '_', '.', '·', ':', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => FirstLetterOrDigit(word))
            .Where(letter => letter.Length > 0)
            .ToArray();
        if (words.Length == 0) return "?";
        string initials = words.Length == 1 ? words[0] : words[0] + words[1];
        return initials.ToUpper(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether a future custom game icon may be read: an absolute local path (drive letter, not a network share or
    /// device path) to a .png or .ico file. URLs, relative paths, UNC paths and other file types are refused, so an
    /// icon can never cause a network request or favicon fetch.
    /// </summary>
    public static bool IsAllowedLocalIcon(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260) return false;
        // "\\server\share", "\\?\…" and "//server" are network or device paths.
        if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal)) return false;
        if (path.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0) return false;
        if (!System.IO.Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':') return false;
        if (path.Split('\\', '/').Any(part => part == "..")) return false;
        string extension = System.IO.Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
    }

    // The first letter or digit as a whole text element, so accented letters and surrogate pairs stay intact.
    private static string FirstLetterOrDigit(string word)
    {
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(word);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            if (char.IsLetterOrDigit(element, 0)) return element;
        }
        return string.Empty;
    }
}

/// <summary>Attached properties used by the DRIFTR styles.</summary>
public static class Ui
{
    /// <summary>Opens a menu below its target with the right edges aligned, so menus at the window's right edge stay inside it.</summary>
    public static void AlignBelowRight(ContextMenu menu)
    {
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            [new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height + 4), PopupPrimaryAxis.Horizontal)];
    }

    /// <summary>Marks a toolbar or segmented button as the active choice (current layout, selected position).</summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached(
        "IsActive", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static bool GetIsActive(DependencyObject element) => (bool)element.GetValue(IsActiveProperty);
    public static void SetIsActive(DependencyObject element, bool value) => element.SetValue(IsActiveProperty, value);

    /// <summary>Icon glyph (Segoe Fluent Icons / MDL2 code point) shown by icon buttons and menu items.</summary>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(string.Empty));

    public static string GetGlyph(DependencyObject element) => (string)element.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject element, string value) => element.SetValue(GlyphProperty, value);
}

/// <summary>Segoe Fluent Icons / Segoe MDL2 Assets code points used by DRIFTR (present in both fonts).</summary>
public static class Glyphs
{
    public const string Menu = "";
    public const string Back = "";
    public const string Forward = "";
    public const string Refresh = "";
    public const string Home = "";
    public const string PopOut = "";
    public const string FullScreen = "";
    public const string More = "";
    public const string Settings = "";
    public const string Contact = "";
    public const string Add = "";
    public const string Play = "";
    public const string Stop = "";
    public const string Repair = "";
    public const string Edit = "";
    public const string ZoomIn = "";
    public const string ZoomOut = "";
    public const string Diagnostic = "";
    public const string ChevronDown = "";
    public const string ChevronRight = "";
    public const string ChevronLeft = "";
    public const string Warning = "";
    public const string Error = "";
    public const string Info = "";
    public const string Lock = "";
    public const string Sync = "";
    public const string Star = "";
}

/// <summary>Where a top-level capability lives after the redesign. Used by tests to prove nothing was lost.</summary>
public enum CommandLocation
{
    TopBar,
    AccountMenu,
    PanelToolbar,
    PanelOverflow,
    Sidebar,
    Settings,
    EmptyPosition,
    Keyboard
}

public sealed record UiCommand(string Id, string LabelKey, CommandLocation Location, string? Shortcut = null, bool DiagnosticsOnly = false);

/// <summary>
/// Every DRIFTR 1.x top-bar and panel capability and where the redesigned interface offers it. Each entry has a
/// visible place, a localised label and, where 1.x had one, the same keyboard shortcut.
/// </summary>
public static class CommandCatalog
{
    public static IReadOnlyList<UiCommand> All { get; } =
    [
        new("position.1", "top.positions", CommandLocation.TopBar, "Ctrl+1"),
        new("position.2", "top.positions", CommandLocation.TopBar, "Ctrl+2"),
        new("position.3", "top.positions", CommandLocation.TopBar, "Ctrl+3"),
        new("position.4", "top.positions", CommandLocation.TopBar, "Ctrl+4"),
        new("layout.solo", "layout.solo", CommandLocation.TopBar, "Ctrl+S"),
        new("layout.duo", "layout.duo", CommandLocation.TopBar, "Ctrl+D"),
        new("layout.duoOrientation", "layout.duo.horizontal", CommandLocation.TopBar),
        new("layout.three", "layout.three", CommandLocation.TopBar),
        new("layout.quad", "layout.quad", CommandLocation.TopBar, "Ctrl+Q"),
        new("view.toolbars", "top.toolbars.on", CommandLocation.TopBar, "Ctrl+T"),
        new("view.sidebar", "top.sidebar", CommandLocation.TopBar, "Ctrl+B"),
        new("view.fullscreen", "panel.maximize", CommandLocation.Keyboard, "F11"),
        new("view.restoreAll", "top.restoreAll", CommandLocation.TopBar),
        new("view.resetLayout", "account.resetLayout", CommandLocation.AccountMenu),
        new("app.resources", "top.resources", CommandLocation.TopBar),
        new("app.settings", "top.settings", CommandLocation.TopBar, "Ctrl+,"),
        new("app.upgrade", "top.upgrade", CommandLocation.TopBar),
        new("app.updates", "account.updates", CommandLocation.AccountMenu),
        new("account.signOut", "account.signOut", CommandLocation.AccountMenu),
        new("account.signOutAll", "account.signOutAll", CommandLocation.AccountMenu),
        new("account.device", "account.device", CommandLocation.AccountMenu),
        new("diag.restartSession", "top.restart", CommandLocation.TopBar, DiagnosticsOnly: true),
        new("panel.back", "panel.back", CommandLocation.PanelToolbar),
        new("panel.forward", "panel.forward", CommandLocation.PanelToolbar),
        new("panel.reload", "panel.reload", CommandLocation.PanelToolbar, "F5"),
        new("panel.home", "panel.home", CommandLocation.PanelToolbar),
        new("panel.popout", "panel.popout", CommandLocation.PanelToolbar),
        new("panel.maximize", "panel.maximize", CommandLocation.PanelToolbar),
        new("panel.zoomIn", "panel.zoomIn", CommandLocation.PanelOverflow, "Ctrl++"),
        new("panel.zoomOut", "panel.zoomOut", CommandLocation.PanelOverflow, "Ctrl+-"),
        new("panel.zoomReset", "panel.zoomReset", CommandLocation.PanelOverflow, "Ctrl+0"),
        new("panel.rename", "panel.rename", CommandLocation.PanelOverflow),
        new("panel.accent", "panel.accent", CommandLocation.PanelOverflow),
        new("panel.repair", "panel.repair", CommandLocation.PanelOverflow),
        new("sidebar.start", "sidebar.start", CommandLocation.Sidebar),
        new("sidebar.stop", "sidebar.stop", CommandLocation.Sidebar),
        new("sidebar.retry", "sidebar.retry", CommandLocation.Sidebar),
        new("sidebar.addGame", "sidebar.addGame", CommandLocation.Sidebar),
        new("sidebar.addAccount", "sidebar.addAccount", CommandLocation.Sidebar),
        new("empty.choose", "empty.choose", CommandLocation.EmptyPosition)
    ];
}

/// <summary>Localised texts for sidebar rows, from the session state the Phase 3 model computes.</summary>
public static class StatePresentation
{
    public static string Short(SidebarSessionState state) => UiText.Instance[$"state.{state}"];

    public static string Explanation(SidebarSessionState state, bool faulted) =>
        UiText.Instance[faulted ? "explain.Faulted" : state == SidebarSessionState.Stopped ? "explain.Stopped" : $"explain.{state}"];

    public static string Line(SidebarSessionState state, bool faulted, string placement)
    {
        string status = faulted ? UiText.Instance["state.Faulted.detail"] : Short(state);
        return string.IsNullOrEmpty(placement) ? status : $"{status} · {placement}";
    }

    public static string Blocked(SessionStartDecision decision, int limit) => decision switch
    {
        SessionStartDecision.Started => string.Empty,
        SessionStartDecision.LimitReached => UiText.Instance.Format("blocked.limit", limit),
        SessionStartDecision.ProfileNotEntitled => UiText.Instance["blocked.pro"],
        SessionStartDecision.ShuttingDown => UiText.Instance["blocked.closing"],
        _ => UiText.Instance["blocked.other"]
    };
}
