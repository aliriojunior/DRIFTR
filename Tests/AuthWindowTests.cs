using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PokeQuad;
using PokeQuad.Presentation;
using PokeQuad.Services;

/// <summary>
/// DRIFTR 2.2.1 regression tests for the sign-in and registration window and the shared text-field templates.
/// Every window is the real <see cref="AuthWindow"/> with the app theme, an offline licensing coordinator (loopback,
/// every request answered 503 in-process) and a disposable settings folder; no account, network or user data.
/// <para>
/// The 2.2.0 defect: the theme's TextBox template put the field's Padding on PART_ContentHost as a Margin while WPF
/// also passes the same Padding to that ScrollViewer, so the padding counted twice. A 38 px sign-in field with
/// Padding 9,7 kept an 8 px text line for 17.3 px of text (the email was cut through the middle) and the
/// PasswordBox, which had no theme style, used the system template with other metrics and top-aligned text.
/// </para>
/// </summary>
internal static class AuthWindowTests
{
    private static readonly double[] Scales = [1.0, 1.25, 1.5, 1.75, 2.0];
    private static int _checks;

    internal static int RunStandalone()
    {
        try { Run(); return 0; }
        catch (InvalidOperationException exception) { Console.Error.WriteLine(exception); return 1; }
    }

    /// <summary>
    /// For the full test run: WPF allows one Application per process and an earlier suite has already created one on
    /// another thread, so this suite runs in its own test process (as the product does, one Application per process).
    /// </summary>
    internal static void RunInChildProcess()
    {
        string hostPath = Environment.ProcessPath!;
        var start = new System.Diagnostics.ProcessStartInfo(hostPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(hostPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--auth-ui-tests");
        using var child = System.Diagnostics.Process.Start(start)!;
        Task<string> error = child.StandardError.ReadToEndAsync();
        string output = child.StandardOutput.ReadToEnd();
        if (!child.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            child.Kill(entireProcessTree: true);
            throw new InvalidOperationException("Sign-in window tests did not finish within five minutes.");
        }
        Console.Write(output);
        if (child.ExitCode != 0) throw new InvalidOperationException("Sign-in window tests failed:" + Environment.NewLine + error.Result);
    }

    internal static void Run()
    {
        _checks = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            string root = Path.Combine(Path.GetTempPath(), "DRIFTR-auth-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                EnsureApplication();
                TestTheme();
                TestFieldsAtEveryScale(root);
                TestPlaceholdersCaretSelectionAndMasking(root);
                TestLocalization(root);
                TestKeyboardAndFocus(root);
                TestSmallWorkAreaAndWidth(root);
                TestFunctionalBehaviourPreserved(root);
                TestTitleBar(root);
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                UiText.Instance.Language = UiLanguage.English;
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("Sign-in window tests failed: " + failure.Message, failure);
        Console.WriteLine($"PASS: Sign-in window and text-field templates ({_checks} checks).");
    }

    // ------------------------------------------------------------------ shared theme templates

    private static void TestTheme()
    {
        // The exact 2.2.0 sign-in field (Height 38, Padding 9,7) inside the theme must now show its whole line.
        var host = new Window { Width = 400, SizeToContent = SizeToContent.Height, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        var panel = new StackPanel();
        var legacyText = new TextBox { Height = 38, Padding = new Thickness(9, 7, 9, 7), Text = "player.one@example.com" };
        var legacyPassword = new PasswordBox { Height = 38, Padding = new Thickness(9, 7, 9, 7), Password = "synthetic-pass-123" };
        var autoText = new TextBox { Padding = new Thickness(8, 5, 8, 5), Text = "Auto height" };
        var search = new TextBox { Padding = new Thickness(30, 5, 30, 5), Text = "search" };
        panel.Children.Add(legacyText);
        panel.Children.Add(legacyPassword);
        panel.Children.Add(autoText);
        panel.Children.Add(search);
        host.Content = panel;
        host.Show();
        foreach (double scale in Scales)
        {
            if (scale != 1.0) VisualTreeHelper.SetRootDpi(host, new DpiScale(scale, scale));
            host.UpdateLayout();
            Settle();
            foreach (Control box in new Control[] { legacyText, legacyPassword, autoText, search })
            {
                Field field = Measure(box);
                Check(field.Host.Margin == default, $"Theme {scale:P0}: {box.GetType().Name} PART_ContentHost has no margin (padding is not applied twice).");
                Check(field.Host.Padding == box.Padding, $"Theme {scale:P0}: {box.GetType().Name} padding is applied once, by the content host.");
                Check(field.Viewport + 0.01 >= field.Extent, $"Theme {scale:P0}: {box.GetType().Name} shows its whole text line ({field.Viewport:0.##} ≥ {field.Extent:0.##}).");
                Check(Math.Abs(field.TopGap - field.BottomGap) <= 1.01, $"Theme {scale:P0}: {box.GetType().Name} text is centred vertically ({field.TopGap:0.##}/{field.BottomGap:0.##}).");
            }
            // Auto-height fields are as tall as designed: border + one padding + one line (2.2.0 added the padding twice).
            Field auto = Measure(autoText);
            Check(Math.Abs(autoText.ActualHeight - (2 + 10 + auto.Extent)) <= 1.01, $"Theme {scale:P0}: an auto-height field is border + padding + line ({autoText.ActualHeight:0.##}).");
            // The Resource Manager search placeholder is laid out at x = 31 beside a 30 px padding. Typed text must start
            // there too (border 1 + padding 30 + the text view's 2 px = 33); 2.2.0 started it at 63.
            Field s = Measure(search);
            Check(Math.Abs(s.TextLeft - 33) <= 0.51, $"Theme {scale:P0}: search text starts at the placeholder column ({s.TextLeft:0.##}).");
        }
        Check(legacyPassword.Template?.FindName("Box", legacyPassword) is Border, "Theme: PasswordBox uses the DRIFTR template, not the system one.");
        Check(legacyPassword.FontSize == legacyText.FontSize && legacyPassword.Background == legacyText.Background &&
              Equals(legacyPassword.BorderBrush, legacyText.BorderBrush), "Theme: password and text fields share font size, background and border.");
        host.Close();
    }

    // ------------------------------------------------------------------ the sign-in window at every display scale

    private static void TestFieldsAtEveryScale(string root)
    {
        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Portuguese })
        foreach (bool register in new[] { false, true })
        foreach (double scale in Scales)
        {
            AuthWindow window = Offscreen(root, language);
            if (scale != 1.0) VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
            if (register) AuthWindowShots.Register(window);
            AuthWindowShots.Fill(window);
            window.UpdateLayout();
            Settle();
            string label = $"{language} {(register ? "register" : "sign-in")} {scale:P0}";
            var boxes = new List<Control> { window.EmailBox, window.PasswordBox };
            if (register) boxes.Add(window.ConfirmPasswordBox);
            Field email = Measure(window.EmailBox);
            foreach (Control box in boxes)
            {
                Field field = Measure(box);
                string name = box.Name;
                Check(field.Viewport + 0.01 >= field.Extent, $"{label}: {name} is not clipped ({field.Viewport:0.##} ≥ {field.Extent:0.##}).");
                Check(field.Host.ActualHeight + 0.01 >= field.Extent, $"{label}: {name} line height fits ({field.Host.ActualHeight:0.##}).");
                Check(box.ActualHeight >= 40 - 1 / scale - 0.01, $"{label}: {name} keeps its 40 px minimum height.");
                Check(Math.Abs(field.TopGap - field.BottomGap) <= 1 + 1 / scale, $"{label}: {name} text is centred ({field.TopGap:0.##}/{field.BottomGap:0.##}).");
                double pixel = 1 / scale + 0.01;   // one device pixel: layout rounding at 125 % / 175 % snaps to it
                Check(Math.Abs(box.ActualHeight - window.EmailBox.ActualHeight) <= pixel && Math.Abs(field.TopGap - email.TopGap) <= pixel &&
                      Math.Abs(field.TextLeft - email.TextLeft) <= pixel,
                    $"{label}: {name} is aligned with the email field (height {box.ActualHeight:0.###}/{window.EmailBox.ActualHeight:0.###}, " +
                    $"gap {field.TopGap:0.###}/{email.TopGap:0.###}, left {field.TextLeft:0.###}/{email.TextLeft:0.###}).");
                Check(Math.Abs(box.ActualWidth - window.SubmitButton.ActualWidth) <= pixel &&
                      Math.Abs(box.TranslatePoint(new Point(), window).X - window.SubmitButton.TranslatePoint(new Point(), window).X) <= pixel,
                    $"{label}: {name} and the main button share both edges.");
            }
            // The form scrolls only when it is taller than the work area of the screen (here a 1080 p monitor, so at
            // 175 % and 200 % registration is taller than the screen and scrolls; otherwise everything is visible).
            double form = window.FormRoot.ActualHeight + window.FormRoot.Margin.Top + window.FormRoot.Margin.Bottom;
            Check(window.FormScroller.ScrollableHeight <= 0.01 || form > window.FormScroller.ViewportHeight + 0.5,
                $"{label}: the form scrolls only when the screen is shorter than the form ({form:0.#} / {window.FormScroller.ViewportHeight:0.#}).");
            Check(window.ActualHeight <= window.MaxHeight + 0.5, $"{label}: the window never exceeds the screen's work area.");
            window.Close();
        }
    }

    // ------------------------------------------------------------------ placeholders, caret, selection, masking

    private static void TestPlaceholdersCaretSelectionAndMasking(string root)
    {
        AuthWindow window = OnScreen(root, UiLanguage.English);
        TextBlock emailHint = Hint(window.EmailBox), passwordHint = Hint(window.PasswordBox);
        Check(emailHint.Visibility == Visibility.Visible && emailHint.Text == "name@example.com", "Placeholder: the empty email field shows its hint.");
        Check(passwordHint.Visibility == Visibility.Visible && passwordHint.Text == "Your password", "Placeholder: the empty password field shows its hint.");
        Field emailField = Measure(window.EmailBox);
        Check(Math.Abs(emailHint.TranslatePoint(new Point(), window.EmailBox).X - emailField.TextLeft) <= 0.51,
            "Placeholder: the hint starts exactly where typed text starts.");

        window.EmailBox.Focus();
        window.EmailBox.Text = AuthWindowShots.SampleEmail;
        window.EmailBox.CaretIndex = window.EmailBox.Text.Length;
        Settle();
        Check(emailHint.Visibility == Visibility.Collapsed, "Placeholder: the email hint hides once text is entered.");
        Check(window.EmailBox.IsKeyboardFocused && Border(window.EmailBox).BorderBrush is SolidColorBrush focus &&
              focus.Color == (Color)Application.Current.FindResource("Color.Focus"), "Focus: the focused field has the focus border.");
        Rect caret = window.EmailBox.GetRectFromCharacterIndex(window.EmailBox.CaretIndex);
        Field filled = Measure(window.EmailBox);
        Check(!caret.IsEmpty && caret.Top >= filled.HostTop - 0.5 && caret.Bottom <= filled.HostTop + filled.Host.ActualHeight + 0.5 &&
              caret.Height >= filled.Extent - 0.5, $"Caret: the caret is as tall as the line and inside the field ({caret.Top:0.##}–{caret.Bottom:0.##}).");
        window.EmailBox.SelectAll();
        Settle();
        Check(window.EmailBox.SelectionLength == window.EmailBox.Text.Length && window.EmailBox.SelectionBrush is SolidColorBrush,
            "Selection: the whole address can be selected with the theme's selection colour.");

        window.PasswordBox.Password = AuthWindowShots.SamplePassword;
        Settle();
        Check(passwordHint.Visibility == Visibility.Collapsed && !InputHint.GetIsEmpty(window.PasswordBox), "Placeholder: the password hint hides once a password is entered.");
        Check(window.PasswordBox.PasswordChar == '●', "Masking: the password is shown as bullets.");
        Check(!VisibleText(window).Any(text => text.Contains(AuthWindowShots.SamplePassword, StringComparison.Ordinal)),
            "Masking: the password never appears as text in the window.");
        window.PasswordBox.Clear();
        Settle();
        Check(passwordHint.Visibility == Visibility.Visible && InputHint.GetIsEmpty(window.PasswordBox), "Placeholder: clearing the password shows the hint again.");

        AuthWindowShots.Register(window);
        Settle();
        Check(Hint(window.PasswordBox).Text == "At least 8 characters" && Hint(window.ConfirmPasswordBox).Text == "Repeat the password",
            "Placeholder: registration hints explain the password rule.");
        window.Close();
    }

    // ------------------------------------------------------------------ English and Portuguese

    private static void TestLocalization(string root)
    {
        string[] keys = UiText.Keys.Where(key => key.StartsWith("auth.", StringComparison.Ordinal)).ToArray();
        Check(keys.Length >= 25, "Text: the sign-in window has its own text entries.");
        foreach (string key in keys)
            Check(UiText.Get(key, UiLanguage.English).Length > 0 && UiText.Get(key, UiLanguage.Portuguese).Length > 0,
                $"Text: {key} exists in English and Portuguese.");
        // 2.2.0 wording is kept in English.
        Check(UiText.Get("auth.signIn.title", UiLanguage.English) == "Welcome back" &&
              UiText.Get("auth.register.subtitle", UiLanguage.English) == "Start with one browser session on the Free plan." &&
              UiText.Get("auth.error.email", UiLanguage.English) == "Enter a valid email address." &&
              UiText.Get("auth.error.password", UiLanguage.English) == "Password must be at least 8 characters." &&
              UiText.Get("auth.error.mismatch", UiLanguage.English) == "Passwords do not match." &&
              UiText.Get("auth.network", UiLanguage.English) == "A network connection is required to validate your license.",
            "Text: the English wording is unchanged from 2.2.0.");

        var store = new UiSettingsStore(Path.Combine(root, "lang-" + Guid.NewGuid().ToString("N")));
        store.Save(UiSettings.Default with { Language = UiLanguage.Portuguese, SidebarWidth = 300 });
        AuthWindow window = new(OfflineCoordinator(root), null, store)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        Settle();
        Check(window.Title == "DRIFTR — Entrar" && window.HeadingLabel.Text == "Bem-vindo de volta" && window.EmailLabel.Text == "E-MAIL" &&
              (string)window.SubmitButton.Content == "ENTRAR" && Ui.GetIsActive(window.PortugueseButton) && !Ui.GetIsActive(window.EnglishButton),
            "Language: the window opens in the language saved in DRIFTR (Portuguese).");
        window.EmailBox.Text = "x";
        window.SubmitButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, window.SubmitButton));
        Settle();
        Check(window.ErrorLabel.Text == "Digite um endereço de e-mail válido.", "Language: validation messages are in Portuguese.");
        window.EnglishButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, window.EnglishButton));
        Settle();
        Check(UiText.Instance.Language == UiLanguage.English && window.HeadingLabel.Text == "Welcome back" && window.EmailLabel.Text == "EMAIL" &&
              window.ErrorLabel.Text == "Enter a valid email address." && window.Title == "DRIFTR — Sign in",
            "Language: switching to English updates every label and the shown validation message.");
        UiSettings saved = store.Load();
        Check(saved.Language == UiLanguage.English && saved.SidebarWidth == 300, "Language: the choice is saved and other preferences are kept.");
        AuthWindowShots.Register(window);
        window.PortugueseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, window.PortugueseButton));
        Settle();
        Check(window.HeadingLabel.Text == "Crie sua conta" && (string)window.SwitchModeButton.Content == "JÁ TENHO UMA CONTA" &&
              window.Title == "DRIFTR — Criar conta", "Language: registration text follows the language.");
        window.Close();

        // A settings file written by a newer DRIFTR is never overwritten.
        string newer = Path.Combine(root, "newer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(newer);
        File.WriteAllText(Path.Combine(newer, UiSettingsStore.FileName), "{\"SchemaVersion\":99,\"Language\":\"English\"}");
        var newerStore = new UiSettingsStore(newer);
        AuthWindow newerWindow = new(OfflineCoordinator(root), null, newerStore)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
        };
        newerWindow.Show();
        newerWindow.PortugueseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, newerWindow.PortugueseButton));
        Settle();
        Check(File.ReadAllText(Path.Combine(newer, UiSettingsStore.FileName)).Contains("\"SchemaVersion\":99", StringComparison.Ordinal),
            "Language: a newer settings file is left untouched.");
        newerWindow.Close();
        UiText.Instance.Language = UiLanguage.English;
    }

    // ------------------------------------------------------------------ keyboard

    private static void TestKeyboardAndFocus(string root)
    {
        AuthWindow window = OnScreen(root, UiLanguage.English);
        Check(window.EmailBox.IsKeyboardFocused, "Keyboard: the email field has focus when the window opens.");
        Check(window.SubmitButton.IsDefault, "Keyboard: Enter submits the form.");
        string[] order = TabOrder(window, 6);
        Check(order.SequenceEqual(["EmailBox", "PasswordBox", "SubmitButton", "SwitchModeButton", "EnglishButton", "PortugueseButton"]),
            $"Keyboard: sign-in tab order is email, password, sign in, create account, language ({string.Join(", ", order)}).");
        AuthWindowShots.Register(window);
        window.EmailBox.Focus();
        Settle();
        order = TabOrder(window, 4);
        Check(order.SequenceEqual(["EmailBox", "PasswordBox", "ConfirmPasswordBox", "SubmitButton"]),
            $"Keyboard: registration adds the confirmation field in order ({string.Join(", ", order)}).");
        window.Close();
    }

    // ------------------------------------------------------------------ smaller screens and widths

    private static void TestSmallWorkAreaAndWidth(string root)
    {
        // A short work area (for example 1366×768 at 175 %, or 1080 p at 200 %): the form scrolls, nothing is cut off.
        foreach (double workHeight in new[] { 520.0, 430.0, 380.0 })
        {
            AuthWindow window = OnScreen(root, UiLanguage.Portuguese);
            AuthWindowShots.Register(window);
            window.MaxHeight = workHeight;
            window.UpdateLayout();
            Settle();
            Check(window.ActualHeight <= workHeight + 0.5, $"Small screen {workHeight}: the window fits the work area ({window.ActualHeight:0.#}).");
            Check(window.FormScroller.ScrollableHeight > 0, $"Small screen {workHeight}: the form scrolls instead of being cut off.");
            window.SubmitButton.Focus();
            Settle();
            Rect submit = window.SubmitButton.TransformToAncestor(window.FormScroller).TransformBounds(new Rect(window.SubmitButton.RenderSize));
            Check(submit.Top >= -0.5 && submit.Bottom <= window.FormScroller.ViewportHeight + 0.5,
                $"Small screen {workHeight}: a focused button is scrolled into view.");
            window.Close();
        }
        // Narrowest width: long Portuguese text wraps, nothing is clipped horizontally.
        AuthWindow narrow = OnScreen(root, UiLanguage.Portuguese);
        AuthWindowShots.Register(narrow);
        narrow.Width = narrow.MinWidth;
        narrow.UpdateLayout();
        Settle();
        Check(narrow.FormRoot.ActualWidth <= narrow.FormScroller.ViewportWidth + 0.5 && narrow.SubheadingLabel.ActualWidth <= narrow.EmailBox.ActualWidth + 0.5 &&
              narrow.NetworkNote.ActualWidth > 0, $"Narrow window: nothing is wider than the window ({narrow.FormRoot.ActualWidth:0.#}).");
        Field field = Measure(narrow.EmailBox);
        Check(field.Viewport + 0.01 >= field.Extent, "Narrow window: the fields are not clipped.");
        narrow.Close();
    }

    // ------------------------------------------------------------------ sign-in logic preserved

    private static void TestFunctionalBehaviourPreserved(string root)
    {
        AuthWindow window = Offscreen(root, UiLanguage.English);
        window.EmailBox.Text = "player.one@example.com";
        window.PasswordBox.Password = "short";
        Click(window.SubmitButton);
        Check(window.ErrorLabel.Text == "Password must be at least 8 characters.", "Logic: short passwords are refused before any request.");
        AuthWindowShots.Register(window);
        window.PasswordBox.Password = "synthetic-pass-123";
        window.ConfirmPasswordBox.Password = "synthetic-pass-124";
        Click(window.SubmitButton);
        Check(window.ErrorLabel.Text == "Passwords do not match.", "Logic: registration still requires matching passwords.");
        Check(window.ConfirmPasswordPanel.Visibility == Visibility.Visible && window.IsRegisterMode, "Logic: registration shows the confirmation field.");
        AuthWindowShots.Register(window);
        Check(window.ConfirmPasswordPanel.Visibility == Visibility.Collapsed && !window.IsRegisterMode && window.ErrorLabel.Text.Length == 0,
            "Logic: switching back to sign-in hides the confirmation field and clears the message.");

        // A refused sign-in (the offline API answers 503): the message is shown, nothing is signed in, fields return.
        window.PasswordBox.Password = "synthetic-pass-123";
        Click(window.SubmitButton);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!window.SubmitButton.IsEnabled && DateTime.UtcNow < deadline) { Settle(); Thread.Sleep(20); }
        Check(window.SubmitButton.IsEnabled && window.EmailBox.IsEnabled && window.PasswordBox.IsEnabled && window.EnglishButton.IsEnabled,
            "Logic: after a failed request every control is enabled again.");
        Check(window.ResultSession is null && window.ErrorLabel.Text.Length > 0 && (string)window.SubmitButton.Content == "SIGN IN",
            "Logic: a failed request signs nobody in and shows a message.");
        window.Close();
    }

    // ------------------------------------------------------------------ native title bar

    private static void TestTitleBar(string root)
    {
        Check(NativeChrome.ToColorRef(Color.FromRgb(0x0A, 0x0C, 0x10)) == 0x00100C0A, "Title bar: colours are passed to Windows as COLORREF (0x00BBGGRR).");
        AuthWindow window = OnScreen(root, UiLanguage.English);
        Check(NativeChrome.IsApplied(window), "Title bar: the dark title bar is applied before the window is shown.");
        IntPtr handle = new WindowInteropHelper(window).Handle;
        Check(window.WindowStyle == WindowStyle.SingleBorderWindow && window.ResizeMode == ResizeMode.NoResize,
            "Title bar: the native title bar (move, close, keyboard and accessibility) is kept, as in 2.2.0.");
        if (Environment.OSVersion.Version.Build >= 22000 && DwmGetWindowAttribute(handle, 35, out int caption, sizeof(int)) == 0)
            Check(caption == NativeChrome.ToColorRef((Color)Application.Current.FindResource("Color.Canvas")),
                $"Title bar: Windows 11 draws the caption in the DRIFTR canvas colour (0x{caption:X6}).");
        window.Close();
    }

    // ------------------------------------------------------------------ helpers

    internal static void EnsureApplication()
    {
        if (Application.Current is not null) return;
        NativeChrome.Register();   // as App's static constructor does in the product
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DRIFTR;component/Themes/Tokens.xaml") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DRIFTR;component/Themes/Controls.xaml") });
        app.Resources["DriftrWindowIcon"] = BitmapFrame.Create(new Uri("pack://application:,,,/DRIFTR;component/Assets/driftr.ico"));
    }

    internal static LicenseCoordinator OfflineCoordinator(string root)
    {
        var http = new HttpClient(new RefusingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var api = new LicensingApiClient(http, new Uri("http://localhost/"));
        return new LicenseCoordinator(api, new DeviceIdentityService(Path.Combine(root, "device")), new AuthSessionService(Path.Combine(root, "session")));
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.IsLoopback) throw new InvalidOperationException("Tests never leave the loopback address.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private static AuthWindow Offscreen(string root, UiLanguage language)
    {
        AuthWindow window = AuthWindowShots.Create(root, language);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        Settle();
        return window;
    }

    private static AuthWindow OnScreen(string root, UiLanguage language)
    {
        AuthWindow window = AuthWindowShots.Create(root, language);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = 60;
        window.Top = 40;
        window.ShowInTaskbar = false;
        window.Show();
        window.Activate();
        Settle();
        return window;
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        Settle();
    }

    private static string[] TabOrder(AuthWindow window, int count)
    {
        var names = new List<string>();
        for (int i = 0; i < count; i++)
        {
            names.Add((Keyboard.FocusedElement as FrameworkElement)?.Name ?? "?");
            (Keyboard.FocusedElement as UIElement)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            Settle();
        }
        return names.ToArray();
    }

    private readonly record struct Field(ScrollViewer Host, double Viewport, double Extent, double TopGap, double BottomGap, double TextLeft, double HostTop);

    /// <summary>Geometry of a field's text line: visible height, needed height, space above and below, text start.</summary>
    private static Field Measure(Control box)
    {
        var host = (ScrollViewer)box.Template.FindName("PART_ContentHost", box);
        var presenter = Find<ScrollContentPresenter>(host)!;
        var view = (FrameworkElement)VisualTreeHelper.GetChild(presenter, 0);   // the internal text view
        Point hostTop = host.TranslatePoint(new Point(), box);
        Point viewOrigin = view.TranslatePoint(new Point(), box);   // already past the view's own 2 px margin
        double inner = box.ActualHeight - box.BorderThickness.Top - box.BorderThickness.Bottom;
        double top = hostTop.Y - box.BorderThickness.Top;
        double bottom = inner - top - host.ActualHeight;
        return new Field(host, host.ViewportHeight, host.ExtentHeight, top, bottom, viewOrigin.X, hostTop.Y + host.Padding.Top);
    }

    private static Border Border(Control box) => (Border)box.Template.FindName("Box", box);

    private static TextBlock Hint(Control box) => (TextBlock)box.Template.FindName("Hint", box);

    private static T? Find<T>(DependencyObject node) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(node, i);
            if (child is T match) return match;
            if (Find<T>(child) is T deeper) return deeper;
        }
        return null;
    }

    private static IEnumerable<string> VisibleText(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(node, i);
            if (child is TextBlock block) yield return block.Text;
            if (child is TextBox box) yield return box.Text;
            foreach (string text in VisibleText(child)) yield return text;
        }
    }

    private static void Settle()
    {
        for (int i = 0; i < 3; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks++;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
