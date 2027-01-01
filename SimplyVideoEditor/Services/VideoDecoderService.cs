using System.Diagnostics;
using System.IO;
using System.Linq;
using FFmpeg.AutoGen;
using SkiaSharp;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Decodes video frames through FFmpeg.AutoGen and returns them as BGRA <see cref="SKBitmap"/> instances.
/// Opened demuxer/decoder contexts are cached per file, so sequential preview frames do not reopen the file.
/// </summary>
public sealed unsafe class VideoDecoderService : IDisposable
{
    private static readonly string[] ImageExtensions =
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"
    };

    private static readonly object FfmpegInitLock = new();
    private static bool _ffmpegInitialized;

    private readonly object _sync = new();
    private readonly Dictionary<string, VideoFileContext> _videoContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SKBitmap> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan?> _durationCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _audioStreamCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Directory that was used for native FFmpeg libraries, or null when they were not found.</summary>
    public static string? ResolvedFfmpegRoot { get; private set; }

    /// <summary>Human readable description of the last decoding error, or null after a successful call.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Returns a frame of the video at the specified position. The caller owns the returned bitmap
    /// and must dispose it. Image files (.png/.jpg/...) are returned as a still image.
    /// </summary>
    public SKBitmap? GetFrameAtTime(string filePath, TimeSpan time)
    {
        return GetFrameAtTime(filePath, time, 0, 0, highQuality: true);
    }

    /// <summary>
    /// Returns a frame of the video at the specified position scaled to fit inside
    /// <paramref name="maxWidth"/> x <paramref name="maxHeight"/> (pass 0 for the native size).
    /// Preview requests use fast bilinear FFmpeg scaling, export requests use high-quality bicubic scaling.
    /// </summary>
    public SKBitmap? GetFrameAtTime(
        string filePath,
        TimeSpan time,
        int maxWidth,
        int maxHeight,
        bool highQuality)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            try
            {
                var fullPath = Path.GetFullPath(filePath);
                if (!File.Exists(fullPath))
                {
                    LastError = $"Файл не найден: {fullPath}";
                    return null;
                }

                if (time < TimeSpan.Zero)
                {
                    time = TimeSpan.Zero;
                }

                if (IsImageFile(fullPath))
                {
                    var image = GetOrLoadImage(fullPath);
                    if (image is null)
                    {
                        return null;
                    }

                    LastError = null;
                    return ScaleImage(image, maxWidth, maxHeight, highQuality);
                }

                EnsureFfmpegInitialized();

                if (!_videoContexts.TryGetValue(fullPath, out var context))
                {
                    context = VideoFileContext.Open(fullPath);
                    _videoContexts[fullPath] = context;
                }

                var frame = context.GetFrame(time, maxWidth, maxHeight, highQuality);
                LastError = frame is null ? context.LastError : null;
                return frame;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Debug.WriteLine($"VideoDecoderService: {ex}");
                return null;
            }
        }
    }

    public static bool IsImageFile(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        return ImageExtensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns the duration of a video or audio file using FFmpeg. Results are cached.
    /// Images and unreadable files return null.
    /// </summary>
    public TimeSpan? GetMediaDuration(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var fullPath = Path.GetFullPath(filePath);
            if (_durationCache.TryGetValue(fullPath, out var cached))
            {
                return cached;
            }

            if (!File.Exists(fullPath) || IsImageFile(fullPath))
            {
                _durationCache[fullPath] = null;
                return null;
            }

            try
            {
                EnsureFfmpegInitialized();
                var duration = ProbeDuration(fullPath);
                _durationCache[fullPath] = duration;
                LastError = duration is null ? $"Не удалось определить длительность: {fullPath}" : null;
                return duration;
            }
            catch (Exception ex)
            {
                _durationCache[fullPath] = null;
                LastError = ex.Message;
                Debug.WriteLine($"VideoDecoderService.GetMediaDuration: {ex}");
                return null;
            }
        }
    }

    /// <summary>
    /// Returns true when the file contains an audio stream. Images and unreadable
    /// files return false. Results are cached.
    /// </summary>
    public bool HasAudioStream(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var fullPath = Path.GetFullPath(filePath);
            if (_audioStreamCache.TryGetValue(fullPath, out var cached))
            {
                return cached;
            }

            if (!File.Exists(fullPath) || IsImageFile(fullPath))
            {
                _audioStreamCache[fullPath] = false;
                return false;
            }

            try
            {
                EnsureFfmpegInitialized();
                bool hasAudio = ProbeAudioStream(fullPath);
                _audioStreamCache[fullPath] = hasAudio;
                return hasAudio;
            }
            catch (Exception ex)
            {
                _audioStreamCache[fullPath] = false;
                LastError = ex.Message;
                Debug.WriteLine($"VideoDecoderService.HasAudioStream: {ex}");
                return false;
            }
        }
    }

    /// <summary>Closes all cached files and frees native resources.</summary>
    public void ClearCache()
    {
        lock (_sync)
        {
            foreach (var context in _videoContexts.Values)
            {
                context.Dispose();
            }

            _videoContexts.Clear();

            foreach (var bitmap in _imageCache.Values)
            {
                bitmap.Dispose();
            }

            _imageCache.Clear();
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
            ClearCache();
        }
    }

    private SKBitmap? GetOrLoadImage(string fullPath)
    {
        if (_imageCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        var bitmap = SKBitmap.Decode(fullPath);
        if (bitmap is null)
        {
            LastError = $"Не удалось прочитать изображение: {fullPath}";
            return null;
        }

        _imageCache[fullPath] = bitmap;
        return bitmap;
    }

    /// <summary>
    /// Scales a cached still image to fit the requested bounds without modifying the cache.
    /// Preview rendering avoids upscaling small images; export uses the target bounds directly.
    /// </summary>
    private static SKBitmap ScaleImage(SKBitmap source, int maxWidth, int maxHeight, bool highQuality)
    {
        int sourceWidth = source.Width;
        int sourceHeight = source.Height;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return source.Copy();
        }

        double scale = 1.0;
        if (maxWidth > 0 || maxHeight > 0)
        {
            double scaleX = maxWidth > 0 ? maxWidth / (double)sourceWidth : double.PositiveInfinity;
            double scaleY = maxHeight > 0 ? maxHeight / (double)sourceHeight : double.PositiveInfinity;
            scale = Math.Min(scaleX, scaleY);
            if (!highQuality)
            {
                scale = Math.Min(1.0, scale);
            }

            if (!double.IsFinite(scale) || scale <= 0.0)
            {
                scale = 1.0;
            }
        }

        int outputWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int outputHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        if (outputWidth == sourceWidth && outputHeight == sourceHeight)
        {
            return source.Copy();
        }

        var info = new SKImageInfo(outputWidth, outputHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(
                source,
                new SKRect(0, 0, outputWidth, outputHeight),
                new SKSamplingOptions(SKFilterMode.Linear),
                paint);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static TimeSpan? ProbeDuration(string filePath)
    {
        AVFormatContext* formatContext = null;

        try
        {
            int result = ffmpeg.avformat_open_input(&formatContext, filePath, null, null);
            if (result < 0 || formatContext is null)
            {
                return null;
            }

            result = ffmpeg.avformat_find_stream_info(formatContext, null);
            if (result < 0)
            {
                return null;
            }

            if (formatContext->duration != ffmpeg.AV_NOPTS_VALUE && formatContext->duration > 0)
            {
                return TimeSpan.FromSeconds(formatContext->duration / (double)ffmpeg.AV_TIME_BASE);
            }

            // Some containers only expose duration per stream.
            double longestSeconds = 0.0;
            for (uint i = 0; i < formatContext->nb_streams; i++)
            {
                AVStream* stream = formatContext->streams[i];
                if (stream->duration == ffmpeg.AV_NOPTS_VALUE || stream->duration <= 0)
                {
                    continue;
                }

                double seconds = stream->duration * ffmpeg.av_q2d(stream->time_base);
                if (seconds > longestSeconds)
                {
                    longestSeconds = seconds;
                }
            }

            return longestSeconds > 0.0 ? TimeSpan.FromSeconds(longestSeconds) : null;
        }
        finally
        {
            if (formatContext is not null)
            {
                ffmpeg.avformat_close_input(&formatContext);
            }
        }
    }

    private static bool ProbeAudioStream(string filePath)
    {
        AVFormatContext* formatContext = null;

        try
        {
            int result = ffmpeg.avformat_open_input(&formatContext, filePath, null, null);
            if (result < 0 || formatContext is null)
            {
                return false;
            }

            if (ffmpeg.avformat_find_stream_info(formatContext, null) < 0)
            {
                return false;
            }

            return ffmpeg.av_find_best_stream(
                formatContext,
                AVMediaType.AVMEDIA_TYPE_AUDIO,
                -1,
                -1,
                null,
                0) >= 0;
        }
        finally
        {
            if (formatContext is not null)
            {
                ffmpeg.avformat_close_input(&formatContext);
            }
        }
    }

    /// <summary>
    /// Looks for native FFmpeg libraries in this order:
    /// 1. &lt;exe folder&gt;\ffmpeg (only if it contains avcodec-*.dll);
    /// 2. every directory of the PATH environment variable;
    /// 3. D:\progs\ffmpeg\bin as a fallback.
    /// </summary>
    private static string? ResolveFfmpegRoot()
    {
        var localFolder = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        if (ContainsAvcodec(localFolder))
        {
            return localFolder;
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var pathEntry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = pathEntry.Trim().Trim('"');
                if (ContainsAvcodec(candidate))
                {
                    return candidate;
                }
            }
        }

        const string fallbackFolder = @"D:\progs\ffmpeg\bin";
        return ContainsAvcodec(fallbackFolder) ? fallbackFolder : null;
    }

    private static bool ContainsAvcodec(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            return Directory.Exists(directory) &&
                   Directory.EnumerateFiles(directory, "avcodec-*.dll", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    internal static void EnsureFfmpegInitialized()
    {
        lock (FfmpegInitLock)
        {
            if (_ffmpegInitialized)
            {
                return;
            }

            var root = ResolveFfmpegRoot();
            ResolvedFfmpegRoot = root;
            ffmpeg.RootPath = root ?? Path.Combine(AppContext.BaseDirectory, "ffmpeg");

            // Help Windows resolve dependencies of the FFmpeg DLLs even when the libraries
            // live in the local "ffmpeg" folder instead of a directory listed in PATH.
            if (root is not null)
            {
                var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                if (!path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                        .Any(p => string.Equals(p.Trim().Trim('"'), root, StringComparison.OrdinalIgnoreCase)))
                {
                    Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + path);
                }
            }

            DynamicallyLoadedBindings.Initialize();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            _ffmpegInitialized = true;
        }
    }

    /// <summary>
    /// Owns the native FFmpeg objects of a single opened file and keeps decoder state between requests.
    /// </summary>
    private sealed unsafe class VideoFileContext : IDisposable
    {
        private static readonly AVCodecContext_get_format D3D11GetFormat = GetD3D11Format;

        private readonly AVFormatContext* _formatContext;
        private AVCodecContext* _codecContext;
        private AVBufferRef* _hwDeviceContext;
        private bool _hardwareDecoding;
        private readonly AVPacket* _packet;
        private readonly AVFrame* _decodedFrame;
        private readonly AVFrame* _displayFrame;
        private readonly AVFrame* _nextFrame;
        private readonly AVFrame* _cpuFrame;
        private readonly int _videoStreamIndex;
        private readonly AVRational _timeBase;
        private readonly long _streamStartTime;
        private readonly long _maxForwardGap;

        private SwsContext* _swsContext;
        private AVPixelFormat _swsSourceFormat;
        private int _swsWidth;
        private int _swsHeight;
        private int _swsDstWidth;
        private int _swsDstHeight;
        private bool _swsHighQuality;

        private int _requestedMaxWidth;
        private int _requestedMaxHeight;
        private bool _requestedHighQuality = true;

        private bool _hasDisplayFrame;
        private bool _hasNextFrame;
        private long _displayPts;
        private long _nextPts;
        private bool _disposed;

        public string? LastError { get; private set; }

        private VideoFileContext(
            AVFormatContext* formatContext,
            AVCodecContext* codecContext,
            AVBufferRef* hwDeviceContext,
            bool hardwareDecoding,
            int videoStreamIndex,
            AVRational timeBase,
            long streamStartTime)
        {
            _formatContext = formatContext;
            _codecContext = codecContext;
            _hwDeviceContext = hwDeviceContext;
            _hardwareDecoding = hardwareDecoding;
            _videoStreamIndex = videoStreamIndex;
            _timeBase = timeBase;
            _streamStartTime = streamStartTime;
            _packet = ffmpeg.av_packet_alloc();
            _decodedFrame = ffmpeg.av_frame_alloc();
            _displayFrame = ffmpeg.av_frame_alloc();
            _nextFrame = ffmpeg.av_frame_alloc();
            _cpuFrame = ffmpeg.av_frame_alloc();

            if (_packet is null || _decodedFrame is null || _displayFrame is null || _nextFrame is null || _cpuFrame is null)
            {
                throw new InvalidOperationException("Не удалось выделить память FFmpeg.");
            }

            _maxForwardGap = SecondsToTimestamp(0.5);
        }

        private static AVPixelFormat GetD3D11Format(AVCodecContext* context, AVPixelFormat* formats)
        {
            for (int i = 0; formats[i] != AVPixelFormat.AV_PIX_FMT_NONE; i++)
            {
                if (formats[i] == AVPixelFormat.AV_PIX_FMT_D3D11)
                {
                    return AVPixelFormat.AV_PIX_FMT_D3D11;
                }
            }

            return AVPixelFormat.AV_PIX_FMT_NONE;
        }

        private static bool DecoderSupportsD3D11(AVCodec* decoder)
        {
            if (decoder is null)
            {
                return false;
            }

            for (int i = 0; ; i++)
            {
                var config = ffmpeg.avcodec_get_hw_config(decoder, i);
                if (config is null)
                {
                    break;
                }

                if (config->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA &&
                    config->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11 &&
                    (config->methods & (int)AvCodecHwConfigMethod.AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static AVCodecContext* AllocateCodecContext(AVStream* stream, AVCodec* decoder)
        {
            AVCodecContext* context = ffmpeg.avcodec_alloc_context3(decoder);
            if (context is null)
            {
                return null;
            }

            int result = ffmpeg.avcodec_parameters_to_context(context, stream->codecpar);
            if (result < 0)
            {
                ffmpeg.avcodec_free_context(&context);
                return null;
            }

            context->pkt_timebase = stream->time_base;
            return context;
        }

        private static AVCodecContext* CreateSoftwareCodecContext(AVStream* stream, AVCodec* decoder)
        {
            AVCodecContext* context = AllocateCodecContext(stream, decoder);
            if (context is null)
            {
                return null;
            }

            // Automatic frame/slice multithreading for the CPU fallback path.
            context->thread_count = 0;
            context->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;

            int result = ffmpeg.avcodec_open2(context, decoder, null);
            if (result < 0)
            {
                ffmpeg.avcodec_free_context(&context);
                return null;
            }

            return context;
        }

        public static VideoFileContext Open(string filePath)
        {
            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;
            AVBufferRef* hwDevice = null;
            bool hardwareDecoding = false;

            try
            {
                int result = ffmpeg.avformat_open_input(&formatContext, filePath, null, null);
                if (result < 0 || formatContext is null)
                {
                    throw new InvalidOperationException($"FFmpeg не смог открыть файл (код {result}).");
                }

                result = ffmpeg.avformat_find_stream_info(formatContext, null);
                if (result < 0)
                {
                    throw new InvalidOperationException($"FFmpeg не смог прочитать информацию о потоках (код {result}).");
                }

                int streamIndex = ffmpeg.av_find_best_stream(
                    formatContext,
                    AVMediaType.AVMEDIA_TYPE_VIDEO,
                    -1,
                    -1,
                    null,
                    0);

                if (streamIndex < 0)
                {
                    throw new InvalidOperationException("В файле не найден видеопоток.");
                }

                AVStream* stream = formatContext->streams[streamIndex];
                AVCodecParameters* codecParameters = stream->codecpar;
                AVCodec* decoder = ffmpeg.avcodec_find_decoder(codecParameters->codec_id);
                if (decoder is null)
                {
                    throw new InvalidOperationException($"Не найден декодер для кодека {codecParameters->codec_id}.");
                }

                // Prefer the D3D11VA hardware decoder when the codec advertises support.
                // Any failure (device creation, unsupported profile, open error) silently
                // falls back to the multithreaded CPU decoder below and, later, at runtime.
                if (DecoderSupportsD3D11(decoder))
                {
                    result = ffmpeg.av_hwdevice_ctx_create(
                        &hwDevice,
                        AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
                        null,
                        null,
                        0);

                    if (result >= 0 && hwDevice is not null)
                    {
                        AVCodecContext* hwContext = AllocateCodecContext(stream, decoder);
                        if (hwContext is not null)
                        {
                            hwContext->hw_device_ctx = ffmpeg.av_buffer_ref(hwDevice);
                            hwContext->get_format = D3D11GetFormat;
                            hwContext->thread_count = 1;

                            int openResult = ffmpeg.avcodec_open2(hwContext, decoder, null);
                            if (openResult >= 0 && hwContext->hw_device_ctx is not null)
                            {
                                codecContext = hwContext;
                                hardwareDecoding = true;
                            }
                            else
                            {
                                ffmpeg.avcodec_free_context(&hwContext);
                            }
                        }
                    }

                    if (!hardwareDecoding)
                    {
                        var failedDevice = hwDevice;
                        hwDevice = null;
                        if (failedDevice is not null)
                        {
                            ffmpeg.av_buffer_unref(&failedDevice);
                        }
                    }
                }

                if (codecContext is null)
                {
                    codecContext = CreateSoftwareCodecContext(stream, decoder);
                    if (codecContext is null)
                    {
                        throw new InvalidOperationException("Не удалось открыть декодер (программный режим).");
                    }
                }

                var context = new VideoFileContext(
                    formatContext,
                    codecContext,
                    hwDevice,
                    hardwareDecoding,
                    streamIndex,
                    stream->time_base,
                    stream->start_time);

                // Ownership has been transferred to the context.
                formatContext = null;
                codecContext = null;
                hwDevice = null;
                return context;
            }
            catch
            {
                if (codecContext is not null)
                {
                    ffmpeg.avcodec_free_context(&codecContext);
                }

                if (hwDevice is not null)
                {
                    var device = hwDevice;
                    hwDevice = null;
                    ffmpeg.av_buffer_unref(&device);
                }

                if (formatContext is not null)
                {
                    ffmpeg.avformat_close_input(&formatContext);
                }

                throw;
            }
        }

        public SKBitmap? GetFrame(TimeSpan time, int maxWidth, int maxHeight, bool highQuality)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var result = GetFrameInternal(time, maxWidth, maxHeight, highQuality);
            if (result is not null || !_hardwareDecoding || _disposed)
            {
                return result;
            }

            // The hardware decoder failed for this stream/codec: reopen the same file
            // with the multithreaded CPU decoder and retry the request once.
            if (!SwitchToSoftwareDecoder())
            {
                return null;
            }

            LastError = null;
            long targetPts = TimeToTimestamp(time);
            if (!Seek(targetPts))
            {
                return null;
            }

            return GetFrameInternal(time, maxWidth, maxHeight, highQuality);
        }

        private SKBitmap? GetFrameInternal(TimeSpan time, int maxWidth, int maxHeight, bool highQuality)
        {
            _requestedMaxWidth = maxWidth;
            _requestedMaxHeight = maxHeight;
            _requestedHighQuality = highQuality;
            LastError = null;
            long targetPts = TimeToTimestamp(time);

            bool needsSeek =
                (!_hasDisplayFrame && !_hasNextFrame) ||
                (_hasDisplayFrame && targetPts < _displayPts) ||
                (_hasDisplayFrame && targetPts - _displayPts > _maxForwardGap);

            if (needsSeek)
            {
                if (!Seek(targetPts))
                {
                    return null;
                }
            }

            // The requested position is already before the next decoded frame.
            if (_hasNextFrame && targetPts < _nextPts)
            {
                return ConvertFrame(_hasDisplayFrame ? _displayFrame : _nextFrame);
            }

            // The exact frame is already displayed.
            if (_hasDisplayFrame && targetPts == _displayPts)
            {
                return ConvertFrame(_displayFrame);
            }

            // Promote the look-ahead frame when the requested position has reached it.
            if (_hasNextFrame && targetPts >= _nextPts)
            {
                PromoteNextFrame();
            }

            if (_hasDisplayFrame && targetPts == _displayPts)
            {
                return ConvertFrame(_displayFrame);
            }

            var decoded = DecodeUntil(targetPts);
            if (decoded is not null)
            {
                return decoded;
            }

            // Rewind near EOF: the target may be inside the last GOP we have already passed.
            if (!_hasNextFrame && targetPts > _displayPts)
            {
                if (Seek(targetPts))
                {
                    return DecodeUntil(targetPts);
                }
            }

            return _hasDisplayFrame ? ConvertFrame(_displayFrame) : null;
        }

        private bool SwitchToSoftwareDecoder()
        {
            ResetFrameState();

            var oldCodecContext = _codecContext;
            if (oldCodecContext is not null)
            {
                ffmpeg.avcodec_free_context(&oldCodecContext);
                _codecContext = null;
            }

            var device = _hwDeviceContext;
            _hwDeviceContext = null;
            if (device is not null)
            {
                ffmpeg.av_buffer_unref(&device);
            }

            _hardwareDecoding = false;

            if (_formatContext is null ||
                _videoStreamIndex < 0 ||
                (uint)_videoStreamIndex >= _formatContext->nb_streams)
            {
                return false;
            }

            AVStream* stream = _formatContext->streams[_videoStreamIndex];
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder is null)
            {
                return false;
            }

            AVCodecContext* softwareContext = CreateSoftwareCodecContext(stream, decoder);
            if (softwareContext is null)
            {
                return false;
            }

            _codecContext = softwareContext;
            return true;
        }

        private SKBitmap? DecodeUntil(long targetPts)
        {
            while (true)
            {
                int readResult = ffmpeg.av_read_frame(_formatContext, _packet);
                if (readResult == ffmpeg.AVERROR_EOF)
                {
                    break;
                }

                if (readResult < 0)
                {
                    LastError = $"Ошибка чтения пакета FFmpeg (код {readResult}).";
                    break;
                }

                try
                {
                    if (_packet->stream_index == _videoStreamIndex)
                    {
                        int sendResult = ffmpeg.avcodec_send_packet(_codecContext, _packet);
                        if (sendResult < 0 && sendResult != -ffmpeg.EAGAIN)
                        {
                            LastError = $"Ошибка отправки пакета в декодер (код {sendResult}).";
                            break;
                        }

                        var frame = ReceiveFrames(targetPts);
                        if (frame is not null)
                        {
                            return frame;
                        }
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(_packet);
                }
            }

            // Flush the decoder and return whatever is still buffered.
            ffmpeg.avcodec_send_packet(_codecContext, null);
            return ReceiveFrames(targetPts);
        }

        private SKBitmap? ReceiveFrames(long targetPts)
        {
            while (true)
            {
                int result = ffmpeg.avcodec_receive_frame(_codecContext, _decodedFrame);
                if (result == ffmpeg.AVERROR_EOF || result == -ffmpeg.EAGAIN)
                {
                    return null;
                }

                if (result < 0)
                {
                    LastError = $"Ошибка декодирования кадра (код {result}).";
                    return null;
                }

                long pts = _decodedFrame->best_effort_timestamp;
                if (pts == ffmpeg.AV_NOPTS_VALUE)
                {
                    pts = _decodedFrame->pts;
                }

                // Some containers do not provide timestamps; show the decoded frame as is.
                if (pts == ffmpeg.AV_NOPTS_VALUE)
                {
                    var bitmap = ConvertFrame(_decodedFrame);
                    ffmpeg.av_frame_unref(_decodedFrame);
                    return bitmap;
                }

                if (pts <= targetPts)
                {
                    ffmpeg.av_frame_unref(_displayFrame);
                    result = ffmpeg.av_frame_ref(_displayFrame, _decodedFrame);
                    if (result >= 0)
                    {
                        _displayPts = pts;
                        _hasDisplayFrame = true;
                    }

                    ffmpeg.av_frame_unref(_decodedFrame);
                    continue;
                }

                // First frame after the requested position: keep it for the next request.
                ffmpeg.av_frame_unref(_nextFrame);
                result = ffmpeg.av_frame_ref(_nextFrame, _decodedFrame);
                if (result >= 0)
                {
                    _nextPts = pts;
                    _hasNextFrame = true;
                }

                ffmpeg.av_frame_unref(_decodedFrame);
                return ConvertFrame(_hasDisplayFrame ? _displayFrame : _nextFrame);
            }
        }

        private void PromoteNextFrame()
        {
            if (!_hasNextFrame)
            {
                return;
            }

            ffmpeg.av_frame_unref(_displayFrame);
            int result = ffmpeg.av_frame_ref(_displayFrame, _nextFrame);
            if (result >= 0)
            {
                _displayPts = _nextPts;
                _hasDisplayFrame = true;
            }

            ffmpeg.av_frame_unref(_nextFrame);
            _hasNextFrame = false;
        }

        private bool Seek(long targetPts)
        {
            int result = ffmpeg.avformat_seek_file(
                _formatContext,
                _videoStreamIndex,
                long.MinValue,
                targetPts,
                long.MaxValue,
                ffmpeg.AVSEEK_FLAG_BACKWARD);

            if (result < 0)
            {
                result = ffmpeg.avformat_seek_file(
                    _formatContext,
                    _videoStreamIndex,
                    long.MinValue,
                    _streamStartTime == ffmpeg.AV_NOPTS_VALUE ? 0 : _streamStartTime,
                    long.MaxValue,
                    ffmpeg.AVSEEK_FLAG_BACKWARD);
            }

            ffmpeg.avcodec_flush_buffers(_codecContext);
            ResetFrameState();

            if (result < 0)
            {
                LastError = $"Не удалось выполнить перемотку видео (код {result}).";
                return false;
            }

            return true;
        }

        private void ResetFrameState()
        {
            ffmpeg.av_frame_unref(_displayFrame);
            ffmpeg.av_frame_unref(_nextFrame);
            ffmpeg.av_frame_unref(_decodedFrame);
            _hasDisplayFrame = false;
            _hasNextFrame = false;
            _displayPts = 0;
            _nextPts = 0;
        }

        private SKBitmap? ConvertFrame(AVFrame* frame)
        {
            if (frame is null || frame->width <= 0 || frame->height <= 0)
            {
                return null;
            }

            bool transferredToCpu = false;
            AVFrame* sourceFrame = frame;
            if ((AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_D3D11)
            {
                // Hardware frames live in GPU memory: download them into a reusable
                // CPU frame (typically NV12) before swscale can convert them to BGRA.
                ffmpeg.av_frame_unref(_cpuFrame);
                int transferResult = ffmpeg.av_hwframe_transfer_data(_cpuFrame, frame, 0);
                if (transferResult < 0)
                {
                    LastError = $"Не удалось скопировать аппаратный кадр в память (код {transferResult}).";
                    return null;
                }

                sourceFrame = _cpuFrame;
                transferredToCpu = true;
            }

            try
            {
                int sourceWidth = sourceFrame->width;
                int sourceHeight = sourceFrame->height;
                var sourceFormat = (AVPixelFormat)sourceFrame->format;

                double scale = 1.0;
                if (_requestedMaxWidth > 0 || _requestedMaxHeight > 0)
                {
                    double scaleX = _requestedMaxWidth > 0
                        ? _requestedMaxWidth / (double)sourceWidth
                        : double.PositiveInfinity;
                    double scaleY = _requestedMaxHeight > 0
                        ? _requestedMaxHeight / (double)sourceHeight
                        : double.PositiveInfinity;
                    scale = Math.Min(scaleX, scaleY);
                    if (!_requestedHighQuality)
                    {
                        // Preview decoding only downscales and never blurs small sources.
                        scale = Math.Min(1.0, scale);
                    }

                    if (!double.IsFinite(scale) || scale <= 0.0)
                    {
                        scale = 1.0;
                    }
                }

                int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
                int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));

                if (!EnsureSwsContext(sourceWidth, sourceHeight, sourceFormat, width, height, _requestedHighQuality))
                {
                    return null;
                }

                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var bitmap = new SKBitmap(info);

                try
                {
                    byte* destination = (byte*)bitmap.GetPixels();
                    byte*[] destinationData = { destination, null, null, null };
                    int[] destinationStride = { info.RowBytes, 0, 0, 0 };

                    int scaled = ffmpeg.sws_scale(
                        _swsContext,
                        sourceFrame->data,
                        sourceFrame->linesize,
                        0,
                        sourceHeight,
                        destinationData,
                        destinationStride);

                    if (scaled <= 0)
                    {
                        LastError = "Не удалось конвертировать кадр в BGRA.";
                        bitmap.Dispose();
                        return null;
                    }

                    return bitmap;
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }
            finally
            {
                if (transferredToCpu)
                {
                    ffmpeg.av_frame_unref(_cpuFrame);
                }
            }
        }

        private bool EnsureSwsContext(
            int sourceWidth,
            int sourceHeight,
            AVPixelFormat sourceFormat,
            int dstWidth,
            int dstHeight,
            bool highQuality)
        {
            if (_swsContext is not null &&
                _swsWidth == sourceWidth &&
                _swsHeight == sourceHeight &&
                _swsSourceFormat == sourceFormat &&
                _swsDstWidth == dstWidth &&
                _swsDstHeight == dstHeight &&
                _swsHighQuality == highQuality)
            {
                return true;
            }

            if (_swsContext is not null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            var flags = highQuality ? SwsFlags.SWS_BICUBIC : SwsFlags.SWS_FAST_BILINEAR;
            _swsContext = ffmpeg.sws_getContext(
                sourceWidth,
                sourceHeight,
                sourceFormat,
                dstWidth,
                dstHeight,
                AVPixelFormat.AV_PIX_FMT_BGRA,
                (int)flags,
                null,
                null,
                null);

            if (_swsContext is null)
            {
                LastError = "Не удалось создать контекст конвертации цвета.";
                return false;
            }

            _swsWidth = sourceWidth;
            _swsHeight = sourceHeight;
            _swsSourceFormat = sourceFormat;
            _swsDstWidth = dstWidth;
            _swsDstHeight = dstHeight;
            _swsHighQuality = highQuality;
            return true;
        }

        private long TimeToTimestamp(TimeSpan time)
        {
            long timestamp = SecondsToTimestamp(time.TotalSeconds);
            if (_streamStartTime != ffmpeg.AV_NOPTS_VALUE)
            {
                timestamp += _streamStartTime;
            }

            return timestamp;
        }

        private long SecondsToTimestamp(double seconds)
        {
            if (_timeBase.num <= 0 || _timeBase.den <= 0)
            {
                return 0;
            }

            return (long)Math.Round(seconds * _timeBase.den / _timeBase.num);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_swsContext is not null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            var packet = _packet;
            if (packet is not null)
            {
                ffmpeg.av_packet_free(&packet);
            }

            var decodedFrame = _decodedFrame;
            if (decodedFrame is not null)
            {
                ffmpeg.av_frame_free(&decodedFrame);
            }

            var displayFrame = _displayFrame;
            if (displayFrame is not null)
            {
                ffmpeg.av_frame_free(&displayFrame);
            }

            var nextFrame = _nextFrame;
            if (nextFrame is not null)
            {
                ffmpeg.av_frame_free(&nextFrame);
            }

            var cpuFrame = _cpuFrame;
            if (cpuFrame is not null)
            {
                ffmpeg.av_frame_free(&cpuFrame);
            }

            var codecContext = _codecContext;
            if (codecContext is not null)
            {
                ffmpeg.avcodec_free_context(&codecContext);
                _codecContext = null;
            }

            var hwDevice = _hwDeviceContext;
            if (hwDevice is not null)
            {
                ffmpeg.av_buffer_unref(&hwDevice);
                _hwDeviceContext = null;
            }

            var formatContext = _formatContext;
            if (formatContext is not null)
            {
                ffmpeg.avformat_close_input(&formatContext);
            }
        }
    }
}
