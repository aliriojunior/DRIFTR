using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using PokeQuad.Presentation;

namespace PokeQuad.Controls;

/// <summary>
/// A bounded sparkline drawn in <see cref="OnRender"/>: no child elements, no layout passes on update (only
/// <see cref="FrameworkPropertyMetadataOptions.AffectsRender"/>). A null value is a gap, never a zero. A gap is also
/// drawn when two samples are further apart than the monitor's interval (a missed sample). Partial points get an
/// amber marker. The points come from the monitor's bounded history only, so the chart never samples anything.
/// </summary>
public sealed class TrendChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points),
        typeof(IReadOnlyList<TrendPoint>), typeof(TrendChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum),
        typeof(double), typeof(TrendChart), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WindowSecondsProperty = DependencyProperty.Register(nameof(WindowSeconds),
        typeof(double), typeof(TrendChart), new FrameworkPropertyMetadata(ResourceManagerModel.TrendWindow.TotalSeconds, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke),
        typeof(Brush), typeof(TrendChart), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsStaleProperty = DependencyProperty.Register(nameof(IsStale),
        typeof(bool), typeof(TrendChart), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<TrendPoint>? Points { get => (IReadOnlyList<TrendPoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double WindowSeconds { get => (double)GetValue(WindowSecondsProperty); set => SetValue(WindowSecondsProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    /// <summary>Out-of-date figures: the line is dimmed and dashed so it is never read as current.</summary>
    public bool IsStale { get => (bool)GetValue(IsStaleProperty); set => SetValue(IsStaleProperty, value); }

    /// <summary>Gap threshold between consecutive samples (1.6 × the monitor's five-second interval).</summary>
    public static double GapSeconds { get; } = 8;

    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x33)), 1));
    private static readonly Brush PartialBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE9, 0xB4, 0x4C)));

    public TrendChart()
    {
        SnapsToDevicePixels = true;
        Focusable = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 2 || height <= 2) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        foreach (double fraction in new[] { 0.0, 0.5, 1.0 })
        {
            double y = Math.Round((height - 1) * fraction) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }

        IReadOnlyList<TrendPoint>? points = Points;
        if (points is null || points.Count == 0) return;
        double window = Math.Max(1, WindowSeconds), max = Maximum > 0 ? Maximum : 1;
        Point Map(TrendPoint point) => new(width - Math.Clamp(point.SecondsAgo / window, 0, 1) * (width - 4) - 2,
            height - 2 - Math.Clamp(point.Value!.Value / max, 0, 1) * (height - 4));

        var pen = new Pen(Stroke, 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (IsStale) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        if (IsStale) dc.PushOpacity(0.45);

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            TrendPoint? previous = null;
            bool open = false;
            foreach (TrendPoint point in points.OrderByDescending(point => point.SecondsAgo))
            {
                bool gap = point.Value is null || previous is null || previous.Value.Value is null
                           || previous.Value.SecondsAgo - point.SecondsAgo > GapSeconds;
                if (point.Value is not null)
                {
                    if (gap || !open) { context.BeginFigure(Map(point), false, false); open = true; }
                    else context.LineTo(Map(point), true, true);
                }
                else open = false;
                previous = point;
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);

        // Isolated points (between gaps) and partial points stay visible as dots.
        TrendPoint[] ordered = [.. points.OrderByDescending(point => point.SecondsAgo)];
        for (int i = 0; i < ordered.Length; i++)
        {
            TrendPoint point = ordered[i];
            if (point.Value is null) continue;
            bool isolated = (i == 0 || ordered[i - 1].Value is null || ordered[i - 1].SecondsAgo - point.SecondsAgo > GapSeconds)
                            && (i == ordered.Length - 1 || ordered[i + 1].Value is null || point.SecondsAgo - ordered[i + 1].SecondsAgo > GapSeconds);
            if (point.Partial) dc.DrawEllipse(PartialBrush, null, Map(point), 2.6, 2.6);
            else if (isolated) dc.DrawEllipse(Stroke, null, Map(point), 2, 2);
        }
        if (IsStale) dc.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
