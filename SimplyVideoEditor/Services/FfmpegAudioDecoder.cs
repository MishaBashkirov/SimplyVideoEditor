using FFmpeg.AutoGen;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Decodes the first audio stream of a media file into interleaved stereo float PCM
/// at the requested sample rate. Used as a fallback for containers that the Windows
/// Media Foundation pipeline cannot read (for example AVI files).
/// </summary>
internal static unsafe class FfmpegAudioDecoder
{
    /// <summary>
    /// Decodes the whole audio stream into interleaved 44.1 kHz stereo samples.
    /// Returns null when the file has no readable audio stream.
    /// </summary>
    public static float[]? DecodeToStereoFloat(string filePath, int sampleRate, int maxSeconds)
    {
        AVFormatContext* format = null;
        AVCodecContext* codecContext = null;
        SwrContext* resampler = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        var output = new List<float>(sampleRate * 2 * 8);
        long maxSamples = (long)sampleRate * 2 * Math.Max(1, maxSeconds);

        // Single-slot output plane descriptor reused for every resampled frame.
        byte** destination = stackalloc byte*[1];

        try
        {
            VideoDecoderService.EnsureFfmpegInitialized();

            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet is null || frame is null)
            {
                return null;
            }

            int result = ffmpeg.avformat_open_input(&format, filePath, null, null);
            if (result < 0 || format is null)
            {
                return null;
            }

            if (ffmpeg.avformat_find_stream_info(format, null) < 0)
            {
                return null;
            }

            int streamIndex = ffmpeg.av_find_best_stream(
                format,
                AVMediaType.AVMEDIA_TYPE_AUDIO,
                -1,
                -1,
                null,
                0);

            if (streamIndex < 0)
            {
                return null;
            }

            AVStream* stream = format->streams[streamIndex];
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder is null)
            {
                return null;
            }

            codecContext = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecContext is null)
            {
                return null;
            }

            if (ffmpeg.avcodec_parameters_to_context(codecContext, stream->codecpar) < 0)
            {
                return null;
            }

            codecContext->pkt_timebase = stream->time_base;

            if (ffmpeg.avcodec_open2(codecContext, decoder, null) < 0)
            {
                return null;
            }

            bool reachedLimit = false;

            while (!reachedLimit)
            {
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
                    if (sendResult < 0)
                    {
                        continue;
                    }

                    while (true)
                    {
                        int receiveResult = ffmpeg.avcodec_receive_frame(codecContext, frame);
                        if (receiveResult == ffmpeg.AVERROR_EOF || receiveResult == -ffmpeg.EAGAIN)
                        {
                            break;
                        }

                        if (receiveResult < 0)
                        {
                            break;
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
                            }

                            if (resampler is null)
                            {
                                return output.Count > 0 ? output.ToArray() : null;
                            }

                            int outSamples = ffmpeg.swr_get_out_samples(resampler, frame->nb_samples);
                            if (outSamples <= 0)
                            {
                                continue;
                            }

                            byte* buffer = (byte*)ffmpeg.av_malloc((ulong)outSamples * 8);
                            if (buffer is null)
                            {
                                return output.Count > 0 ? output.ToArray() : null;
                            }

                            try
                            {
                                destination[0] = buffer;

                                int converted = ffmpeg.swr_convert(
                                    resampler,
                                    destination,
                                    outSamples,
                                    frame->extended_data,
                                    frame->nb_samples);

                                if (converted > 0)
                                {
                                    float* samples = (float*)buffer;
                                    int total = converted * 2;
                                    for (int i = 0; i < total && output.Count < maxSamples; i++)
                                    {
                                        output.Add(samples[i]);
                                    }
                                }
                            }
                            finally
                            {
                                ffmpeg.av_free(buffer);
                            }

                            if (output.Count >= maxSamples)
                            {
                                reachedLimit = true;
                                break;
                            }
                        }
                        finally
                        {
                            ffmpeg.av_frame_unref(frame);
                        }
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            return output.Count > 0 ? output.ToArray() : null;
        }
        finally
        {
            if (resampler is not null)
            {
                ffmpeg.swr_free(&resampler);
            }

            if (codecContext is not null)
            {
                ffmpeg.avcodec_free_context(&codecContext);
            }

            if (format is not null)
            {
                ffmpeg.avformat_close_input(&format);
            }

            if (packet is not null)
            {
                ffmpeg.av_packet_free(&packet);
            }

            if (frame is not null)
            {
                ffmpeg.av_frame_free(&frame);
            }
        }
    }

    private static SwrContext* CreateResampler(AVFrame* frame, int sampleRate)
    {
        AVChannelLayout outputLayout;
        ffmpeg.av_channel_layout_default(&outputLayout, 2);

        AVChannelLayout inputLayout = frame->ch_layout;
        if (inputLayout.nb_channels <= 0)
        {
            ffmpeg.av_channel_layout_default(&inputLayout, 2);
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
