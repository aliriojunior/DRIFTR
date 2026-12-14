using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PokeQuad.Config;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;

namespace PokeQuad;

public partial class AuthWindow : Window
{
    private readonly LicenseCoordinator _licenseCoordinator;
    private readonly UiSettingsStore _uiSettingsStore;
    private bool _registerMode;
    private bool _requestInProgress;

    public AuthWindow(LicenseCoordinator licenseCoordinator, string? initialError = null, UiSettingsStore? uiSettingsStore = null)
    {
        _licenseCoordinator = licenseCoordinator;
        // The presentation language chosen in DRIFTR (ui-settings.json). Reading it changes nothing on disk.
        _uiSettingsStore = uiSettingsStore ?? new UiSettingsStore(AppConfig.AppDataDirectory);
        UiText.Instance.Language = _uiSettingsStore.Load().Language;
        InputHint.EnsureRegistered();
        InitializeComponent();
        // Dark caption in DRIFTR's own canvas colour, set before the window is first drawn (Windows 11; the dark
        // system caption on Windows 10). The native title bar and its buttons stay the system's.
        NativeChrome.Attach(this, caption: ThemeColor("Color.Canvas"), text: ThemeColor("Color.Text"), border: ThemeColor("Color.Stroke"));
        ErrorLabel.Text = initialError ?? string.Empty;
        ApplyText();
        UiText.Instance.LanguageChanged += UiText_LanguageChanged;
        Closed += (_, _) => UiText.Instance.LanguageChanged -= UiText_LanguageChanged;
        Loaded += (_, _) =>
        {
            FitToWorkArea();
            EmailBox.Focus();
        };
        SizeChanged += (_, _) => KeepInsideWorkArea();
        DpiChanged += (_, _) => FitToWorkArea();   // display scale changed, or moved to a monitor with another scale
    }

    public LicensingSession? ResultSession { get; private set; }

    internal bool IsRegisterMode => _registerMode;

    private void SwitchModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_requestInProgress)
        {
            return;
        }

        _registerMode = !_registerMode;
        ConfirmPasswordPanel.Visibility = _registerMode ? Visibility.Visible : Visibility.Collapsed;
        ErrorLabel.Text = string.Empty;
        ApplyText();
    }

    private void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_requestInProgress) return;
        UiLanguage language = ReferenceEquals(sender, PortugueseButton) ? UiLanguage.Portuguese : UiLanguage.English;
        if (UiText.Instance.Language == language) return;
        UiText.Instance.Language = language;   // raises LanguageChanged → ApplyText
        // Presentation preference only; a read-only or newer settings file is never overwritten.
        UiSettings current = _uiSettingsStore.Load();
        if (current.Language != language) _uiSettingsStore.Save(current with { Language = language });
    }

    private void UiText_LanguageChanged(object? sender, EventArgs e)
    {
        // Validation messages are shown again in the new language; a message from the server is left as it is.
        ErrorLabel.Text = _lastValidationKey is null ? ErrorLabel.Text : UiText.Instance.Get(_lastValidationKey);
        ApplyText();
    }

    private string? _lastValidationKey;

    private void ApplyText()
    {
        UiText text = UiText.Instance;
        Title = text.Get(_registerMode ? "auth.window.register" : "auth.window.signIn");
        HeadingLabel.Text = text.Get(_registerMode ? "auth.register.title" : "auth.signIn.title");
        SubheadingLabel.Text = text.Get(_registerMode ? "auth.register.subtitle" : "auth.signIn.subtitle");
        InputHint.SetText(PasswordBox, text.Get(_registerMode ? "auth.password.newHint" : "auth.password.hint"));
        SubmitButton.Content = text.Get(_requestInProgress ? "auth.busy" : _registerMode ? "auth.register.action" : "auth.signIn.action");
        SwitchModeButton.Content = text.Get(_registerMode ? "auth.switch.toSignIn" : "auth.switch.toRegister");
        Ui.SetIsActive(EnglishButton, text.Language == UiLanguage.English);
        Ui.SetIsActive(PortugueseButton, text.Language == UiLanguage.Portuguese);
    }

    private async void SubmitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_requestInProgress || !ValidateInput(out string email, out string password))
        {
            return;
        }

        SetBusy(true);
        try
        {
            ResultSession = _registerMode
                ? await _licenseCoordinator.RegisterAsync(email, password)
                : await _licenseCoordinator.SignInAsync(email, password);
            DialogResult = true;
        }
        catch (LicensingException exception)
        {
            ShowError(null, exception.UserMessage);
        }
        catch (Exception)
        {
            ShowError("auth.error.generic");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private bool ValidateInput(out string email, out string password)
    {
        email = EmailBox.Text.Trim();
        password = PasswordBox.Password;

        if (email.Length < 3 || !email.Contains('@'))
        {
            ShowError("auth.error.email");
            return false;
        }

        if (password.Length < 8)
        {
            ShowError("auth.error.password");
            return false;
        }

        if (_registerMode && password != ConfirmPasswordBox.Password)
        {
            ShowError("auth.error.mismatch");
            return false;
        }

        ShowError(null, string.Empty);
        return true;
    }

    private void ShowError(string? key, string? message = null)
    {
        _lastValidationKey = key;
        ErrorLabel.Text = key is null ? message ?? string.Empty : UiText.Instance.Get(key);
    }

    private void SetBusy(bool busy)
    {
        _requestInProgress = busy;
        EmailBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        ConfirmPasswordBox.IsEnabled = !busy;
        SwitchModeButton.IsEnabled = !busy;
        SubmitButton.IsEnabled = !busy;
        EnglishButton.IsEnabled = !busy;
        PortugueseButton.IsEnabled = !busy;
        ApplyText();
    }

    // ------------------------------------------------------------------ work area (high display scale, small screens)

    /// <summary>Limits the window to the work area of its monitor; the form scrolls if the screen is shorter.</summary>
    internal void FitToWorkArea()
    {
        if (WorkArea() is not Rect area) return;
        MaxHeight = Math.Max(MinHeight, area.Height);
        MaxWidth = Math.Max(MinWidth, area.Width);
        KeepInsideWorkArea();
    }

    private void KeepInsideWorkArea()
    {
        if (!IsLoaded || WorkArea() is not Rect area) return;
        if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        if (Top < area.Top) Top = area.Top;
    }

    private Rect? WorkArea()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return null;
        IntPtr monitor = MonitorFromWindow(handle, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        Matrix fromDevice = target.TransformFromDevice;
        Point topLeft = fromDevice.Transform(new Point(info.Work.Left, info.Work.Top));
        Point bottomRight = fromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private static Color ThemeColor(string key) =>
        Application.Current?.TryFindResource(key) is Color color ? color : Colors.Black;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
