using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using PokeQuad.Presentation;
using PokeQuad.Resources;

namespace PokeQuad.Controls;

/// <summary>Measurement quality colour. It always accompanies a text label, never replaces it.</summary>
public sealed class QualityBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ResourceQuality.Complete => Resource("Brush.Positive"),
        ResourceQuality.Partial => Resource("Brush.Warning"),
        _ => Resource("Brush.TextTertiary")
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    internal static object Resource(string key) => Application.Current?.TryFindResource(key) ?? Brushes.Gray;
}

/// <summary>Windows memory pressure colour (with its text and glyph beside it). Unknown is neutral, never green.</summary>
public sealed class PressureBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ResourcePressureState.Normal => QualityBrushConverter.Resource("Brush.Positive"),
        ResourcePressureState.Elevated => QualityBrushConverter.Resource("Brush.Warning"),
        ResourcePressureState.High => QualityBrushConverter.Resource("Brush.Error"),
        _ => QualityBrushConverter.Resource("Brush.TextTertiary")
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Glyph that pairs with the pressure colour, so the state is not conveyed by colour alone.</summary>
public sealed class PressureGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ResourcePressureState.Normal => "",    // check mark
        ResourcePressureState.Elevated => "",  // warning
        ResourcePressureState.High => "",      // error badge
        _ => ""                                // unknown
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Accounts that are not running (starting, stopping, failed) are dimmed and labelled; running ones are not.</summary>
public sealed class RunningOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? 1.0 : 0.62;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Current incidents use the error colour; historical ones are neutral (they are not current failures).</summary>
public sealed class IncidentBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        QualityBrushConverter.Resource(value is true ? "Brush.Error" : "Brush.TextTertiary");
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
