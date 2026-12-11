using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PokeQuad.Presentation;

namespace PokeQuad;

public enum UpdatePhase
{
    Offer,
    Manual,
    Downloading,
    Verifying,
    Ready,
    Confirm,
    Failed,
    Installed,
    NotInstalled
}

/// <summary>Everything the update dialog shows; text keys resolve through <see cref="UiText"/> in the current language.</summary>
public sealed record UpdateView(
    UpdatePhase Phase,
    string InstalledVersion,
    string AvailableVersion,
    long? Size = null,
    string? NotesEnglish = null,
    string? NotesPortuguese = null,
    long Received = 0,
    string? DetailKey = null,
    string? NoticeKey = null,
    bool NoticeIsWarning = false,
    int OpenSessions = 0);

public partial class UpdateDialog : Window
{
    private UpdateView? _view;

    public UpdateDialog()
    {
        InitializeComponent();
        UiText.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => UiText.Instance.LanguageChanged -= OnLanguageChanged;
    }

    public event EventHandler? PrimaryRequested;
    public event EventHandler? SecondaryRequested;
    public event EventHandler? ReleasePageRequested;

    public UpdatePhase? Phase => _view?.Phase;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_view is not null) Render(_view);
    }

    public void Render(UpdateView view)
    {
        _view = view;
        UiText text = UiText.Instance;
        string T(string key, params object[] args) => args.Length == 0 ? text[key] : string.Format(CultureInfo.CurrentCulture, text[key], args);

        TitleText.Text = view.Phase switch
        {
            UpdatePhase.Offer or UpdatePhase.Manual => T("update.title.available", view.AvailableVersion),
            UpdatePhase.Downloading => T("update.title.downloading", view.AvailableVersion),
            UpdatePhase.Verifying => T("update.title.verifying"),
            UpdatePhase.Ready => T("update.title.ready", view.AvailableVersion),
            UpdatePhase.Confirm => T("update.title.confirm"),
            UpdatePhase.Installed => T("update.title.installed", view.AvailableVersion),
            UpdatePhase.NotInstalled => T("update.title.notInstalled", view.AvailableVersion),
            _ => T("update.title.failed"),
        };

        bool finished = view.Phase is UpdatePhase.Installed or UpdatePhase.NotInstalled;
        VersionPanel.Visibility = finished ? Visibility.Collapsed : Visibility.Visible;
        InstalledText.Text = view.InstalledVersion;
        AvailableText.Text = view.AvailableVersion;
        SizePanel.Visibility = view.Size is > 0 ? Visibility.Visible : Visibility.Hidden;
        SizeText.Text = view.Size is long size ? FormatBytes(size) : string.Empty;

        string? notes = text.Language == UiLanguage.Portuguese ? view.NotesPortuguese : view.NotesEnglish;
        NotesPanel.Visibility = string.IsNullOrWhiteSpace(notes) || view.Phase is UpdatePhase.Confirm or UpdatePhase.NotInstalled
            ? Visibility.Collapsed : Visibility.Visible;
        NotesText.Text = notes ?? string.Empty;

        bool progress = view.Phase is UpdatePhase.Downloading or UpdatePhase.Verifying;
        ProgressPanel.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = view.Phase == UpdatePhase.Verifying;
        Progress.Value = view.Size is > 0 ? Math.Clamp((double)view.Received / view.Size.Value, 0, 1) : 0;
        ProgressText.Text = view.Phase == UpdatePhase.Verifying
            ? T("update.verifyingDetail")
            : T("update.progress", FormatBytes(view.Received), FormatBytes(view.Size ?? 0));

        string? detail = view.Phase switch
        {
            UpdatePhase.Confirm => view.OpenSessions switch
            {
                0 => T("update.confirm.none"),
                1 => T("update.confirm.one"),
                _ => T("update.confirm.many", view.OpenSessions),
            },
            UpdatePhase.NotInstalled => T("update.notInstalledDetail", view.InstalledVersion),
            _ => view.DetailKey is null ? null : T(view.DetailKey),
        };
        DetailText.Text = detail ?? string.Empty;
        DetailText.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;

        NoticePanel.Visibility = view.NoticeKey is null ? Visibility.Collapsed : Visibility.Visible;
        NoticeText.Text = view.NoticeKey is null ? string.Empty : T(view.NoticeKey);
        NoticePanel.Background = (Brush)FindResource(view.NoticeIsWarning ? "Brush.WarningSubtle" : "Brush.InfoSubtle");
        NoticeText.Foreground = (Brush)FindResource(view.NoticeIsWarning ? "Brush.Warning" : "Brush.TextSecondary");

        (string? secondary, string? primary) = view.Phase switch
        {
            UpdatePhase.Offer => ("update.remind", "update.downloadInstall"),
            UpdatePhase.Manual => ("update.remind", "update.releasePage"),
            UpdatePhase.Downloading => ("update.cancelDownload", "update.hide"),
            UpdatePhase.Verifying => (null, "update.hide"),
            UpdatePhase.Ready => ("update.later", "update.install"),
            UpdatePhase.Confirm => ("update.cancel", "update.confirmInstall"),
            UpdatePhase.Failed => ("update.close", "update.retry"),
            UpdatePhase.NotInstalled => ("update.close", "update.releasePage"),
            _ => (null, "update.close"),
        };
        SecondaryButton.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        SecondaryButton.Content = secondary is null ? null : T(secondary);
        PrimaryButton.Content = T(primary);
        ReleasePageButton.Visibility = view.Phase is UpdatePhase.Offer or UpdatePhase.Ready or UpdatePhase.Failed
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB", bytes / 1024d / 1024d)
        : string.Format(CultureInfo.CurrentCulture, "{0:0} KB", Math.Ceiling(bytes / 1024d));

    private void Primary_Click(object sender, RoutedEventArgs e) => PrimaryRequested?.Invoke(this, EventArgs.Empty);
    private void Secondary_Click(object sender, RoutedEventArgs e) => SecondaryRequested?.Invoke(this, EventArgs.Empty);
    private void ReleasePage_Click(object sender, RoutedEventArgs e) => ReleasePageRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Closing with the window button is the same as the secondary choice where one exists (never cancels a download).</summary>
    public event EventHandler? Dismissed;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) Dismissed?.Invoke(this, EventArgs.Empty);
    }
}
