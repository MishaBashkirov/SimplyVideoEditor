using SkiaSharp;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Composites all active clips of the project into a single frame of the project size.
/// </summary>
public sealed class FrameCompositorService : IDisposable
{
    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear);

    /// <summary>Luminance-preserving colour matrix used by the black-and-white effect.</summary>
    private static readonly float[] GrayscaleColorMatrix =
    {
        0.2126f, 0.7152f, 0.0722f, 0f, 0f,
        0.2126f, 0.7152f, 0.0722f, 0f, 0f,
        0.2126f, 0.7152f, 0.0722f, 0f, 0f,
        0f, 0f, 0f, 1f, 0f
    };

    private readonly VideoDecoderService _decoder;
    private readonly bool _ownsDecoder;
    private bool _disposed;

    public FrameCompositorService(VideoDecoderService? decoder = null)
    {
        _decoder = decoder ?? new VideoDecoderService();
        _ownsDecoder = decoder is null;
    }

    /// <summary>
    /// Renders the project frame at <paramref name="currentTime"/>.
    /// The caller owns the returned bitmap and must dispose it.
    /// </summary>
    public SKBitmap RenderFrame(EditorProject project, TimeSpan currentTime)
    {
        ArgumentNullException.ThrowIfNull(project);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int width = Math.Max(1, project.Width);
        int height = Math.Max(1, project.Height);

        // The composition surface is always created in physical project pixels
        // (1920x1080 by default). No WPF/DirectX DPI matrix is applied here, so the
        // frame size never depends on the screen scale factor (100/125/150%).
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);

        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Black);
            DrawFrame(canvas, project, currentTime);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>Draws the project frame onto an existing canvas (for example an SKElement paint surface).</summary>
    public void DrawFrame(SKCanvas canvas, EditorProject project, TimeSpan currentTime)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(project);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int width = Math.Max(1, project.Width);
        int height = Math.Max(1, project.Height);
        var textClips = new List<(TextClip Clip, double Alpha)>();

        // Bottom layer first, top layer last.
        foreach (var track in project.Tracks.OrderBy(t => t.LayerIndex))
        {
            foreach (var clip in track.Clips.OrderBy(c => c.StartTime))
            {
                if (!IsActive(clip, currentTime))
                {
                    continue;
                }

                double alpha = CalculateAlpha(clip, currentTime);
                if (alpha <= 0.001)
                {
                    continue;
                }

                if (clip is TextClip textClip)
                {
                    textClips.Add((textClip, alpha));
                    continue;
                }

                if (clip is AudioClip)
                {
                    continue;
                }

                DrawVisualClip(canvas, clip, currentTime, alpha, width, height);
            }
        }

        // Text is always rendered on top of the video for readability.
        foreach (var (clip, alpha) in textClips)
        {
            DrawTextClip(canvas, clip, alpha, width, height);
        }
    }

    /// <summary>
    /// Resulting opacity of a clip, combining its Opacity with fade-in and fade-out progress.
    /// </summary>
    public static double CalculateAlpha(TimelineClip clip, TimeSpan currentTime)
    {
        ArgumentNullException.ThrowIfNull(clip);

        double alpha = clip.Opacity;
        var localTime = currentTime - clip.StartTime;

        if (clip.FadeInDuration > TimeSpan.Zero && localTime < clip.FadeInDuration)
        {
            alpha *= Math.Clamp(localTime.TotalSeconds / clip.FadeInDuration.TotalSeconds, 0.0, 1.0);
        }

        var timeToEnd = clip.EndTime - currentTime;
        if (clip.FadeOutDuration > TimeSpan.Zero && timeToEnd < clip.FadeOutDuration)
        {
            alpha *= Math.Clamp(timeToEnd.TotalSeconds / clip.FadeOutDuration.TotalSeconds, 0.0, 1.0);
        }

        return Math.Clamp(alpha, 0.0, 1.0);
    }

    private static bool IsActive(TimelineClip clip, TimeSpan currentTime)
    {
        return clip.Duration > TimeSpan.Zero &&
               currentTime >= clip.StartTime &&
               currentTime < clip.EndTime;
    }

    private void DrawVisualClip(
        SKCanvas canvas,
        TimelineClip clip,
        TimeSpan currentTime,
        double alpha,
        int projectWidth,
        int projectHeight)
    {
        if (string.IsNullOrWhiteSpace(clip.FilePath))
        {
            return;
        }

        var localTime = currentTime - clip.StartTime;
        var sourceTime = clip.SourceOffset + localTime;

        using var frame = _decoder.GetFrameAtTime(clip.FilePath, sourceTime);
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return;
        }

        double scaleX = 1.0;
        double scaleY = 1.0;
        double offsetX = 0.0;
        double offsetY = 0.0;

        if (clip is VideoClip visual)
        {
            scaleX = visual.ScaleX;
            scaleY = visual.ScaleY;
            offsetX = visual.OffsetX;
            offsetY = visual.OffsetY;
        }

        var destination = CalculateTransformRect(
            frame.Width,
            frame.Height,
            projectWidth,
            projectHeight,
            scaleX,
            scaleY,
            offsetX,
            offsetY);
        byte alphaByte = (byte)Math.Clamp(alpha * 255.0, 0, 255);

        using var colorFilter = clip is VideoClip { IsGrayscale: true }
            ? SKColorFilter.CreateColorMatrix(GrayscaleColorMatrix)
            : null;

        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(255, 255, 255, alphaByte),
            ColorFilter = colorFilter
        };

        canvas.DrawBitmap(frame, destination, Sampling, paint);
    }

    private static void DrawTextClip(SKCanvas canvas, TextClip clip, double alpha, int width, int height)
    {
        if (string.IsNullOrEmpty(clip.Text))
        {
            return;
        }

        var lines = clip.Text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n');

        float fontSize = (float)Math.Max(1.0, clip.FontSize);
        using var font = new SKFont(SKTypeface.Default, fontSize)
        {
            Edging = SKFontEdging.Antialias
        };

        var color = ParseColor(clip.TextColorHex, SKColors.White);
        byte fillAlpha = (byte)Math.Clamp(color.Alpha * alpha, 0, 255);
        byte strokeAlpha = (byte)Math.Clamp(220.0 * alpha, 0, 255);

        using var fillPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = new SKColor(color.Red, color.Green, color.Blue, fillAlpha)
        };

        using var strokePaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, fontSize / 12f),
            StrokeJoin = SKStrokeJoin.Round,
            Color = new SKColor(0, 0, 0, strokeAlpha)
        };

        float centerX = (float)(clip.PositionX * width);
        float centerY = (float)(clip.PositionY * height);
        float lineHeight = fontSize * 1.2f;
        float blockHeight = lineHeight * lines.Length;
        float blockTop = centerY - blockHeight / 2f;

        var metrics = font.Metrics;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            float lineCenterY = blockTop + i * lineHeight + lineHeight / 2f;
            float baseline = lineCenterY - (metrics.Ascent + metrics.Descent) / 2f;

            canvas.DrawText(line, centerX, baseline, SKTextAlign.Center, font, strokePaint);
            canvas.DrawText(line, centerX, baseline, SKTextAlign.Center, font, fillPaint);
        }
    }

    /// <summary>
    /// Fits a source frame into the target frame while preserving its aspect ratio
    /// (contain). A source that already matches the target aspect ratio receives the
    /// exact target rectangle, so 1920x1080 into 1920x1080 is a pixel-exact copy
    /// without letterboxing or resampling.
    /// </summary>
    public static SKRect CalculateFitRect(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        int width = Math.Max(1, targetWidth);
        int height = Math.Max(1, targetHeight);

        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return new SKRect(0, 0, width, height);
        }

        float scale = Math.Min(width / (float)sourceWidth, height / (float)sourceHeight);
        float drawWidth = sourceWidth * scale;
        float drawHeight = sourceHeight * scale;

        // Float rounding can leave a fraction of a pixel; snap to the full frame when
        // the aspect ratios match so there are no invisible 1-pixel black borders.
        if (Math.Abs(drawWidth - width) <= 0.001f && Math.Abs(drawHeight - height) <= 0.001f)
        {
            return new SKRect(0, 0, width, height);
        }

        float left = (width - drawWidth) / 2f;
        float top = (height - drawHeight) / 2f;
        return new SKRect(left, top, left + drawWidth, top + drawHeight);
    }

    /// <summary>
    /// Applies the picture-in-picture transform to the fit rectangle: the frame is scaled
    /// independently on each axis around its centre and then shifted by a normalized offset
    /// (1.0 = one full frame width/height). Scale 1.0 and zero offsets reproduce
    /// <see cref="CalculateFitRect"/>.
    /// </summary>
    public static SKRect CalculateTransformRect(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        double scaleX,
        double scaleY,
        double offsetX,
        double offsetY)
    {
        var fit = CalculateFitRect(sourceWidth, sourceHeight, targetWidth, targetHeight);

        float appliedScaleX = (float)Math.Clamp(
            double.IsFinite(scaleX) ? scaleX : 1.0,
            VideoClip.MinScale,
            VideoClip.MaxScale);
        float appliedScaleY = (float)Math.Clamp(
            double.IsFinite(scaleY) ? scaleY : 1.0,
            VideoClip.MinScale,
            VideoClip.MaxScale);
        float appliedOffsetX = (float)Math.Clamp(double.IsFinite(offsetX) ? offsetX : 0.0, -1.0, 1.0);
        float appliedOffsetY = (float)Math.Clamp(double.IsFinite(offsetY) ? offsetY : 0.0, -1.0, 1.0);

        int width = Math.Max(1, targetWidth);
        int height = Math.Max(1, targetHeight);

        float centerX = (fit.Left + fit.Right) / 2f + appliedOffsetX * width;
        float centerY = (fit.Top + fit.Bottom) / 2f + appliedOffsetY * height;
        float drawWidth = Math.Max(1f, fit.Width * appliedScaleX);
        float drawHeight = Math.Max(1f, fit.Height * appliedScaleY);

        return new SKRect(
            centerX - drawWidth / 2f,
            centerY - drawHeight / 2f,
            centerX + drawWidth / 2f,
            centerY + drawHeight / 2f);
    }

    private static SKColor ParseColor(string? hex, SKColor fallback)
    {
        return !string.IsNullOrWhiteSpace(hex) && SKColor.TryParse(hex, out var color)
            ? color
            : fallback;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_ownsDecoder)
        {
            _decoder.Dispose();
        }
    }
}
