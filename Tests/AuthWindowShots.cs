using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PokeQuad;
using PokeQuad.Presentation;

/// <summary>
/// Real WPF renderings of the sign-in window (2.2.1 sign-in field fix): the actual <see cref="AuthWindow"/> with the
/// app theme and an offline licensing coordinator (no network, no account), its client area rendered by WPF itself
/// (<see cref="RenderTargetBitmap"/>) at a given display scale. The window's DPI is set to 100–200 %, so layout,
/// rounding and text come from WPF's own per-DPI pipeline. Field values are synthetic. The native title bar is not
/// part of a WPF rendering; see <see cref="Demo"/>.
/// </summary>
internal static class AuthWindowShots
{
    internal const string SampleEmail = "player.one@example.com";
    internal const string SamplePassword = "synthetic-pass-123";

    internal static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Shoot(directory, written); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        foreach (string file in written) Console.WriteLine("WROTE " + file);
        if (failure is not null) { Console.Error.WriteLine(failure); return 1; }
        return 0;
    }

    private static void Shoot(string directory, List<string> written)
    {
        AuthWindowTests.EnsureApplication();
        bool localized = UiText.Has("auth.signIn.title");
        UiLanguage[] languages = localized ? [UiLanguage.English, UiLanguage.Portuguese] : [UiLanguage.English];
        string root = Path.Combine(Path.GetTempPath(), "DRIFTR-auth-shots-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (UiLanguage language in languages)
            {
                string lang = language == UiLanguage.Portuguese ? "pt" : "en";
                foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
                {
                    int percent = (int)Math.Round(scale * 100);
                    written.Add(Offscreen(directory, $"client-{lang}-{percent}-signin-empty", root, language, scale, w => { }));
                    written.Add(Offscreen(directory, $"client-{lang}-{percent}-signin-filled", root, language, scale, Fill));
                    written.Add(Offscreen(directory, $"client-{lang}-{percent}-register-filled", root, language, scale, w => { Register(w); Fill(w); }));
                }
                written.Add(Offscreen(directory, $"client-{lang}-100-signin-error", root, language, 1.0, w =>
                {
                    Fill(w);
                    w.ErrorLabel.Text = language == UiLanguage.Portuguese
                        ? "E-mail ou senha incorretos. Verifique e tente novamente."
                        : "Incorrect email or password. Check them and try again.";
                }));
            }
        }
        finally
        {
            UiText.Instance.Language = UiLanguage.English;
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The real window in the given language. 2.2.1 reads the language from a settings store (a disposable one here);
    /// 2.2.0 has no store and English-only text, so the same harness also photographs the old window.
    /// </summary>
    internal static AuthWindow Create(string root, UiLanguage language)
    {
        var coordinator = AuthWindowTests.OfflineCoordinator(root);
        var withStore = typeof(AuthWindow).GetConstructor([typeof(PokeQuad.Services.LicenseCoordinator), typeof(string), typeof(UiSettingsStore)]);
        if (withStore is null)
        {
            UiText.Instance.Language = language;
            return new AuthWindow(coordinator);
        }
        var store = new UiSettingsStore(Path.Combine(root, "ui-" + Guid.NewGuid().ToString("N")));
        store.Save(UiSettings.Default with { Language = language });
        return (AuthWindow)withStore.Invoke([coordinator, null, store]);
    }

    internal static void Fill(AuthWindow window)
    {
        window.EmailBox.Text = SampleEmail;
        window.PasswordBox.Password = SamplePassword;
        window.ConfirmPasswordBox.Password = SamplePassword;
    }

    internal static void Register(AuthWindow window) =>
        window.SwitchModeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, window.SwitchModeButton));

    internal static void Settle()
    {
        for (int i = 0; i < 3; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static string Offscreen(string directory, string name, string root, UiLanguage language, double scale, Action<AuthWindow> prepare)
    {
        var window = Create(root, language);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        if (scale != 1.0) VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
        prepare(window);
        window.UpdateLayout();
        Settle();
        // The window's template root is the whole client area (everything below the native title bar).
        var client = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        int w = (int)Math.Ceiling(client.ActualWidth * scale), h = (int)Math.Ceiling(client.ActualHeight * scale);
        var bitmap = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(client);
        window.Close();
        return Save(bitmap, Path.Combine(directory, name + ".png"));
    }

    private static string Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    // ------------------------------------------------------------------ the real window, for an external capture

    /// <summary>
    /// <c>--auth-window-demo &lt;state&gt; &lt;en|pt&gt;</c>: opens the real window on the desktop in one of the states below
    /// and keeps it open for a few seconds. This repository never copies screen or window pixels (IsolationTests); a QA
    /// script outside it photographs the window, native title bar included. Synthetic values only.
    /// </summary>
    internal static int Demo(string state, string lang, int seconds = 6)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            string root = Path.Combine(Path.GetTempPath(), "DRIFTR-auth-demo-" + Guid.NewGuid().ToString("N"));
            try
            {
                AuthWindowTests.EnsureApplication();
                AuthWindow window = Create(root, lang == "pt" ? UiLanguage.Portuguese : UiLanguage.English);
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = 80;
                window.Top = 60;
                window.Topmost = true;
                window.Show();
                window.Activate();
                switch (state)
                {
                    case "signin-empty": window.EmailBox.Focus(); break;
                    case "signin-focus-email": Fill(window); window.EmailBox.Focus(); window.EmailBox.CaretIndex = window.EmailBox.Text.Length; break;
                    case "signin-selection": Fill(window); window.EmailBox.Focus(); window.EmailBox.SelectAll(); break;
                    case "signin-focus-password": Fill(window); window.PasswordBox.Focus(); break;
                    case "signin-error":
                        Fill(window);
                        window.PasswordBox.Password = "short";
                        window.SubmitButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, window.SubmitButton));
                        break;
                    case "register-filled": Register(window); Fill(window); window.ConfirmPasswordBox.Focus(); break;
                    default: throw new ArgumentException("Unknown state " + state);
                }
                Settle();
                Console.WriteLine($"READY {new System.Windows.Interop.WindowInteropHelper(window).Handle.ToInt64()}");
                Console.Out.Flush();
                DateTime until = DateTime.UtcNow.AddSeconds(seconds);
                while (DateTime.UtcNow < until) { Settle(); Thread.Sleep(50); }
                window.Close();
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) { Console.Error.WriteLine(failure); return 1; }
        return 0;
    }
}
