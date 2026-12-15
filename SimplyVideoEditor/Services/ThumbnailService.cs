using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>A single timeline thumbnail: a frozen WPF bitmap plus its position inside the clip.</summary>
public sealed record ThumbnailFrame(TimeSpan LocalTime, BitmapSource Image);

/// <summary>
/// Extracts small preview frames for video and image clips on a background thread and
/// caches them per clip state. The UI only reads the already frozen <see cref="BitmapSource"/>.
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    private const int TargetWidth = 96;
    private const int MaxFramesPerClip = 60;

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear);

    private readonly VideoDecoderService _decoder = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, IReadOnlyList<ThumbnailFrame>> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CancellationTokenSource> _cancellations = new();

    private bool _disposed;

    /// <summary>Raised from a background thread after a new thumbnail strip is ready.</summary>
    public event EventHandler? ThumbnailsUpdated;

    /// <summary>
    /// Returns the cached thumbnails for the clip or starts a background extraction and
    /// returns null. The result accounts for the clip source offset and trimmed duration.
    /// </summary>
    public IReadOnlyList<ThumbnailFrame>? GetThumbnails(TimelineClip clip, double pixelsPerSecond)
    {
        if (clip is not VideoClip || string.IsNullOrWhiteSpace(clip.FilePath) || clip.Duration <= TimeSpan.Zero)
        {
            return null;
        }

        var key = BuildKey(clip, pixelsPerSecond);

        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (_pending.Contains(key))
            {
                return null;
            }
        }

        var snapshot = new ClipSnapshot(
            clip.Id,
            clip.FilePath,
            clip.SourceOffset,
            clip.Duration,
            Math.Max(1.0, pixelsPerSecond));

        CancellationTokenSource cancellation;
        lock (_sync)
        {
            if (_disposed || _pending.Contains(key))
            {
                return null;
            }

            // A new trim/offset means the previous strip of this clip is no longer relevant.
            if (_cancellations.Remove(clip.Id, out var previous))
            {
                previous.Cancel();
            }

            var prefix = clip.Id.ToString("D") + "|";
            foreach (var oldKey in _cache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _cache.Remove(oldKey);
            }

            cancellation = new CancellationTokenSource();
            _cancellations[clip.Id] = cancellation;
            _pending.Add(key);
        }

        _ = Task.Run(() => Generate(snapshot, key, cancellation));
        return null;
    }

    /// <summary>
    /// Extracts a single preview thumbnail for an imported Media Pool file. Runs on a
    /// background thread; returns null for unreadable files or audio-only media.
    /// </summary>
    public Task<BitmapSource?> GetMediaThumbnailAsync(string filePath)
    {
        return Task.Run<BitmapSource?>(() =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return null;
                }

                lock (_sync)
                {
                    if (_disposed)
                    {
                        return null;
                    }
                }

                using var frame = _decoder.GetFrameAtTime(filePath, TimeSpan.Zero);
                if (frame is null || frame.Width <= 0 || frame.Height <= 0)
                {
                    return null;
                }

                return CreateThumbnail(frame);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ThumbnailService media preview: {ex.Message}");
                return null;
            }
        });
    }

    /// <summary>
    /// Cancels every in-flight extraction and drops the whole cache. Called when a
    /// project is loaded or created so old strips are not reused by new clips.
    /// </summary>
    public void ClearCache()
    {
        lock (_sync)
        {
            foreach (var cancellation in _cancellations.Values)
            {
                cancellation.Cancel();
            }

            _cancellations.Clear();
            _pending.Clear();
            _cache.Clear();
        }
    }

    /// <summary>Drops cached and in-flight thumbnails of a removed clip.</summary>
    public void RemoveClip(Guid clipId)
    {
        lock (_sync)
        {
            if (_cancellations.Remove(clipId, out var cancellation))
            {
                cancellation.Cancel();
            }

            var prefix = clipId.ToString("D") + "|";
            foreach (var key in _cache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _cache.Remove(key);
            }
        }
    }

    private void Generate(ClipSnapshot snapshot, string key, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var frames = new List<ThumbnailFrame>();

        try
        {
            if (VideoDecoderService.IsImageFile(snapshot.FilePath))
            {
                using var frame = _decoder.GetFrameAtTime(snapshot.FilePath, TimeSpan.Zero);
                if (frame is not null && !token.IsCancellationRequested)
                {
                    var image = CreateThumbnail(frame);
                    if (image is not null)
                    {
                        frames.Add(new ThumbnailFrame(TimeSpan.Zero, image));
                        PublishPartial(snapshot.ClipId, key, frames, cancellation);
                    }
                }
            }
            else
            {
                // About one thumbnail per 1-2 seconds, or one per 96 px tile at the current zoom.
                double intervalSeconds = Math.Clamp(TargetWidth / snapshot.PixelsPerSecond, 1.0, 2.0);
                int frameCount = Math.Clamp(
                    (int)Math.Ceiling(snapshot.Duration.TotalSeconds / intervalSeconds),
                    1,
                    MaxFramesPerClip);

                for (int i = 0; i < frameCount; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    double localSeconds = Math.Min(snapshot.Duration.TotalSeconds, i * intervalSeconds);
                    var sourceTime = snapshot.SourceOffset + TimeSpan.FromSeconds(localSeconds);

                    using var frame = _decoder.GetFrameAtTime(snapshot.FilePath, sourceTime);
                    if (frame is null)
                    {
                        continue;
                    }

                    var image = CreateThumbnail(frame);
                    if (image is not null)
                    {
                        frames.Add(new ThumbnailFrame(TimeSpan.FromSeconds(localSeconds), image));
                        PublishPartial(snapshot.ClipId, key, frames, cancellation);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ThumbnailService: {ex.Message}");
        }
        finally
        {
            bool notify = false;
            lock (_sync)
            {
                _pending.Remove(key);

                if (_cancellations.TryGetValue(snapshot.ClipId, out var current) && ReferenceEquals(current, cancellation))
                {
                    _cancellations.Remove(snapshot.ClipId);
                }

                if (token.IsCancellationRequested)
                {
                    frames.Clear();
                    _cache.Remove(key);
                }

                if (!token.IsCancellationRequested && !_disposed)
                {
                    var prefix = snapshot.ClipId.ToString("D") + "|";
                    foreach (var oldKey in _cache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                    {
                        _cache.Remove(oldKey);
                    }

                    // Cache an empty strip as well so unreadable frames are not retried on every repaint.
                    _cache[key] = frames.Count > 0
                        ? frames
                        : Array.Empty<ThumbnailFrame>();
                    notify = frames.Count > 0;
                }
            }

            cancellation.Dispose();

            if (notify)
            {
                ThumbnailsUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void PublishPartial(
        Guid clipId,
        string key,
        List<ThumbnailFrame> frames,
        CancellationTokenSource cancellation)
    {
        bool notify;
        lock (_sync)
        {
            if (_disposed ||
                !_cancellations.TryGetValue(clipId, out var current) ||
                !ReferenceEquals(current, cancellation))
            {
                return;
            }

            _cache[key] = frames.ToArray();
            notify = true;
        }

        if (notify)
        {
            ThumbnailsUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    private static BitmapSource? CreateThumbnail(SKBitmap source)
    {
        if (source.Width <= 0 || source.Height <= 0)
        {
            return null;
        }

        double scale = Math.Min(1.0, TargetWidth / (double)source.Width);
        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var resized = new SKBitmap(info);

        using (var canvas = new SKCanvas(resized))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.DrawBitmap(
                source,
                new SKRect(0, 0, width, height),
                Sampling,
                paint);
        }

        int stride = resized.RowBytes;
        var buffer = new byte[stride * resized.Height];
        Marshal.Copy(resized.GetPixels(), buffer, 0, buffer.Length);

        var bitmap = BitmapSource.Create(
            width,
            height,
            96.0,
            96.0,
            PixelFormats.Bgra32,
            null,
            buffer,
            stride);

        bitmap.Freeze();
        return bitmap;
    }

    private static string BuildKey(TimelineClip clip, double pixelsPerSecond)
    {
        long offsetMilliseconds = (long)Math.Round(clip.SourceOffset.TotalMilliseconds / 250.0) * 250;
        long durationMilliseconds = (long)Math.Round(clip.Duration.TotalMilliseconds / 250.0) * 250;
        int zoomBucket = (int)Math.Round(pixelsPerSecond / 10.0) * 10;
        return $"{clip.Id:D}|{zoomBucket}|{offsetMilliseconds}|{durationMilliseconds}";
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var cancellation in _cancellations.Values)
            {
                cancellation.Cancel();
            }

            _cancellations.Clear();
            _pending.Clear();
            _cache.Clear();
        }

        _decoder.Dispose();
    }

    private readonly record struct ClipSnapshot(
        Guid ClipId,
        string FilePath,
        TimeSpan SourceOffset,
        TimeSpan Duration,
        double PixelsPerSecond);
}
