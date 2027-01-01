using System.Diagnostics;
using SkiaSharp;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Renders interactive preview frames on a dedicated background thread so the WPF UI
/// thread only blits the latest ready bitmap. While the worker is busy, newer requests
/// overwrite a single pending slot: intermediate frames are skipped instead of building
/// a queue, so the preview always catches up to the newest playhead position.
/// </summary>
public sealed class PreviewRenderService : IDisposable
{
    private static readonly SKSamplingOptions PreviewSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private readonly FrameCompositorService _compositor;
    private readonly object _sync = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private readonly SKPaint _blitPaint = new()
    {
        IsAntialias = true
    };

    private Request? _pending;
    private SKBitmap? _readyFrame;
    private bool _disposed;

    public PreviewRenderService(FrameCompositorService compositor)
    {
        _compositor = compositor ?? throw new ArgumentNullException(nameof(compositor));
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "PreviewRenderWorker"
        };
        _worker.Start();
    }

    /// <summary>Raised from the worker thread after a new preview frame is published.</summary>
    public event EventHandler? FrameReady;

    /// <summary>
    /// Queues a preview render. The supplied project snapshot must not be mutated after
    /// this call; only the most recent request is kept while a frame is being rendered.
    /// </summary>
    public void RequestRender(EditorProject projectSnapshot, TimeSpan time, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(projectSnapshot);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _pending = new Request(
                projectSnapshot,
                time,
                Math.Max(1, width),
                Math.Max(1, height));
        }

        _wake.Set();
    }

    /// <summary>
    /// Draws the latest ready preview frame into <paramref name="destination"/> without
    /// touching the decoder or compositor. Returns false when no frame is ready yet.
    /// </summary>
    public bool DrawReadyFrame(SKCanvas canvas, SKRect destination)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        lock (_sync)
        {
            if (_readyFrame is null)
            {
                return false;
            }

            canvas.DrawBitmap(_readyFrame, destination, PreviewSampling, _blitPaint);
            return true;
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            Request? request;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                request = _pending;
                _pending = null;
            }

            if (request is null)
            {
                _wake.WaitOne();
                continue;
            }

            SKBitmap? frame = null;
            try
            {
                var value = request.Value;
                frame = _compositor.RenderPreviewFrame(
                    value.Project,
                    value.Time,
                    value.Width,
                    value.Height);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PreviewRenderService: {ex}");
            }

            if (frame is null)
            {
                continue;
            }

            bool published = false;
            lock (_sync)
            {
                if (!_disposed)
                {
                    _readyFrame?.Dispose();
                    _readyFrame = frame;
                    frame = null;
                    published = true;
                }
            }

            frame?.Dispose();

            if (published)
            {
                FrameReady?.Invoke(this, EventArgs.Empty);
            }
        }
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
            _pending = null;
        }

        _wake.Set();

        if (Thread.CurrentThread != _worker)
        {
            _worker.Join();
        }

        lock (_sync)
        {
            _readyFrame?.Dispose();
            _readyFrame = null;
        }

        _wake.Dispose();
        _blitPaint.Dispose();
    }

    private readonly record struct Request(EditorProject Project, TimeSpan Time, int Width, int Height);
}
