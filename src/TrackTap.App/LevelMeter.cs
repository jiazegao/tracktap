using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TrackTap.App;

/// <summary>
/// A two-channel peak meter in dBFS from −60 to 0: green, then amber above −12 dB and red above −3 dB, with a
/// held-peak line per channel and a scale underneath.
/// </summary>
public sealed class LevelMeter : FrameworkElement
{
    public const double FloorDb = -60;

    private static readonly double[] Ticks = [-60, -48, -36, -24, -12, -6, -3, 0];

    public static readonly DependencyProperty LeftDbProperty = Register(nameof(LeftDb));
    public static readonly DependencyProperty RightDbProperty = Register(nameof(RightDb));
    public static readonly DependencyProperty LeftPeakDbProperty = Register(nameof(LeftPeakDb));
    public static readonly DependencyProperty RightPeakDbProperty = Register(nameof(RightPeakDb));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(LevelMeter), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Track = Frozen(Color.FromArgb(0x40, 0x80, 0x80, 0x80));
    private static readonly Pen PeakPen = FrozenPen(Color.FromRgb(0xFF, 0xFF, 0xFF), 2);
    private LinearGradientBrush? _fill;
    private double _fillWidth;

    public double LeftDb { get => (double)GetValue(LeftDbProperty); set => SetValue(LeftDbProperty, value); }
    public double RightDb { get => (double)GetValue(RightDbProperty); set => SetValue(RightDbProperty, value); }
    public double LeftPeakDb { get => (double)GetValue(LeftPeakDbProperty); set => SetValue(LeftPeakDbProperty, value); }
    public double RightPeakDb { get => (double)GetValue(RightPeakDbProperty); set => SetValue(RightPeakDbProperty, value); }

    /// <summary>The scale's text colour; bind it to the window's foreground so it suits light and dark themes.</summary>
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width, 46);

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, scaleHeight = 16, gap = 4;
        double barHeight = Math.Max(4, (ActualHeight - scaleHeight - gap) / 2);
        var fill = Fill(width);
        DrawBar(dc, 0, barHeight, width, LeftDb, LeftPeakDb, fill);
        DrawBar(dc, barHeight + gap, barHeight, width, RightDb, RightPeakDb, fill);

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double top = 2 * barHeight + gap + 2;
        foreach (double db in Ticks)
        {
            var text = new FormattedText(db.ToString("0", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 10, Foreground, pixelsPerDip);
            double x = X(db, width) - text.Width / 2;
            dc.DrawText(text, new Point(Math.Clamp(x, 0, Math.Max(0, width - text.Width)), top));
        }
    }

    private static void DrawBar(DrawingContext dc, double top, double height, double width, double db, double peakDb, Brush fill)
    {
        dc.DrawRoundedRectangle(Track, null, new Rect(0, top, width, height), 2, 2);
        double x = X(db, width);
        if (x > 0) dc.DrawRoundedRectangle(fill, null, new Rect(0, top, x, height), 2, 2);
        double peak = X(peakDb, width);
        if (peak > 1) dc.DrawLine(PeakPen, new Point(peak - 1, top), new Point(peak - 1, top + height));
    }

    private static double X(double db, double width) =>
        double.IsNaN(db) ? 0 : Math.Clamp((db - FloorDb) / -FloorDb, 0, 1) * width;

    /// <summary>One gradient across the whole width, so a bar's colour shows its level wherever it ends.</summary>
    private LinearGradientBrush Fill(double width)
    {
        if (_fill is not null && Math.Abs(_fillWidth - width) < 0.5) return _fill;
        double amber = (-12 - FloorDb) / -FloorDb, red = (-3 - FloorDb) / -FloorDb;
        _fill = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(Math.Max(1, width), 0),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x2E, 0xB8, 0x5C), 0),
                new GradientStop(Color.FromRgb(0x2E, 0xB8, 0x5C), amber - 0.02),
                new GradientStop(Color.FromRgb(0xF5, 0xB0, 0x2A), amber + 0.02),
                new GradientStop(Color.FromRgb(0xF5, 0xB0, 0x2A), red - 0.01),
                new GradientStop(Color.FromRgb(0xE5, 0x39, 0x35), red + 0.01),
                new GradientStop(Color.FromRgb(0xE5, 0x39, 0x35), 1),
            },
        };
        _fill.Freeze();
        _fillWidth = width;
        return _fill;
    }

    private static DependencyProperty Register(string name) => DependencyProperty.Register(
        name, typeof(double), typeof(LevelMeter), new FrameworkPropertyMetadata(FloorDb, FrameworkPropertyMetadataOptions.AffectsRender));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(Frozen(color), thickness);
        pen.Freeze();
        return pen;
    }
}
