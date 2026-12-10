using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using PokeQuad.Library;

namespace PokeQuad.Controls;

/// <summary>Adds or edits a game: name, start address (http/https only) and colour. Input is validated before it closes.</summary>
public sealed class GameEditorDialog : Window
{
    private readonly TextBox _name = new() { MinWidth = 320, Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBox _url = new() { MinWidth = 320, Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBlock _error = new() { Foreground = new SolidColorBrush(Color.FromRgb(225, 105, 116)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _swatches = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
    private readonly bool _addressOptional;

    public GameEditorDialog(string title, string? name, string? url, int colorIndex, bool addressOptional)
    {
        Title = title;
        _addressOptional = addressOptional;
        ColorIndex = LibraryRules.NormalizeColor(colorIndex);
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)Application.Current.FindResource("SurfaceBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        _name.Text = name ?? string.Empty;
        _url.Text = url ?? string.Empty;
        AutomationProperties.SetAutomationId(_name, "GameName");
        AutomationProperties.SetAutomationId(_url, "GameUrl");

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(Label("Game name"));
        panel.Children.Add(_name);
        panel.Children.Add(Label(addressOptional ? "Start address (leave empty for DRIFTR's home page)" : "Start address (http or https)"));
        panel.Children.Add(_url);
        panel.Children.Add(Label("Colour"));
        for (int index = 0; index < LibraryRules.ColorCount; index++)
        {
            int value = index;
            var swatch = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(0),
                Background = GameColorConverter.For(index), ToolTip = $"Colour {index + 1}"
            };
            swatch.Click += (_, _) => { ColorIndex = value; UpdateSwatches(); };
            _swatches.Children.Add(swatch);
        }
        panel.Children.Add(_swatches);
        panel.Children.Add(new TextBlock
        {
            Text = "DRIFTR opens this address in each account's own browser profile. It never stores game passwords.",
            Foreground = (Brush)Application.Current.FindResource("MutedTextBrush"), FontSize = 10, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340, Margin = new Thickness(0, 10, 0, 0)
        });
        panel.Children.Add(_error);
        panel.Children.Add(Buttons(Save, this));
        Content = panel;
        UpdateSwatches();
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    public string GameName { get; private set; } = string.Empty;
    public string? GameUrl { get; private set; }
    public int ColorIndex { get; private set; }

    private void UpdateSwatches()
    {
        for (int index = 0; index < _swatches.Children.Count; index++)
        {
            var swatch = (Button)_swatches.Children[index];
            swatch.BorderThickness = new Thickness(index == ColorIndex ? 2 : 1);
            swatch.BorderBrush = index == ColorIndex ? Brushes.White : (Brush)Application.Current.FindResource("BorderBrush");
        }
    }

    private void Save()
    {
        if (!LibraryRules.TryNormalizeName(_name.Text, out string name, out string nameError)) { _error.Text = nameError; return; }
        string? url = null;
        if (!(_addressOptional && string.IsNullOrWhiteSpace(_url.Text)))
        {
            if (!LibraryRules.TryNormalizeUrl(_url.Text, out string normalized, out string urlError)) { _error.Text = urlError; return; }
            url = normalized;
        }
        GameName = name;
        GameUrl = url;
        DialogResult = true;
    }

    internal static TextBlock Label(string text) => new()
    {
        Text = text, Margin = new Thickness(0, 10, 0, 4), FontSize = 11,
        Foreground = (Brush)Application.Current.FindResource("MutedTextBrush")
    };

    internal static StackPanel Buttons(Action save, Window window)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Save", MinWidth = 76, IsDefault = true };
        ok.Click += (_, _) => save();
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        return buttons;
    }
}

/// <summary>Asks for an account name (add or rename). Validated with the library's name rules.</summary>
public sealed class AccountNameDialog : Window
{
    private readonly TextBox _name = new() { MinWidth = 300, Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBlock _error = new() { Foreground = new SolidColorBrush(Color.FromRgb(225, 105, 116)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    public AccountNameDialog(string title, string prompt, string? initial)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)Application.Current.FindResource("SurfaceBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        _name.Text = initial ?? string.Empty;
        AutomationProperties.SetAutomationId(_name, "AccountName");
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(GameEditorDialog.Label(prompt));
        panel.Children.Add(_name);
        panel.Children.Add(new TextBlock
        {
            Text = "The account signs in inside its own browser profile. DRIFTR never asks for or stores game passwords.",
            Foreground = (Brush)Application.Current.FindResource("MutedTextBrush"), FontSize = 10, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320, Margin = new Thickness(0, 8, 0, 0)
        });
        panel.Children.Add(_error);
        panel.Children.Add(GameEditorDialog.Buttons(Save, this));
        Content = panel;
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
        _name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Save(); e.Handled = true; } };
    }

    public string AccountName { get; private set; } = string.Empty;

    private void Save()
    {
        if (!LibraryRules.TryNormalizeName(_name.Text, out string name, out string error)) { _error.Text = error; return; }
        AccountName = name;
        DialogResult = true;
    }
}
