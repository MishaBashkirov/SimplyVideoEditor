using System.Diagnostics;
using FFmpeg.AutoGen;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Decodes the first audio stream of any media file through native FFmpeg
/// (libavformat / libavcodec / libswresample) into interleaved stereo float PCM
/// at the requested sample rate. Works for NVIDIA App shadow-play MP4 files,
/// multiple-stream containers, OBS recordings and regular audio files.
/// </summary>
internal static unsafe class FfmpegAudioDecoder
{
    private const int OutputChannels = 2;

    private abstract unsafe class PcmConsumer
    {
        /// <summary>Returns false when no more samples are needed.</summary>
        public abstract bool Accept(float* samples, int frameCount);
    }

    private sealed unsafe class StereoFloatCollector : PcmConsumer
    {
        private readonly List<float> _samples;
        private readonly long _maxFrames;
        private long _framesWritten;

        public StereoFloatCollector(int sampleRate, int maxSeconds)
        {
            _maxFrames = (long)Math.Max(1, sampleRate) * Math.Max(1, maxSeconds);
            _samples = new List<float>(Math.Max(1024, sampleRate * OutputChannels * 8));
        }

        public override bool Accept(float* samples, int frameCount)
        {
            long remaining = _maxFrames - _framesWritten;
            if (remaining <= 0)
            {
                return false;
            }

            int take = (int)Math.Min(frameCount, remaining);
            int sampleCount = take * OutputChannels;
            for (int i = 0; i < sampleCount; i++)
            {
                _samples.Add(samples[i]);
            }

            _framesWritten += take;
            return _framesWritten < _maxFrames;
        }

        public float[]? ToArray()
        {
            return _samples.Count > 0 ? _samples.ToArray() : null;
        }
    }

    private sealed unsafe class PeakCollector : PcmConsumer
    {
        private readonly List<float> _peaks = new();
        private readonly double _framesPerPeak;
        private long _totalFrames;

        public PeakCollector(int sampleRate, int peaksPerSecond)
        {
            _framesPerPeak = Math.Max(1.0, sampleRate / (double)Math.Max(1, peaksPerSecond));
        }

        public override bool Accept(float* samples, int frameCount)
        {
            for (int frame = 0; frame < frameCount; frame++)
            {
                long bin = (long)(_totalFrames / _framesPerPeak);
                while (_peaks.Count <= bin)
                {
                    _peaks.Add(0f);
                }

                float left = MathF.Abs(samples[frame * OutputChannels]);
                float right = MathF.Abs(samples[frame * OutputChannels + 1]);
                float peak = Math.Clamp(left > right ? left : right, 0f, 1f);

                int index = (int)bin;
                if (peak > _peaks[index])
                {
                    _peaks[index] = peak;
                }

                _totalFrames++;
            }

            return true;
        }

