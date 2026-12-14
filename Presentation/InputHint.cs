using System.Windows;
using System.Windows.Controls;

namespace PokeQuad.Presentation;

/// <summary>
/// Placeholder text for the themed <see cref="TextBox"/> and <see cref="PasswordBox"/> templates
/// (<c>p:InputHint.Text="name@example.com"</c>). The template shows the hint while <see cref="IsEmptyProperty"/> is
/// true (a TextBox template uses its Text instead). A <see cref="PasswordBox"/> cannot expose its password to a
/// trigger, so its <see cref="IsEmptyProperty"/> is kept current from PasswordChanged using only the length of a
/// disposable copy; the hint never reads or stores a password.
/// </summary>
public static class InputHint
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(InputHint), new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsEmptyProperty = DependencyProperty.RegisterAttached(
        "IsEmpty", typeof(bool), typeof(InputHint), new FrameworkPropertyMetadata(true));

    static InputHint()
    {
        EventManager.RegisterClassHandler(typeof(PasswordBox), PasswordBox.PasswordChangedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not PasswordBox box) return;
            using System.Security.SecureString value = box.SecurePassword;   // a copy: the length only, never the text
            box.SetValue(IsEmptyProperty, value.Length == 0);
        }), handledEventsToo: true);
    }

    /// <summary>Makes sure the class handlers are registered before the first window is built.</summary>
    public static void EnsureRegistered() => _ = TextProperty;

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);

    public static bool GetIsEmpty(DependencyObject element) => (bool)element.GetValue(IsEmptyProperty);
}
