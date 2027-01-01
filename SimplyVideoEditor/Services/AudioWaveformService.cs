using System.Diagnostics;
using System.IO;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Analyses audio peaks asynchronously in the background through the native FFmpeg
/// resampler and caches the resulting normalized 0.0..1.0 peak array per file.
/// The timeline draws these peaks on audio clips.
/// </summary>
public sealed class AudioWaveformService : IDisposable
{
    public const int SampleRate = 44100;
    public const int PeaksPerSecond = 20;

    private readonly object _sync = new();
    private readonly Dictionary<string, float[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposeCancellation = new();
    private readonly SemaphoreSlim _decodeSlots = new(2, 2);
    private bool _disposed;

    /// <summary>Raised from a background thread after a new peak array is cached.</summary>
    public event EventHandler? WaveformsUpdated;

    /// <summary>
    /// Returns the cached peaks for a file or starts background analysis and returns null.
    /// The returned array has <see cref="PeaksPerSecond"/> values per second of source time.
    /// </summary>
    public float[]? GetPeaks(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch
        {
            return null;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            if (_cache.TryGetValue(fullPath, out var cached))
            {
                return cached.Length > 0 ? cached : null;
            }

            if (_pending.Contains(fullPath))
            {
                return null;
            }

            if (!File.Exists(fullPath))
            {
                _cache[fullPath] = Array.Empty<float>();
                return null;
            }

            _pending.Add(fullPath);
        }

        var token = _disposeCancellation.Token;
        _ = Task.Run(async () =>
        {
            float[]? peaks = null;
            bool acquired = false;

            try
            {
                await _decodeSlots.WaitAsync(token).ConfigureAwait(false);
                acquired = true;

                token.ThrowIfCancellationRequested();
                peaks = FfmpegAudioDecoder.DecodePeaks(fullPath, SampleRate, PeaksPerSecond, token);
            }
            catch (OperationCanceledException)
            {
                // The service is shutting down; nothing to cache.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioWaveformService: {ex}");
            }
            finally
            {
                if (acquired)
                {
                    _decodeSlots.Release();
                }
            }

            bool notify = false;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _pending.Remove(fullPath);
                _cache[fullPath] = peaks ?? Array.Empty<float>();
                notify = peaks is { Length: > 0 };
            }

            if (notify)
            {
                WaveformsUpdated?.Invoke(this, EventArgs.Empty);
            }
        });

        return null;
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
            _pending.Clear();
            _cache.Clear();
        }

        try
        {
            _disposeCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        _disposeCancellation.Dispose();
    }
}
