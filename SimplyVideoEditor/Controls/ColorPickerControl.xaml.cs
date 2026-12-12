using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimplyVideoEditor.Controls;

/// <summary>
/// Compact HSV/RGB colour picker used by the text properties panel.
/// The selected colour is exposed as a #AARRGGBB string through <see cref="ColorHex"/>.
/// </summary>
public partial class ColorPickerControl : UserControl
{
    public static readonly DependencyProperty ColorHexProperty = DependencyProperty.Register(
        nameof(ColorHex),
        typeof(string),
        typeof(ColorPickerControl),
        new FrameworkPropertyMetadata(
            "#FFFFFFFF",
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnColorHexChanged));

    private bool _ready;
    private bool _updating;
    private bool _suppressDpSync;

    private double _hue;
    private double _saturation = 1.0;
    private double _value = 1.0;
    private byte _alpha = 255;

    public ColorPickerControl()
    {
        InitializeComponent();
        _ready = true;
        ApplyColorHex(ColorHex);
    }

    /// <summary>Colour in #AARRGGBB format. Changing it updates every control in the picker.</summary>
    public string ColorHex
    {
        get => (string)GetValue(ColorHexProperty);
        set => SetValue(ColorHexProperty, value);
    }

    private static void OnColorHexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (ColorPickerControl)d;
        if (control._ready && !control._suppressDpSync)
        {
            control.ApplyColorHex(e.NewValue as string);
        }
    }

    private void ApplyColorHex(string? hex)
    {
        if (!TryParseHex(hex, out var color))
        {
            return;
        }

        var (hue, saturation, value) = ToHsv(color);
        _hue = saturation <= 0.0001 ? _hue : hue;
        _saturation = saturation;
        _value = value;
        _alpha = color.A;

        _updating = true;
        try
        {
            UpdateUi(color, updateHexBox: !HexBox.IsKeyboardFocusWithin);
        }
        finally
        {
            _updating = false;
        }
    }

    private void CommitColor(Color color, bool recalculateHsv, bool updateHexBox)
    {
        if (!_ready)
        {
            return;
        }

        if (recalculateHsv)
        {
            var (hue, saturation, value) = ToHsv(color);
            if (saturation > 0.0001)
            {
                _hue = hue;
            }

            _saturation = saturation;
            _value = value;
        }

        _alpha = color.A;

        _updating = true;
        try
        {
            UpdateUi(color, updateHexBox);
        }
        finally
        {
            _updating = false;
        }

        _suppressDpSync = true;
        try
        {
            SetCurrentValue(ColorHexProperty, FormatHex(color));
        }
        finally
        {
            _suppressDpSync = false;
        }
    }

    private void UpdateUi(Color color, bool updateHexBox)
    {
        SvHueLayer.Fill = CreateBrush(FromHsv(_hue, 1.0, 1.0, 255));
        PreviewSwatch.Background = CreateBrush(color);

        if (updateHexBox)
        {
            SetTextIfNotFocused(HexBox, FormatHex(color));
        }

        RedSlider.Value = color.R;
        GreenSlider.Value = color.G;
        BlueSlider.Value = color.B;

        SetTextIfNotFocused(RedText, color.R.ToString(CultureInfo.InvariantCulture));
        SetTextIfNotFocused(GreenText, color.G.ToString(CultureInfo.InvariantCulture));
        SetTextIfNotFocused(BlueText, color.B.ToString(CultureInfo.InvariantCulture));

        UpdateCursors();
    }

    private void UpdateCursors()
    {
        if (!_ready)
        {
            return;
        }

        double squareWidth = SvSquare.ActualWidth;
        double squareHeight = SvSquare.ActualHeight;
        if (squareWidth > 0.0 && squareHeight > 0.0)
        {
            Canvas.SetLeft(SvCursor, _saturation * squareWidth - SvCursor.Width / 2.0);
            Canvas.SetTop(SvCursor, (1.0 - _value) * squareHeight - SvCursor.Height / 2.0);
        }

        double hueWidth = HueBar.ActualWidth;
        double hueHeight = HueBar.ActualHeight;
        if (hueWidth > 0.0 && hueHeight > 0.0)
        {
            HueCursor.Width = hueWidth;
            Canvas.SetLeft(HueCursor, 0.0);
            Canvas.SetTop(HueCursor, _hue / 360.0 * hueHeight - HueCursor.Height / 2.0);
        }
    }

    private void OnPickerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCursors();
    }

    private void OnSvMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        SvSquare.CaptureMouse();
        UpdateSaturationValue(e.GetPosition(SvSquare));
        e.Handled = true;
    }

    private void OnSvMouseMove(object sender, MouseEventArgs e)
    {
        if (!SvSquare.IsMouseCaptured)
        {
            return;
        }

        UpdateSaturationValue(e.GetPosition(SvSquare));
        e.Handled = true;
    }

    private void OnSvMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (SvSquare.IsMouseCaptured)
        {
            SvSquare.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void UpdateSaturationValue(Point point)
    {
        double width = SvSquare.ActualWidth;
        double height = SvSquare.ActualHeight;
        if (width <= 0.0 || height <= 0.0)
        {
            return;
        }

        _saturation = Math.Clamp(point.X / width, 0.0, 1.0);
        _value = Math.Clamp(1.0 - point.Y / height, 0.0, 1.0);

        var color = FromHsv(_hue, _saturation, _value, _alpha);
        CommitColor(color, recalculateHsv: false, updateHexBox: true);
    }

    private void OnHueMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        HueBar.CaptureMouse();
        UpdateHue(e.GetPosition(HueBar));
        e.Handled = true;
    }

    private void OnHueMouseMove(object sender, MouseEventArgs e)
    {
        if (!HueBar.IsMouseCaptured)
        {
            return;
        }

        UpdateHue(e.GetPosition(HueBar));
        e.Handled = true;
    }

    private void OnHueMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (HueBar.IsMouseCaptured)
        {
            HueBar.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void UpdateHue(Point point)
    {
        double height = HueBar.ActualHeight;
        if (height <= 0.0)
        {
            return;
        }

        _hue = Math.Clamp(point.Y / height, 0.0, 1.0) * 360.0;

        var color = FromHsv(_hue, _saturation, _value, _alpha);
        CommitColor(color, recalculateHsv: false, updateHexBox: true);
    }

    private void OnRgbSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _updating)
        {
            return;
        }

        CommitColor(
            Color.FromArgb(
                _alpha,
                (byte)Math.Round(RedSlider.Value),
                (byte)Math.Round(GreenSlider.Value),
                (byte)Math.Round(BlueSlider.Value)),
            recalculateHsv: true,
            updateHexBox: true);
    }

    private void OnRgbTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _updating || sender is not TextBox box)
        {
            return;
        }

        if (!byte.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return;
        }

        byte r = (byte)Math.Round(RedSlider.Value);
        byte g = (byte)Math.Round(GreenSlider.Value);
        byte b = (byte)Math.Round(BlueSlider.Value);

        switch (box.Tag as string)
        {
            case "R":
                r = value;
                break;
            case "G":
                g = value;
                break;
            case "B":
                b = value;
                break;
        }

        CommitColor(Color.FromArgb(_alpha, r, g, b), recalculateHsv: true, updateHexBox: true);
    }

    private void OnRgbLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        byte value = (box.Tag as string) switch
        {
            "R" => (byte)Math.Round(RedSlider.Value),
            "G" => (byte)Math.Round(GreenSlider.Value),
            "B" => (byte)Math.Round(BlueSlider.Value),
            _ => 0
        };

        _updating = true;
        try
        {
            SetTextIfNotFocused(box, value.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            _updating = false;
        }
    }

    private void OnHexTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _updating)
        {
            return;
        }

        if (TryParseHex(HexBox.Text, out var color))
        {
            CommitColor(color, recalculateHsv: true, updateHexBox: false);
        }
    }

    private void OnHexLostFocus(object sender, RoutedEventArgs e)
    {
        if (!TryParseHex(HexBox.Text, out var color))
        {
            return;
        }

        _updating = true;
        try
        {
            SetTextIfNotFocused(HexBox, FormatHex(color));
        }
        finally
        {
            _updating = false;
        }
    }

    private static void SetTextIfNotFocused(TextBox box, string text)
    {
        if (!box.IsKeyboardFocusWithin && box.Text != text)
        {
            box.Text = text;
        }
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string FormatHex(Color color)
    {
        return $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private static bool TryParseHex(string? text, out Color color)
    {
        color = Colors.White;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (value.Length == 6)
        {
            value = "FF" + value;
        }

        if (value.Length != 8)
        {
            return false;
        }

        if (!byte.TryParse(value.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a) ||
            !byte.TryParse(value.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(value.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(value.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        color = Color.FromArgb(a, r, g, b);
        return true;
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        double hue = 0.0;
        if (delta > 0.000001)
        {
            if (max == r)
            {
                hue = 60.0 * (((g - b) / delta) % 6.0);
            }
            else if (max == g)
            {
                hue = 60.0 * ((b - r) / delta + 2.0);
            }
            else
            {
                hue = 60.0 * ((r - g) / delta + 4.0);
            }
        }

        if (hue < 0.0)
        {
            hue += 360.0;
        }

        double saturation = max <= 0.0 ? 0.0 : delta / max;
        return (hue, saturation, max);
    }

    private static Color FromHsv(double hue, double saturation, double value, byte alpha)
    {
        hue = (hue % 360.0 + 360.0) % 360.0;
        saturation = Math.Clamp(saturation, 0.0, 1.0);
        value = Math.Clamp(value, 0.0, 1.0);

        double c = value * saturation;
        double x = c * (1.0 - Math.Abs(hue / 60.0 % 2.0 - 1.0));
        double m = value - c;

        (double r, double g, double b) = hue switch
        {
            < 60.0 => (c, x, 0.0),
            < 120.0 => (x, c, 0.0),
            < 180.0 => (0.0, c, x),
            < 240.0 => (0.0, x, c),
            < 300.0 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        byte red = (byte)Math.Round(Math.Clamp((r + m) * 255.0, 0.0, 255.0));
        byte green = (byte)Math.Round(Math.Clamp((g + m) * 255.0, 0.0, 255.0));
        byte blue = (byte)Math.Round(Math.Clamp((b + m) * 255.0, 0.0, 255.0));

        return Color.FromArgb(alpha, red, green, blue);
    }
}
