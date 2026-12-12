namespace SimplyVideoEditor.Models;

/// <summary>Quality profile chosen in the export dialog.</summary>
public enum ExportQuality
{
    High,
    Standard,
    Economy
}

/// <summary>Whether the video bitrate is derived from the resolution or set by the user.</summary>
public enum ExportBitrateMode
{
    Auto,
    Custom
}

/// <summary>Video encoder used by the export pipeline.</summary>
public enum ExportEncoder
{
    LibX264,
    Nvenc
}

/// <summary>
/// Immutable export configuration: frame size, frame rate, quality profile,
/// bitrate mode and the preferred hardware/software encoder.
/// </summary>
public sealed class ExportSettings
{
    public int Width { get; init; } = 1920;

    public int Height { get; init; } = 1080;

    public double Fps { get; init; } = 30.0;

    public ExportQuality Quality { get; init; } = ExportQuality.High;

    public ExportBitrateMode BitrateMode { get; init; } = ExportBitrateMode.Auto;

    /// <summary>Custom bitrate in megabits per second (used only in Custom mode).</summary>
    public double CustomBitrateMbps { get; init; } = 12.0;

    public ExportEncoder Encoder { get; init; } = ExportEncoder.LibX264;

    /// <summary>Bitrate actually passed to the encoder, in megabits per second.</summary>
    public double EffectiveBitrateMbps => BitrateMode == ExportBitrateMode.Custom
        ? Math.Clamp(CustomBitrateMbps, 1.0, 100.0)
        : CalculateAutoBitrate(Width, Height, Fps, Quality);

    /// <summary>Rough output size in megabytes, including the 192 kbit/s AAC audio track.</summary>
    public double EstimatedSizeMb(TimeSpan duration)
    {
        double seconds = Math.Max(0.0, duration.TotalSeconds);
        return (EffectiveBitrateMbps + 0.192) * seconds / 8.0;
    }

    /// <summary>
    /// Automatic bitrate is based on the 1080p30 reference values
    /// (High 12, Standard 8, Economy 4 Mbit/s) scaled by pixel count and frame rate.
    /// </summary>
    public static double CalculateAutoBitrate(int width, int height, double fps, ExportQuality quality)
    {
        double referenceMbps = quality switch
        {
            ExportQuality.High => 12.0,
            ExportQuality.Standard => 8.0,
            _ => 4.0
        };

        double pixels = Math.Max(1, width) * (double)Math.Max(1, height);
        double pixelFactor = pixels / (1920.0 * 1080.0);
        double fpsFactor = Math.Max(1.0, fps) / 30.0;

        return Math.Clamp(referenceMbps * pixelFactor * fpsFactor, 0.5, 100.0);
    }
}
