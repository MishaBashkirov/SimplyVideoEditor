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
                    LastError = image is null ? LastError : null;
                    return image?.Copy();
                }

                EnsureFfmpegInitialized();

                if (!_videoContexts.TryGetValue(fullPath, out var context))
                {
                    context = VideoFileContext.Open(fullPath);
                    _videoContexts[fullPath] = context;
                }

                var frame = context.GetFrame(time);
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
        private readonly AVFormatContext* _formatContext;
        private readonly AVCodecContext* _codecContext;
        private readonly AVPacket* _packet;
        private readonly AVFrame* _decodedFrame;
        private readonly AVFrame* _displayFrame;
        private readonly AVFrame* _nextFrame;
        private readonly int _videoStreamIndex;
        private readonly AVRational _timeBase;
        private readonly long _streamStartTime;
        private readonly long _maxForwardGap;

        private SwsContext* _swsContext;
        private AVPixelFormat _swsSourceFormat;
        private int _swsWidth;
        private int _swsHeight;

        private bool _hasDisplayFrame;
        private bool _hasNextFrame;
        private long _displayPts;
        private long _nextPts;
        private bool _disposed;

        public string? LastError { get; private set; }

        private VideoFileContext(
            AVFormatContext* formatContext,
            AVCodecContext* codecContext,
            int videoStreamIndex,
            AVRational timeBase,
            long streamStartTime)
        {
            _formatContext = formatContext;
            _codecContext = codecContext;
            _videoStreamIndex = videoStreamIndex;
            _timeBase = timeBase;
            _streamStartTime = streamStartTime;
            _packet = ffmpeg.av_packet_alloc();
            _decodedFrame = ffmpeg.av_frame_alloc();
            _displayFrame = ffmpeg.av_frame_alloc();
            _nextFrame = ffmpeg.av_frame_alloc();

            if (_packet is null || _decodedFrame is null || _displayFrame is null || _nextFrame is null)
            {
                throw new InvalidOperationException("Не удалось выделить память FFmpeg.");
            }

            _maxForwardGap = SecondsToTimestamp(2.0);
        }

        public static VideoFileContext Open(string filePath)
        {
            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;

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

                codecContext = ffmpeg.avcodec_alloc_context3(decoder);
                if (codecContext is null)
                {
                    throw new InvalidOperationException("Не удалось создать контекст декодера.");
                }

                result = ffmpeg.avcodec_parameters_to_context(codecContext, codecParameters);
                if (result < 0)
                {
                    throw new InvalidOperationException($"Не удалось настроить декодер (код {result}).");
                }

                codecContext->pkt_timebase = stream->time_base;

                result = ffmpeg.avcodec_open2(codecContext, decoder, null);
                if (result < 0)
                {
                    throw new InvalidOperationException($"Не удалось открыть декодер (код {result}).");
                }

                var context = new VideoFileContext(
                    formatContext,
                    codecContext,
                    streamIndex,
                    stream->time_base,
                    stream->start_time);

                // Ownership has been transferred to the context.
                formatContext = null;
                codecContext = null;
                return context;
            }
            catch
            {
                if (codecContext is not null)
                {
                    ffmpeg.avcodec_free_context(&codecContext);
                }

                if (formatContext is not null)
                {
                    ffmpeg.avformat_close_input(&formatContext);
                }

                throw;
            }
        }

        public SKBitmap? GetFrame(TimeSpan time)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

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

            int width = frame->width;
            int height = frame->height;
            var sourceFormat = (AVPixelFormat)frame->format;

            if (!EnsureSwsContext(width, height, sourceFormat))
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
                    frame->data,
                    frame->linesize,
                    0,
                    height,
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

        private bool EnsureSwsContext(int width, int height, AVPixelFormat sourceFormat)
        {
            if (_swsContext is not null &&
                _swsWidth == width &&
                _swsHeight == height &&
                _swsSourceFormat == sourceFormat)
            {
                return true;
            }

            if (_swsContext is not null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            _swsContext = ffmpeg.sws_getContext(
                width,
                height,
                sourceFormat,
                width,
                height,
                AVPixelFormat.AV_PIX_FMT_BGRA,
                (int)SwsFlags.SWS_BILINEAR,
                null,
                null,
                null);

            if (_swsContext is null)
            {
                LastError = "Не удалось создать контекст конвертации цвета.";
                return false;
            }

            _swsWidth = width;
            _swsHeight = height;
            _swsSourceFormat = sourceFormat;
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

            var codecContext = _codecContext;
            if (codecContext is not null)
            {
                ffmpeg.avcodec_free_context(&codecContext);
            }

            var formatContext = _formatContext;
            if (formatContext is not null)
            {
                ffmpeg.avformat_close_input(&formatContext);
            }
        }
    }
}
