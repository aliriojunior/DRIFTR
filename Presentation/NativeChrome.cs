using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PokeQuad.Presentation;

/// <summary>
/// Keeps the native Windows title bar (snap layouts, accessibility and DPI behaviour stay the system's) but asks
/// Windows to draw it in its dark variant so it matches DRIFTR's dark interface. On Windows versions without the
/// attribute the call fails harmlessly and the standard title bar is kept.
/// <para>
/// 2.2.1: the attribute is best set before a window is first shown (<see cref="Attach"/>, on SourceInitialized).
/// Set later (the class-wide Loaded fallback), Windows does not always repaint the caption of a window that is
/// already active, which is how a modal window such as sign-in could keep a white title bar; the fallback now
/// asks Windows to redraw the frame. Windows 10 builds before 20H1 use the older attribute number.
/// </para>
/// </summary>
public static class NativeChrome
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmBorderColor = 34;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;

    private static bool _registered;

    /// <summary>Set when the dark title bar has been applied to a window (so the Loaded fallback does it once).</summary>
    private static readonly DependencyProperty AppliedProperty = DependencyProperty.RegisterAttached(
        "Applied", typeof(bool), typeof(NativeChrome), new PropertyMetadata(false));

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window window && !IsApplied(window) && ApplyDarkTitleBar(window))
                RedrawFrame(window);
        }));
    }

    public static bool IsApplied(Window window) => (bool)window.GetValue(AppliedProperty);

    /// <summary>
    /// Applies the dark title bar, and on Windows 11 the given caption, caption text and border colours, before the
    /// window is first drawn. Call from a window's constructor.
    /// </summary>
    public static void Attach(Window window, Color? caption = null, Color? text = null, Color? border = null)
    {
        window.SourceInitialized += (_, _) =>
        {
            ApplyDarkTitleBar(window);
            if (caption is not null || text is not null || border is not null) ApplyCaptionColors(window, caption, text, border);
        };
    }

    public static bool ApplyDarkTitleBar(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        try
        {
            int enabled = 1;
            bool applied = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref enabled, sizeof(int)) == 0 ||
                           DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int)) == 0;
            if (applied) window.SetValue(AppliedProperty, true);
            return applied;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Windows 11 (22000+) only; earlier versions reject the attributes and keep the dark caption.</summary>
    public static bool ApplyCaptionColors(Window window, Color? caption, Color? text, Color? border)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        try
        {
            bool ok = true;
            if (caption is Color c) ok &= SetColor(handle, DwmCaptionColor, c);
            if (text is Color t) ok &= SetColor(handle, DwmTextColor, t);
            if (border is Color b) ok &= SetColor(handle, DwmBorderColor, b);
            return ok;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>COLORREF is 0x00BBGGRR.</summary>
    internal static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    private static bool SetColor(IntPtr handle, int attribute, Color color)
    {
        int value = ToColorRef(color);
        return DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)) == 0;
    }

    private static void RedrawFrame(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        const uint NoSize = 0x0001, NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010, FrameChanged = 0x0020;
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, NoSize | NoMove | NoZOrder | NoActivate | FrameChanged);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
