using System.Windows;
using PokeQuad.Resources.Policy;

namespace PokeQuad.Presentation;

/// <summary>
/// DRIFTR 2.1: Balanced and Conservative are opt-in. Settings and the Resource Manager both ask through this one
/// confirmation before saving either mode; Performance (the safe default) is saved without a question.
/// </summary>
internal static class MemoryOptimizationConsent
{
    /// <summary>The question itself (replaceable by tests and isolated probes; never by settings or arguments).</summary>
    internal static Func<Window?, string, string, bool> Prompt { get; set; } = (owner, title, body) =>
        (owner is null
            ? MessageBox.Show(body, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(owner, body, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)) == MessageBoxResult.Yes;

    /// <summary>True when <paramref name="mode"/> may be saved: Performance, the mode already saved, or a confirmed opt-in.</summary>
    internal static bool Confirm(Window? owner, PolicyMode current, PolicyMode mode)
    {
        if (mode == PolicyMode.Performance || mode == current) return true;
        UiText text = UiText.Instance;
        return Prompt(owner, text.Format("controls.confirm.title", text[$"controls.{mode}"]),
            text[$"controls.confirm.{mode}"] + Environment.NewLine + Environment.NewLine + text["controls.confirm.safety"]);
    }
}