        public float[]? ToNormalizedArray()
        {
            if (_peaks.Count == 0)
            {
                return null;
            }

            float maximum = 0f;
            foreach (float peak in _peaks)
            {
                if (peak > maximum)
                {
                    maximum = peak;
                }
            }

            var result = new float[_peaks.Count];
            if (maximum > 0.0001f)
            {
                for (int i = 0; i < _peaks.Count; i++)
                {
                    result[i] = Math.Clamp(_peaks[i] / maximum, 0f, 1f);
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Decodes the whole audio stream into interleaved 44.1 kHz stereo float samples.
    /// Returns null when the file has no readable audio stream.
    /// </summary>
    public static float[]? DecodeToStereoFloat(string filePath, int sampleRate, int maxSeconds)
    {
        var collector = new StereoFloatCollector(sampleRate, maxSeconds);
        DecodeStream(filePath, sampleRate, collector, CancellationToken.None);
        return collector.ToArray();
    }

    /// <summary>
    /// Decodes the first audio stream into normalized peak amplitudes (0.0..1.0)
    /// at <paramref name="peaksPerSecond"/> values per second.
    /// </summary>
    public static float[]? DecodePeaks(
        string filePath,
        int sampleRate,
        int peaksPerSecond,
        CancellationToken cancellationToken)
    {
        var collector = new PeakCollector(sampleRate, peaksPerSecond);
        bool completed = DecodeStream(filePath, sampleRate, collector, cancellationToken);
        if (!completed)
        {
            return null;
        }

        return collector.ToNormalizedArray();
    }

    private static bool DecodeStream(
        string filePath,
        int sampleRate,
        PcmConsumer consumer,
        CancellationToken cancellationToken)
    {
        AVFormatContext* format = null;
        AVCodecContext* codecContext = null;
        SwrContext* resampler = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        bool success = true;
        bool stopRequested = false;

        try
        {
            VideoDecoderService.EnsureFfmpegInitialized();

            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null)
            {
                return false;
            }

            int result = ffmpeg.avformat_open_input(&format, filePath, null, null);
            if (result < 0 || format is null)
            {
                return false;
            }

            if (ffmpeg.avformat_find_stream_info(format, null) < 0)
            {
                return false;
            }

            // Explicitly pick the first audio stream of the container. NVIDIA App
            // recordings may expose additional audio tracks after the primary AAC one.
            int streamIndex = -1;
            for (uint i = 0; i < format->nb_streams; i++)
            {
                AVStream* candidate = format->streams[i];
                if (candidate->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    streamIndex = (int)i;
                    break;
                }
            }

            if (streamIndex < 0)
            {
                return false;
            }

            AVStream* stream = format->streams[streamIndex];
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder is null)
            {
                return false;
            }

            codecContext = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecContext is null)
            {
                return false;
            }

            if (ffmpeg.avcodec_parameters_to_context(codecContext, stream->codecpar) < 0)
            {
                return false;
            }

            codecContext->pkt_timebase = stream->time_base;

            if (ffmpeg.avcodec_open2(codecContext, decoder, null) < 0)
            {
                return false;
            }

            while (!stopRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                int readResult = ffmpeg.av_read_frame(format, packet);
                if (readResult < 0)
                {
                    break;
                }

                try
                {
                    if (packet->stream_index != streamIndex)
                    {
                        continue;
                    }

                    int sendResult = ffmpeg.avcodec_send_packet(codecContext, packet);
                    if (sendResult < 0 && sendResult != -ffmpeg.EAGAIN)
                    {
                        success = false;
                        break;
                    }

                    if (!ReceiveFrames(
                            codecContext,
                            frame,
                            ref resampler,
                            sampleRate,
                            consumer,
                            out stopRequested))
                    {
                        success = false;
                        break;
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            if (!stopRequested && success && !cancellationToken.IsCancellationRequested)
            {
                // Flush the decoder so the last buffered frames are not lost.
                ffmpeg.avcodec_send_packet(codecContext, null);
                if (!ReceiveFrames(
                        codecContext,
                        frame,
                        ref resampler,
                        sampleRate,
                        consumer,
                        out _))
                {
                    success = false;
                }
            }

            return success;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"FfmpegAudioDecoder: {ex}");
            return false;
        }
        finally
        {
            if (resampler is not null)
            {
                ffmpeg.swr_free(&resampler);
            }

            if (frame is not null)
            {
                ffmpeg.av_frame_free(&frame);
            }

            if (packet is not null)
            {
                ffmpeg.av_packet_free(&packet);
            }

            if (codecContext is not null)
            {
                ffmpeg.avcodec_free_context(&codecContext);
            }

            if (format is not null)
            {
                ffmpeg.avformat_close_input(&format);
            }
        }
    }

    private static bool ReceiveFrames(
        AVCodecContext* codecContext,
        AVFrame* frame,
        ref SwrContext* resampler,
        int sampleRate,
        PcmConsumer consumer,
        out bool stopRequested)
    {
        stopRequested = false;
        byte** destination = stackalloc byte*[1];

        while (true)
        {
            int receiveResult = ffmpeg.avcodec_receive_frame(codecContext, frame);
            if (receiveResult == ffmpeg.AVERROR_EOF || receiveResult == -ffmpeg.EAGAIN)
            {
                return true;
            }

            if (receiveResult < 0)
            {
                return false;
            }

            try
            {
                if (frame->nb_samples <= 0 || frame->sample_rate <= 0)
                {
                    continue;
                }

                if (resampler is null)
                {
                    resampler = CreateResampler(frame, sampleRate);
                    if (resampler is null)
                    {
                        return false;
                    }
                }

                int outSamples = ffmpeg.swr_get_out_samples(resampler, frame->nb_samples);
                if (outSamples <= 0)
                {
                    continue;
                }

                // A small safety margin covers the resampler's internal delay buffer.
                int capacity = outSamples + 64;
                byte* buffer = (byte*)ffmpeg.av_malloc((ulong)capacity * OutputChannels * sizeof(float));
                if (buffer is null)
                {
                    return false;
                }

                try
                {
                    destination[0] = buffer;

                    int converted = ffmpeg.swr_convert(
                        resampler,
                        destination,
                        capacity,
                        frame->extended_data,
                        frame->nb_samples);

                    if (converted < 0)
                    {
                        return false;
                    }

                    if (converted > 0 && !consumer.Accept((float*)buffer, converted))
                    {
                        stopRequested = true;
                        return true;
                    }
                }
                finally
                {
                    ffmpeg.av_free(buffer);
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(frame);
            }
        }
    }

    private static SwrContext* CreateResampler(AVFrame* frame, int sampleRate)
    {
        AVChannelLayout outputLayout;
        ffmpeg.av_channel_layout_default(&outputLayout, OutputChannels);

        AVChannelLayout inputLayout = frame->ch_layout;
        if (inputLayout.nb_channels <= 0)
        {
            ffmpeg.av_channel_layout_default(&inputLayout, OutputChannels);
        }
        else if (inputLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
        {
            ffmpeg.av_channel_layout_default(&inputLayout, inputLayout.nb_channels);
        }

        SwrContext* resampler = null;
        int result = ffmpeg.swr_alloc_set_opts2(
            &resampler,
            &outputLayout,
            AVSampleFormat.AV_SAMPLE_FMT_FLT,
            sampleRate,
            &inputLayout,
            (AVSampleFormat)frame->format,
            frame->sample_rate,
            0,
            null);

        if (result < 0 || resampler is null)
        {
            return null;
        }

        if (ffmpeg.swr_init(resampler) < 0)
        {
            ffmpeg.swr_free(&resampler);
            return null;
        }

        return resampler;
    }
}
