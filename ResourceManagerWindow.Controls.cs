using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PokeQuad.Presentation;
using PokeQuad.Resources.Policy;

namespace PokeQuad;

public partial class ResourceManagerWindow
{
    private bool _editingCustom;

    private void InitializeResourceControls()
    {
        foreach (decimal preset in ResourceControlPreferences.Presets)
        {
            var button = new Button { Tag = preset, MinWidth = 47, Margin = new Thickness(0, 0, 5, 4) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, $"BudgetPreset{preset:0}");
            button.Click += BudgetPreset_Click;
            BudgetPresets.Children.Add(button);
        }
        UiText.Instance.LanguageChanged += ResourceControlLanguageChanged;
        Closed += (_, _) => UiText.Instance.LanguageChanged -= ResourceControlLanguageChanged;
        SyncResourceControls();
    }

    private void ResourceControlLanguageChanged(object? sender, EventArgs e) => SyncResourceControls();

    private void SyncResourceControls()
    {
        ResourceControlPreferences preference = _model.Controls.Preferences;
        PerformanceChoice.IsChecked = preference.Mode == PolicyMode.Performance;
        BalancedChoice.IsChecked = preference.Mode == PolicyMode.Balanced;
        ConservativeChoice.IsChecked = preference.Mode == PolicyMode.Conservative;
        MemoryBudgetKind shown = _editingCustom ? MemoryBudgetKind.Custom : preference.Budget;
        AutomaticChoice.IsChecked = shown == MemoryBudgetKind.Automatic;
        UnlimitedChoice.IsChecked = shown == MemoryBudgetKind.Unlimited;
        CustomChoice.IsChecked = shown == MemoryBudgetKind.Custom;
        CustomBudgetPanel.Visibility = shown == MemoryBudgetKind.Custom ? Visibility.Visible : Visibility.Collapsed;
        UiText text = UiText.Instance;
        BudgetHint.Text = text[$"controls.{shown}.help"];
        if (!_editingCustom) BudgetAmount.Text = preference.CustomGiB?.ToString("0.##", text.Culture) ?? string.Empty;
        foreach (Button button in BudgetPresets.Children.OfType<Button>())
        {
            decimal preset = (decimal)button.Tag;
            button.Content = preset.ToString("0", text.Culture) + " GiB";
            if (shown == MemoryBudgetKind.Custom && preset == preference.CustomGiB)
                button.SetResourceReference(Control.BorderBrushProperty, "Brush.Brand");
            else button.ClearValue(Control.BorderBrushProperty);
        }
    }

    private void ResourceMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse(tag, out PolicyMode mode)) return;
        if (!MemoryOptimizationConsent.Confirm(this, _model.Controls.Preferences.Mode, mode))
        {
            SyncResourceControls();   // declined: the saved mode stays selected
            return;
        }
        SaveResourceControls(_model.Controls.Preferences with { Mode = mode });
    }

    private void BudgetKind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse(tag, out MemoryBudgetKind budget)) return;
        if (budget == MemoryBudgetKind.Custom)
        {
            _editingCustom = true;
            _model.Controls.ErrorKey(null);
            SyncResourceControls();
            BudgetAmount.Focus();
            return;
        }
        _editingCustom = false;
        SaveResourceControls(_model.Controls.Preferences with { Budget = budget, CustomGiB = null });
    }

    private void BudgetPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: decimal amount }) SaveCustomBudget(amount);
    }

    private void ApplyBudget_Click(object sender, RoutedEventArgs e) => ApplyBudget();

    private void BudgetAmount_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyBudget();
    }

    private void ApplyBudget()
    {
        if (ResourceControlPreferences.TryParseGiB(BudgetAmount.Text, UiText.Instance.Culture, out decimal amount)) SaveCustomBudget(amount);
        else
        {
            _model.Controls.ErrorKey("controls.amount.error");
            BudgetAmount.Focus();
        }
    }

    private void SaveCustomBudget(decimal amount)
    {
        if (SaveResourceControls(_model.Controls.Preferences with { Budget = MemoryBudgetKind.Custom, CustomGiB = amount }))
        {
            _editingCustom = false;
            SyncResourceControls();
        }
    }

    private void OwnerPreviewConsent_Click(object sender, RoutedEventArgs e) =>
        _model.Controls.SetOwnerPreviewConsent(OwnerPreviewConsentSwitch.IsChecked == true);

    private void ResetControls_Click(object sender, RoutedEventArgs e)
    {
        _model.Controls.SetOwnerPreviewConsent(false);
        _editingCustom = false;
        SaveResourceControls(ResourceControlPreferences.Default);
    }

    private void EmergencyDisable_Click(object sender, RoutedEventArgs e) =>
        SaveResourceControls(_model.Controls.Preferences with { Disabled = true });

    /// <summary>Settings changed the saved preferences while this window is open.</summary>
    internal void ReloadResourceControls(ResourceControlPreferences preference)
    {
        _model.Controls.Reload(preference);
        SyncResourceControls();
        _model.RefreshControls();
    }

    private bool SaveResourceControls(ResourceControlPreferences preference)
    {
        bool saved = _model.Controls.Save(preference);
        SyncResourceControls();
        _model.RefreshControls();
        return saved;
    }
}
