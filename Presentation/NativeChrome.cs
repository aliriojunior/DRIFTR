using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PokeQuad.Presentation;

/// <summary>
/// Keeps the native Windows title bar (snap layouts, accessibility and DPI behaviour stay the system's) but asks
/// Windows to draw it in its dark variant so it matches DRIFTR's dark interface. On Windows versions without the
/// attribute the call fails harmlessly and the standard title bar is kept.
/// </summary>
public static class NativeChrome
{
    private const int DwmUseImmersiveDarkMode = 20;
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window window) ApplyDarkTitleBar(window);
        }));
    }

    public static bool ApplyDarkTitleBar(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        try
        {
            int enabled = 1;
            return DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref enabled, sizeof(int)) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
