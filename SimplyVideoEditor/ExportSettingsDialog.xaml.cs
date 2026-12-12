using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor;

/// <summary>
/// Compact dark-theme dialog that collects MP4 export settings and asks for the
/// destination file. The estimate (bitrate + approximate size) updates live.
/// </summary>
public partial class ExportSettingsDialog : Window
{
    private readonly TimeSpan _projectDuration;
    private bool _ready;
    private bool _updating;

    public ExportSettings? SelectedSettings { get; private set; }

    public string? SelectedFilePath { get; private set; }

    public ExportSettingsDialog(TimeSpan projectDuration)
    {
        _projectDuration = projectDuration;
        InitializeComponent();

        _ready = true;
        SetCustomBitrate(Math.Clamp(Math.Round(GetAutoBitrate()), 1.0, 100.0));
        UpdateState();
    }

    private void OnSettingsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        UpdateState();
    }

    private void OnBitrateModeChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        if (CustomBitrateRadio.IsChecked == true)
        {
            SetCustomBitrate(Math.Clamp(Math.Round(GetAutoBitrate()), 1.0, 100.0));
        }

        UpdateState();
    }

    private void OnBitrateSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _updating)
        {
            return;
        }

        _updating = true;
        try
        {
            BitrateBox.Text = Math.Round(BitrateSlider.Value).ToString("0", CultureInfo.InvariantCulture);
        }
        finally
        {
            _updating = false;
        }

        UpdateEstimate();
    }

    private void OnBitrateTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _updating)
        {
            return;
        }

        if (!TryParseBitrate(BitrateBox.Text, out double value))
        {
            return;
        }

        _updating = true;
        try
        {
            BitrateSlider.Value = value;
        }
        finally
        {
            _updating = false;
        }

        UpdateEstimate();
    }

    private void OnBitrateLostFocus(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        SetCustomBitrate(GetCustomBitrate());
    }

    private void OnRenderClick(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var settings = BuildSettings();

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить видео",
            Filter = "MP4 видео (*.mp4)|*.mp4|Все файлы|*.*",
            DefaultExt = ".mp4",
            AddExtension = true,
            FileName = "video.mp4",
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SelectedSettings = settings;
        SelectedFilePath = dialog.FileName;
        DialogResult = true;
    }

    private void UpdateState()
    {
        if (!_ready)
        {
            return;
        }

        bool custom = CustomBitrateRadio.IsChecked == true;
        CustomBitratePanel.IsEnabled = custom;
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        if (!_ready)
        {
            return;
        }

        var settings = BuildSettings();
        double bitrate = settings.EffectiveBitrateMbps;
        double size = settings.EstimatedSizeMb(_projectDuration);

        EstimateText.Text =
            $"Итоговый битрейт: {bitrate.ToString("0.0", CultureInfo.CurrentCulture)} Мбит/с" +
            $"   •   Примерный размер: {size.ToString("0.0", CultureInfo.CurrentCulture)} МБ";
    }

    private void SetCustomBitrate(double value)
    {
        value = Math.Clamp(value, 1.0, 100.0);

        _updating = true;
        try
        {
            BitrateSlider.Value = value;
            BitrateBox.Text = value.ToString("0.#", CultureInfo.InvariantCulture);
        }
        finally
        {
            _updating = false;
        }

        UpdateEstimate();
    }

    private double GetCustomBitrate()
    {
        return TryParseBitrate(BitrateBox.Text, out double value) && value >= 1.0 && value <= 100.0
            ? value
            : Math.Clamp(BitrateSlider.Value, 1.0, 100.0);
    }

    private static bool TryParseBitrate(string? text, out double value)
    {
        value = 0.0;
        string normalized = (text ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            return false;
        }

        value = Math.Clamp(parsed, 1.0, 100.0);
        return true;
    }

    private double GetAutoBitrate()
    {
        var (width, height) = GetResolution();
        return ExportSettings.CalculateAutoBitrate(width, height, GetFps(), GetQuality());
    }

    private ExportSettings BuildSettings()
    {
        var (width, height) = GetResolution();
        double customBitrate = GetCustomBitrate();

        return new ExportSettings
        {
            Width = width,
            Height = height,
            Fps = GetFps(),
            Quality = GetQuality(),
            BitrateMode = CustomBitrateRadio.IsChecked == true
                ? ExportBitrateMode.Custom
                : ExportBitrateMode.Auto,
            CustomBitrateMbps = customBitrate,
            Encoder = GetEncoder()
        };
    }

    private (int Width, int Height) GetResolution()
    {
        string tag = (ResolutionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "1920x1080";
        var parts = tag.Split('x');

        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
        {
            return (width, height);
        }

        return (1920, 1080);
    }

    private double GetFps()
    {
        string tag = (FpsCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "30";
        return double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps)
            ? fps
            : 30.0;
    }

    private ExportQuality GetQuality()
    {
        string tag = (QualityCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "High";
        return Enum.TryParse(tag, ignoreCase: true, out ExportQuality quality)
            ? quality
            : ExportQuality.High;
    }

    private ExportEncoder GetEncoder()
    {
        string tag = (EncoderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "libx264";
        return string.Equals(tag, "h264_nvenc", StringComparison.OrdinalIgnoreCase)
            ? ExportEncoder.Nvenc
            : ExportEncoder.LibX264;
    }
}
