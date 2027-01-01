using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SimplyVideoEditor.Controls;

/// <summary>
/// Compact vertical stereo VU meter (L / R) drawn with a green-to-yellow-to-red gradient
/// and a logarithmic dB scale. Levels are normalized 0.0..1.0 peaks from the playback service.
/// </summary>
public sealed class VuMeterControl : FrameworkElement
{
    public static readonly DependencyProperty LeftLevelProperty = DependencyProperty.Register(
        nameof(LeftLevel),
        typeof(double),
        typeof(VuMeterControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RightLevelProperty = DependencyProperty.Register(
        nameof(RightLevel),
        typeof(double),
        typeof(VuMeterControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double MinDb = -60.0;
    private const double ChannelFontSize = 8.0;
    private const double LabelFontSize = 6.5;
    private const double MeterTop = 16.0;
    private const double BottomMargin = 3.0;
    private const double LabelsWidth = 13.0;
    private const double BarGap = 2.0;

    private static readonly double[] TickDb = { 0.0, -6.0, -12.0, -24.0, -48.0 };

    private static readonly Typeface ChannelTypeface = new(
        new FontFamily("Segoe UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Typeface LabelTypeface = new("Segoe UI");

    private static readonly Brush BarBackgroundBrush = CreateSolidBrush(0x1E, 0x1E, 0x1E);
    private static readonly Brush LabelBrush = CreateSolidBrush(0xB4, 0xB4, 0xB4);
    private static readonly Brush ChannelBrush = CreateSolidBrush(0xE0, 0xE0, 0xE0);
    private static readonly Pen TickPen = CreatePen(0x5A, 0x5A, 0x5A, 1.0);
    private static readonly Brush LevelBrush = CreateLevelBrush();

    public double LeftLevel
    {
        get => (double)GetValue(LeftLevelProperty);
        set => SetValue(LeftLevelProperty, value);
    }

    public double RightLevel
    {
        get => (double)GetValue(RightLevelProperty);
        set => SetValue(RightLevelProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0.0 || height <= 0.0)
        {
            return;
        }

        double meterHeight = height - MeterTop - BottomMargin;
        if (meterHeight <= 2.0)
        {
            return;
        }

        double barsWidth = Math.Max(4.0, width - LabelsWidth);
        double barWidth = Math.Max(2.0, (barsWidth - BarGap) / 2.0);
        double leftBarX = 0.0;
        double rightBarX = leftBarX + barWidth + BarGap;

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawChannelLabel(drawingContext, "L", leftBarX, barWidth, pixelsPerDip);
        DrawChannelLabel(drawingContext, "R", rightBarX, barWidth, pixelsPerDip);

        DrawBar(drawingContext, leftBarX, MeterTop, barWidth, meterHeight, LeftLevel);
        DrawBar(drawingContext, rightBarX, MeterTop, barWidth, meterHeight, RightLevel);

        double barsRight = rightBarX + barWidth;
        double tickStart = barsRight + 0.5;
        double tickEnd = Math.Min(width, tickStart + 1.5);
        double labelX = Math.Min(width, tickEnd + 0.5);

        foreach (double db in TickDb)
        {
            double normalized = (db - MinDb) / -MinDb;
            double y = MeterTop + (1.0 - normalized) * meterHeight;
            drawingContext.DrawLine(TickPen, new Point(tickStart, y), new Point(tickEnd, y));

            string text = db == 0.0 ? "0" : db.ToString("0", CultureInfo.InvariantCulture);
            var label = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                LabelFontSize,
                LabelBrush,
                pixelsPerDip);

            if (width - labelX <= 0.0)
            {
                continue;
            }

            double textY = Math.Clamp(y - label.Height / 2.0, 0.0, Math.Max(0.0, height - label.Height));
            drawingContext.DrawText(label, new Point(labelX, textY));
        }
    }

    private static void DrawChannelLabel(
        DrawingContext drawingContext,
        string text,
        double barX,
        double barWidth,
        double pixelsPerDip)
    {
        var label = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            ChannelTypeface,
            ChannelFontSize,
            ChannelBrush,
            pixelsPerDip);

        double x = barX + (barWidth - label.Width) / 2.0;
        drawingContext.DrawText(label, new Point(x, 0.0));
    }

    private static void DrawBar(
        DrawingContext drawingContext,
        double x,
        double top,
        double width,
        double height,
        double level)
    {
        var barRect = new Rect(x, top, width, height);
        drawingContext.DrawRoundedRectangle(BarBackgroundBrush, null, barRect, 1.5, 1.5);

        double normalized = AmplitudeToNormalized(level);
        double fillHeight = height * normalized;
        if (fillHeight <= 0.25)
        {
            return;
        }

        var fillRect = new Rect(x, top + height - fillHeight, width, fillHeight);
        drawingContext.PushClip(new RectangleGeometry(fillRect));
        drawingContext.DrawRectangle(LevelBrush, null, barRect);
        drawingContext.Pop();
    }

    private static double AmplitudeToNormalized(double amplitude)
    {
        if (double.IsNaN(amplitude) || amplitude <= 0.001)
        {
            return 0.0;
        }

        double clamped = Math.Min(1.0, Math.Max(0.0, amplitude));
        double db = 20.0 * Math.Log10(clamped);
        return Math.Clamp((db - MinDb) / -MinDb, 0.0, 1.0);
    }

    private static SolidColorBrush CreateSolidBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen CreatePen(byte r, byte g, byte b, double thickness)
    {
        var pen = new Pen(CreateSolidBrush(r, g, b), thickness);
        pen.Freeze();
        return pen;
    }

    private static LinearGradientBrush CreateLevelBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 1),
            EndPoint = new Point(0, 0)
        };

        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x22, 0xC5, 0x5E), 0.00));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x4A, 0xDE, 0x80), 0.50));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xA3, 0xE6, 0x35), 0.70));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFA, 0xCC, 0x15), 0.80));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFB, 0x92, 0x3C), 0.90));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xEF, 0x44, 0x44), 1.00));
        brush.Freeze();
        return brush;
    }
}
