using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PokeQuad.Library;
using PokeQuad.Presentation;

namespace PokeQuad.Controls;

/// <summary>Uses the premium window resources for confirmations, names and the full activation plan.</summary>
internal sealed class WorkspaceReviewDialog : Window
{
    internal WorkspaceReviewDialog(Window owner, string title, string message, string? acceptLabel = null, string? name = null)
    {
        Owner = owner;
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 570;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Brush.Chrome");
        SetResourceReference(ForegroundProperty, "Brush.Text");
        SetResourceReference(IconProperty, "DriftrWindowIcon");
        SourceInitialized += (_, _) => NativeChrome.ApplyDarkTitleBar(this);
        AutomationProperties.SetAutomationId(this, "WorkspaceReview");
        var panel = new DockPanel { Margin = new Thickness(20) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var cancel = new Button { Content = UiText.Instance[acceptLabel is null ? "arr.close" : "arr.cancel"], IsCancel = true };
        if (acceptLabel is not null)
        {
            var accept = new Button { Content = acceptLabel, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            accept.SetResourceReference(StyleProperty, "Button.Primary");
            AutomationProperties.SetAutomationId(accept, "ConfirmWorkspace");
            buttons.Children.Add(accept);
            accept.Click += (_, _) =>
            {
                if (_name is not null && !LibraryRules.TryNormalizeName(_name.Text, out _, out _))
                {
                    _error!.Text = UiText.Instance["arr.invalidName"];
                    return;
                }
                DialogResult = true;
            };
        }
        buttons.Children.Add(cancel);
        var body = new StackPanel();
        var label = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(StyleProperty, "Text.Body");
        body.Children.Add(label);
        if (name is not null)
        {
            _name = new TextBox { Text = name, MaxLength = 80, Margin = new Thickness(0, 8, 0, 0) };
            AutomationProperties.SetName(_name, UiText.Instance["arr.name"]);
            AutomationProperties.SetAutomationId(_name, "WorkspaceName");
            body.Children.Add(_name);
            _error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            _error.SetResourceReference(ForegroundProperty, "Brush.Error");
            body.Children.Add(_error);
            Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
        }
        panel.Children.Add(new ScrollViewer { Content = body, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel;
    }

    private readonly TextBox? _name;
    private readonly TextBlock? _error;
    internal string NameValue => _name?.Text ?? "";
}
