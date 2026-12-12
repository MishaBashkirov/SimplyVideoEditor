using System.Diagnostics;
using System.IO;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Plays the audio of the project through NAudio: mixes every audible clip into a
/// single 44.1 kHz stereo stream and feeds it to a <see cref="WaveOut"/> device.
/// Clips are positioned on the timeline by StartTime/SourceOffset and their volume
/// follows the clip volume combined with the fade-in/fade-out envelopes.
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    public const int SampleRate = 44100;
    public const int Channels = 2;

    /// <summary>Upper limit of decoded audio per file (10 minutes) to keep memory usage sane.</summary>
    private const int MaxDecodedSeconds = 600;

    private readonly object _sync = new();
    private readonly Dictionary<string, float[]?> _cache = new(StringComparer.OrdinalIgnoreCase);

    private WaveOut? _output;
    private bool _disposed;

    /// <summary>Human readable description of the last audio error, or null after success.</summary>
    public string? LastError { get; private set; }

    /// <summary>True while the output device is actually playing samples.</summary>
    public bool IsPlaying => _output is not null && _output.PlaybackState == PlaybackState.Playing;

    /// <summary>
    /// Starts playback of all clips that are audible from <paramref name="position"/>.
    /// Calling it again restarts the mix at the new position (used for seeking).
    /// </summary>
    public void Start(EditorProject project, TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(project);

        Stop();

        try
        {
            var inputs = BuildInputs(project, position);
            if (inputs.Count == 0)
            {
                return;
            }

            var format = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
            var mixer = new MixingSampleProvider(format)
            {
                ReadFully = true
            };

            foreach (var input in inputs)
            {
                mixer.AddMixerInput(input);
            }

            // 60 ms total latency (3 x 20 ms buffers) keeps the sound glued to the video.
            var output = new WaveOut
            {
                BufferMilliseconds = 20,
                NumberOfBuffers = 3
            };

            output.Init(mixer.ToWaveProvider());
            output.Play();

            _output = output;
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Debug.WriteLine($"AudioPlaybackService.Start: {ex}");
            Stop();
        }
    }

    /// <summary>Stops playback and releases the output device.</summary>
    public void Stop()
    {
        var output = _output;
        _output = null;
        if (output is null)
        {
            return;
        }

        try
        {
            output.Stop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioPlaybackService.Stop: {ex.Message}");
        }

        output.Dispose();
    }

    private List<ISampleProvider> BuildInputs(EditorProject project, TimeSpan position)
    {
        var inputs = new List<ISampleProvider>();
        double playbackStart = Math.Max(0.0, position.TotalSeconds);

        // Video clips stay silent only while their linked audio clip actually exists.
        var linkedAudioGroups = new HashSet<Guid>();
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip is AudioClip && clip.LinkedGroupId is { } groupId)
                {
                    linkedAudioGroups.Add(groupId);
                }
            }
        }

        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!HasAudio(clip, linkedAudioGroups) || string.IsNullOrWhiteSpace(clip.FilePath))
                {
                    continue;
                }

                double clipStart = clip.StartTime.TotalSeconds;
                double clipDuration = clip.Duration.TotalSeconds;
                double clipEnd = clipStart + clipDuration;
                if (clipEnd <= playbackStart)
                {
                    continue;
                }

                var samples = GetSamples(clip.FilePath);
                if (samples is null || samples.Length < Channels)
                {
                    continue;
                }

                double offsetInClip = Math.Max(0.0, playbackStart - clipStart);
                double startDelay = Math.Max(0.0, clipStart - playbackStart);
                double sourceStart = clip.SourceOffset.TotalSeconds + offsetInClip;
                double sourceAvailable = samples.Length / (double)(SampleRate * Channels) - sourceStart;
                if (sourceAvailable <= 0.0)
                {
                    continue;
                }

                double take = Math.Min(clipDuration - offsetInClip, sourceAvailable);
                if (take <= 0.0)
                {
                    continue;
                }

                inputs.Add(new ClipAudioSampleProvider(
                    samples,
                    sourceStart,
                    startDelay,
                    take,
                    offsetInClip,
                    clipDuration,
                    clip.FadeInDuration.TotalSeconds,
                    clip.FadeOutDuration.TotalSeconds,
                    clip.Volume));
            }
        }

        return inputs;
    }

    /// <summary>
    /// Renders the whole project audio (from 00:00:00 to <paramref name="durationSeconds"/>)
    /// into a temporary 16-bit PCM WAV file. Linked video/audio groups and fade envelopes
    /// are handled exactly like during preview playback.
    /// </summary>
    public void WriteProjectAudioToWave(
        EditorProject project,
        string wavPath,
        double durationSeconds,
        CancellationToken cancellationToken,
        Action<double>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);

        var format = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        var mixer = new MixingSampleProvider(format)
        {
            ReadFully = true
        };

        foreach (var input in BuildInputs(project, TimeSpan.Zero))
        {
            mixer.AddMixerInput(input);
        }

        long totalFrames = Math.Max(1L, (long)Math.Round(Math.Max(0.0, durationSeconds) * SampleRate));
        var buffer = new float[SampleRate * Channels];

        using var writer = new WaveFileWriter(wavPath, new WaveFormat(SampleRate, 16, Channels));
        long writtenFrames = 0L;

        while (writtenFrames < totalFrames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int frames = (int)Math.Min(SampleRate, totalFrames - writtenFrames);
            int sampleCount = frames * Channels;

            Array.Clear(buffer, 0, sampleCount);
            int read = mixer.Read(buffer.AsSpan(0, sampleCount));
            if (read < sampleCount)
            {
                Array.Clear(buffer, Math.Max(0, read), sampleCount - Math.Max(0, read));
            }

            writer.WriteSamples(buffer, 0, sampleCount);
            writtenFrames += frames;
            progress?.Invoke(writtenFrames / (double)totalFrames);
        }
    }

    private static bool HasAudio(TimelineClip clip, HashSet<Guid> linkedAudioGroups)
    {
        if (clip is TextClip || clip.Duration <= TimeSpan.Zero)
        {
            return false;
        }

        if (clip is AudioClip)
        {
            return true;
        }

        if (clip is VideoClip video)
        {
            // A video clip whose linked audio clip is present must stay silent: its
            // sound is played once, from the paired AudioClip on the audio track.
            bool hasLinkedAudio = video.LinkedGroupId is { } groupId && linkedAudioGroups.Contains(groupId);

            return !hasLinkedAudio &&
                   !string.IsNullOrWhiteSpace(video.FilePath) &&
                   !VideoDecoderService.IsImageFile(video.FilePath);
        }

        return false;
    }

    /// <summary>Returns decoded stereo float samples for a file (cached).</summary>
    private float[]? GetSamples(string filePath)
    {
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
            if (_cache.TryGetValue(fullPath, out var cached))
            {
                return cached;
            }

            var samples = DecodeFile(fullPath);
            _cache[fullPath] = samples;
            return samples;
        }
    }

    private float[]? DecodeFile(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        // Windows Media Foundation is fast and handles MP3/WAV/MP4/M4A, but it has no
        // built-in AVI splitter, so FFmpeg is used as a fallback for such containers.
        try
        {
            var samples = DecodeWithMediaFoundation(fullPath);
            if (samples is { Length: > 0 })
            {
                return samples;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioPlaybackService (MediaFoundation): {ex.Message}");
        }

        try
        {
            var samples = FfmpegAudioDecoder.DecodeToStereoFloat(fullPath, SampleRate, MaxDecodedSeconds);
            if (samples is { Length: > 0 })
            {
                LastError = null;
                return samples;
            }

            LastError = $"Не удалось декодировать звук: {fullPath}";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Debug.WriteLine($"AudioPlaybackService (FFmpeg): {ex}");
        }

        return null;
    }

    private static float[]? DecodeWithMediaFoundation(string fullPath)
    {
        MediaFoundationApi.Startup();

        using var reader = new MediaFoundationReader(fullPath);
        ISampleProvider provider = reader.ToSampleProvider();

        if (provider.WaveFormat.Channels != Channels)
        {
            provider = new StereoAdapterSampleProvider(provider);
        }

        if (provider.WaveFormat.SampleRate != SampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, SampleRate);
        }

        var result = new List<float>(SampleRate * Channels * 4);
        var buffer = new float[SampleRate * Channels];
        long maxSamples = (long)SampleRate * Channels * MaxDecodedSeconds;

        while (true)
        {
            int read = provider.Read(buffer.AsSpan());
            if (read <= 0)
            {
                break;
            }

            for (int i = 0; i < read && result.Count < maxSamples; i++)
            {
                result.Add(buffer[i]);
            }

            if (result.Count >= maxSamples)
            {
                break;
            }
        }

        if (result.Count % Channels != 0)
        {
            result.RemoveAt(result.Count - 1);
        }

        return result.Count > 0 ? result.ToArray() : null;
    }

    /// <summary>
    /// Plays a slice of an in-memory stereo buffer, delayed to the clip start and
    /// attenuated by the clip volume and its fade envelopes.
    /// </summary>
    private sealed class ClipAudioSampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private readonly long _sourceStartFrame;
        private readonly long _delayFrames;
        private readonly long _takeFrames;
        private readonly double _localStartSeconds;
        private readonly double _clipDurationSeconds;
        private readonly double _fadeInSeconds;
        private readonly double _fadeOutSeconds;
        private readonly double _volume;

        private long _framesRead;
        private bool _finished;

        public ClipAudioSampleProvider(
            float[] samples,
            double sourceStartSeconds,
            double delaySeconds,
            double takeSeconds,
            double localStartSeconds,
            double clipDurationSeconds,
            double fadeInSeconds,
            double fadeOutSeconds,
            double volume)
        {
            _samples = samples;
            _sourceStartFrame = (long)Math.Round(sourceStartSeconds * SampleRate);
            _delayFrames = (long)Math.Round(delaySeconds * SampleRate);
            _takeFrames = (long)Math.Round(takeSeconds * SampleRate);
            _localStartSeconds = localStartSeconds;
            _clipDurationSeconds = clipDurationSeconds;
            _fadeInSeconds = Math.Max(0.0, fadeInSeconds);
            _fadeOutSeconds = Math.Max(0.0, fadeOutSeconds);
            _volume = Math.Clamp(volume, 0.0, 1.0);

            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            if (_finished || buffer.Length < Channels)
            {
                return 0;
            }

            int requestedFrames = buffer.Length / Channels;
            int written = 0;

            for (int i = 0; i < requestedFrames; i++)
            {
                long playbackFrame = _framesRead + i;
                long clipFrame = playbackFrame - _delayFrames;

                float left = 0f;
                float right = 0f;

                if (clipFrame >= 0 && clipFrame < _takeFrames)
                {
                    long sampleIndex = (_sourceStartFrame + clipFrame) * Channels;
                    if (sampleIndex >= 0 && sampleIndex + 1 < _samples.Length)
                    {
                        double localSeconds = _localStartSeconds + clipFrame / (double)SampleRate;
                        double gain = _volume;

                        if (_fadeInSeconds > 0.0 && localSeconds < _fadeInSeconds)
                        {
                            gain *= localSeconds / _fadeInSeconds;
                        }

                        double timeToEnd = _clipDurationSeconds - localSeconds;
                        if (_fadeOutSeconds > 0.0 && timeToEnd < _fadeOutSeconds)
                        {
                            gain *= Math.Max(0.0, timeToEnd / _fadeOutSeconds);
                        }

                        if (gain > 0.0)
                        {
                            left = (float)(_samples[sampleIndex] * gain);
                            right = (float)(_samples[sampleIndex + 1] * gain);
                        }
                    }
                }

                buffer[written++] = left;
                buffer[written++] = right;
            }

            _framesRead += requestedFrames;

            if (_framesRead >= _delayFrames + _takeFrames)
            {
                // The next read returns zero, which makes the mixer drop this input.
                _finished = true;
            }

            return written;
        }
    }

    /// <summary>Converts mono or multi-channel audio to interleaved stereo.</summary>
    private sealed class StereoAdapterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _sourceChannels;
        private float[] _buffer = Array.Empty<float>();

        public StereoAdapterSampleProvider(ISampleProvider source)
        {
            _source = source;
            _sourceChannels = Math.Max(1, source.WaveFormat.Channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, Channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            int frames = buffer.Length / Channels;
            if (frames <= 0)
            {
                return 0;
            }

            int required = frames * _sourceChannels;
            if (_buffer.Length < required)
            {
                _buffer = new float[required];
            }

            int read = _source.Read(_buffer.AsSpan(0, required));
            int sourceFrames = read / _sourceChannels;

            for (int frame = 0; frame < sourceFrames; frame++)
            {
                int baseIndex = frame * _sourceChannels;
                float left;
                float right;

                if (_sourceChannels == 1)
                {
                    left = right = _buffer[baseIndex];
                }
                else
                {
                    left = _buffer[baseIndex];
                    right = _buffer[baseIndex + 1];

                    // Simple fold-down of the centre channel of a 5.1/7.1 stream.
                    if (_sourceChannels >= 6)
                    {
                        float center = _buffer[baseIndex + 2] * 0.707f;
                        left += center;
                        right += center;
                    }
                }

                buffer[frame * Channels] = left;
                buffer[frame * Channels + 1] = right;
            }

            return sourceFrames * Channels;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        lock (_sync)
        {
            _cache.Clear();
        }
    }
}
