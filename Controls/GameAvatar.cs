using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PokeQuad.Presentation;

namespace PokeQuad.Controls;

/// <summary>
/// A game's identity tile: its monogram on the game colour (the Phase 4A look). It is prepared for a future,
/// user-chosen local icon (<see cref="IconPath"/>): only an absolute local .png or .ico file is ever read
/// (<see cref="GameIdentity.IsAllowedLocalIcon"/>), never a URL, network share or favicon, and anything that
/// cannot be read falls back to the monogram. Nothing sets <see cref="IconPath"/> yet; the library schema is
/// unchanged.
/// </summary>
public sealed class GameAvatar : Border
{
    public static readonly DependencyProperty InitialsProperty = DependencyProperty.Register(
        nameof(Initials), typeof(string), typeof(GameAvatar), new PropertyMetadata("?", (d, _) => ((GameAvatar)d).Render()));
    public static readonly DependencyProperty ColorIndexProperty = DependencyProperty.Register(
        nameof(ColorIndex), typeof(int), typeof(GameAvatar), new PropertyMetadata(0, (d, _) => ((GameAvatar)d).Render()));
    public static readonly DependencyProperty IconPathProperty = DependencyProperty.Register(
        nameof(IconPath), typeof(string), typeof(GameAvatar), new PropertyMetadata(null, (d, _) => ((GameAvatar)d).Render()));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(GameAvatar), new PropertyMetadata(26.0, (d, _) => ((GameAvatar)d).Render()));

    private readonly TextBlock _monogram = new()
    {
        FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    public GameAvatar()
    {
        BorderThickness = new Thickness(1);
        SnapsToDevicePixels = true;
        Focusable = false;
        Render();
    }

    public string Initials { get => (string)GetValue(InitialsProperty); set => SetValue(InitialsProperty, value); }
    public int ColorIndex { get => (int)GetValue(ColorIndexProperty); set => SetValue(ColorIndexProperty, value); }
    /// <summary>Reserved for a future local icon. Null or rejected paths show the monogram.</summary>
    public string? IconPath { get => (string?)GetValue(IconPathProperty); set => SetValue(IconPathProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// <summary>True when a local icon is shown instead of the monogram.</summary>
    public bool ShowsIcon => Child is Image;

    private void Render()
    {
        double size = Math.Max(12, Size);
        Width = Height = size;
        CornerRadius = new CornerRadius(Math.Round(size * 0.27));
        var color = (SolidColorBrush)GameColorConverter.For(ColorIndex);
        BorderBrush = color;
        Background = (Brush)new GameSubtleColorConverter().Convert(ColorIndex, typeof(Brush), null!, System.Globalization.CultureInfo.InvariantCulture);
        ImageSource? icon = TryLoadIcon(IconPath, size);
        if (icon is not null)
        {
            Child = new Image { Source = icon, Stretch = Stretch.Uniform, Margin = new Thickness(size * 0.12) };
            return;
        }
        _monogram.Text = string.IsNullOrWhiteSpace(Initials) ? "?" : Initials;
        _monogram.FontSize = Math.Round(size * 0.4, 1);
        _monogram.Foreground = color;
        Child = _monogram;
    }

    /// <summary>Reads an allowed local icon once into memory (no file lock, no network). Any failure: null.</summary>
    private static ImageSource? TryLoadIcon(string? path, double size)
    {
        if (!GameIdentity.IsAllowedLocalIcon(path) || !File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = (int)Math.Ceiling(size * 2);
            bitmap.UriSource = new Uri(Path.GetFullPath(path!), UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or UnauthorizedAccessException or
                                              ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
