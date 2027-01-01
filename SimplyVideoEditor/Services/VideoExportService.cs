using System.Diagnostics;
using System.Globalization;
using System.IO;
using SkiaSharp;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>Progress of a running export: percentage 0..100 and a human readable status.</summary>
public readonly record struct ExportProgress(double Percent, string Status);

/// <summary>
/// Renders the project into an MP4 file in the background. Frames are composited with
/// <see cref="FrameCompositorService"/> and streamed as raw BGRA data into ffmpeg.exe,
/// while the mixed project audio is first written to a temporary WAV file.
/// </summary>
public static class VideoExportService
{
    private const string PreferredFfmpegPath = @"D:\progs\ffmpeg\bin\ffmpeg.exe";

    private static readonly SKSamplingOptions Scaling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    public static Task ExportAsync(
        EditorProject project,
        ExportSettings settings,
        string outputPath,
        FrameCompositorService compositor,
        AudioPlaybackService audio,
        IProgress<ExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);

        // Work on a snapshot: the user may keep editing the timeline while rendering
        // and ObservableCollection must not be enumerated from a background thread.
        var snapshot = SnapshotProject(project);

        return Task.Run(
            () => Export(snapshot, settings, outputPath, compositor, audio, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Creates a detached copy of the project so background threads (export, preview
    /// rendering) can enumerate tracks and clips without racing UI-thread edits.
    /// </summary>
    internal static EditorProject SnapshotProject(EditorProject source)
    {
        var copy = new EditorProject
        {
            Width = source.Width,
            Height = source.Height,
            Fps = source.Fps
        };

        copy.Tracks.Clear();

        foreach (var track in source.Tracks.OrderBy(t => t.LayerIndex))
        {
            var trackCopy = new Track(track.LayerIndex, track.Name, track.Kind);
            foreach (var clip in track.Clips)
            {
                trackCopy.Clips.Add(CloneClip(clip));
            }

            copy.Tracks.Add(trackCopy);
        }

        return copy;
    }

    private static TimelineClip CloneClip(TimelineClip source)
    {
        TimelineClip copy = source switch
        {
            TextClip text => new TextClip
            {
                Text = text.Text,
                FontSize = text.FontSize,
                TextColorHex = text.TextColorHex,
                PositionX = text.PositionX,
                PositionY = text.PositionY
            },
            AudioClip => new AudioClip(),
            ImageClip => new ImageClip(),
            _ => new VideoClip()
        };

        copy.Id = source.Id;
        copy.LinkedGroupId = source.LinkedGroupId;
        copy.Name = source.Name;
        copy.FilePath = source.FilePath;
        copy.StartTime = source.StartTime;
        copy.Duration = source.Duration;
        copy.SourceOffset = source.SourceOffset;
        copy.Opacity = source.Opacity;
        copy.FadeInDuration = source.FadeInDuration;
        copy.FadeOutDuration = source.FadeOutDuration;
        copy.Volume = source.Volume;
        copy.FadeInIsManual = source.FadeInIsManual;
        copy.FadeOutIsManual = source.FadeOutIsManual;

        if (copy is VideoClip visual && source is VideoClip sourceVisual)
        {
            visual.ScaleX = sourceVisual.ScaleX;
            visual.ScaleY = sourceVisual.ScaleY;
            visual.OffsetX = sourceVisual.OffsetX;
            visual.OffsetY = sourceVisual.OffsetY;
            visual.IsGrayscale = sourceVisual.IsGrayscale;
        }

        return copy;
    }

    private static void Export(
        EditorProject project,
        ExportSettings settings,
        string outputPath,
        FrameCompositorService compositor,
        AudioPlaybackService audio,
        IProgress<ExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(compositor);
        ArgumentNullException.ThrowIfNull(audio);

        cancellationToken.ThrowIfCancellationRequested();

        var duration = project.Duration;
        if (duration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Проект пуст: добавьте клипы на таймлайн перед экспортом.");
        }

        // yuv420p requires even frame dimensions.
        int width = MakeEven(Math.Max(2, settings.Width));
        int height = MakeEven(Math.Max(2, settings.Height));
        double fps = Math.Max(1.0, settings.Fps);
        long totalFrames = Math.Max(1L, (long)Math.Ceiling(duration.TotalSeconds * fps));
        double audioSeconds = totalFrames / fps;

        string ffmpegPath = ResolveFfmpegPath();
        string encoder = settings.Encoder == ExportEncoder.Nvenc && IsEncoderAvailable(ffmpegPath, "h264_nvenc")
            ? "h264_nvenc"
            : "libx264";

        if (settings.Encoder == ExportEncoder.Nvenc && encoder != "h264_nvenc")
        {
            progress?.Report(new ExportProgress(0.0, "NVIDIA-кодировщик недоступен — используется libx264"));
        }

        string tempWavePath = Path.Combine(
            Path.GetTempPath(),
            $"SimplyVideoEditor_{Guid.NewGuid():N}.wav");

        bool completed = false;

        try
        {
            progress?.Report(new ExportProgress(0.0, "Подготовка звука..."));

            audio.WriteProjectAudioToWave(
                project,
                tempWavePath,
                audioSeconds,
                cancellationToken,
                value => progress?.Report(new ExportProgress(value * 3.0, "Микширование звука...")));

            cancellationToken.ThrowIfCancellationRequested();

            using var ffmpeg = StartFfmpeg(
                ffmpegPath,
                BuildArguments(settings, encoder, width, height, fps, tempWavePath, outputPath),
                out var errorReader);

            try
            {
                // The export surface is created in physical output pixels; FFmpeg is
                // told exactly the same -video_size, so no DPI or timeline-zoom factor
                // can influence the encoded frame size.
                using var target = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(target);
                using var drawPaint = new SKPaint { IsAntialias = true };
                using var registration = cancellationToken.Register(() => KillQuietly(ffmpeg));

                Stream input = ffmpeg.StandardInput.BaseStream;

                for (long frameIndex = 0; frameIndex < totalFrames; frameIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var time = TimeSpan.FromSeconds(frameIndex / fps);
                    using var source = compositor.RenderFrame(project, time, width, height);

                    if (source.Width == width && source.Height == height)
                    {
                        // Pixel-exact path: the compositor already produced a frame in
                        // the output resolution, so the pixels go to FFmpeg untouched
                        // (no second scaling pass, no resampling blur).
                        WriteBitmapRows(input, source, width * 4);
                    }
                    else
                    {
                        canvas.Clear(SKColors.Black);

                        if (source.Width > 0 && source.Height > 0)
                        {
                            var destination = FrameCompositorService.CalculateFitRect(
                                source.Width,
                                source.Height,
                                width,
                                height);
                            canvas.DrawBitmap(source, destination, Scaling, drawPaint);
                        }

                        canvas.Flush();
                        WriteBitmapRows(input, target, width * 4);
                    }

                    double percent = Math.Min(99.0, (frameIndex + 1) * 100.0 / totalFrames);
                    progress?.Report(new ExportProgress(
                        percent,
                        $"Рендер: {percent:F0}% (кадр {frameIndex + 1} из {totalFrames})"));
                }

                ffmpeg.StandardInput.Close();

                if (!ffmpeg.WaitForExit(120_000))
                {
                    KillQuietly(ffmpeg);
                    throw new InvalidOperationException("FFmpeg не завершил кодирование за отведённое время.");
                }

                string errorText = errorReader.GetAwaiter().GetResult();
                if (ffmpeg.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        "FFmpeg завершил работу с ошибкой:" + Environment.NewLine + TrimError(errorText));
                }

                completed = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                KillQuietly(ffmpeg);
                string errorText = SafeReadError(errorReader);
                throw new InvalidOperationException(
                    "FFmpeg не смог закодировать видео." + Environment.NewLine + TrimError(errorText),
                    ex);
            }
            finally
            {
                KillQuietly(ffmpeg);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        finally
        {
            TryDeleteFile(tempWavePath);

            // Never leave a broken half-rendered file behind.
            if (!completed)
            {
                TryDeleteFile(outputPath);
            }
        }
    }

    private static List<string> BuildArguments(
        ExportSettings settings,
        string encoder,
        int width,
        int height,
        double fps,
        string wavePath,
        string outputPath)
    {
        string fpsText = fps.ToString("0.###", CultureInfo.InvariantCulture);
        double bitrate = settings.EffectiveBitrateMbps;
        string bitrateText = bitrate.ToString("0.###", CultureInfo.InvariantCulture);
        string maxRateText = (bitrate * 1.5).ToString("0.###", CultureInfo.InvariantCulture);
        string bufferText = (bitrate * 2.0).ToString("0.###", CultureInfo.InvariantCulture);

        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-y",
            "-f", "rawvideo",
            "-pixel_format", "bgra",
            // Must match the SKBitmap produced by the render loop exactly: same even
            // width/height, no additional scaling filter is applied by FFmpeg.
            "-video_size", $"{width}x{height}",
            "-framerate", fpsText,
            "-i", "pipe:0",
            "-i", wavePath,
            "-map", "0:v:0",
            "-map", "1:a:0",
            "-c:v", encoder
        };

        if (encoder == "libx264")
        {
            string preset = settings.Quality switch
            {
                ExportQuality.High => "slow",
                ExportQuality.Standard => "medium",
                _ => "veryfast"
            };
            args.Add("-preset");
            args.Add(preset);
        }

        args.AddRange(new[]
        {
            "-b:v", $"{bitrateText}M",
            "-maxrate", $"{maxRateText}M",
            "-bufsize", $"{bufferText}M",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "192k",
            "-shortest",
            "-movflags", "+faststart",
            outputPath
        });

        return args;
    }

    private static Process StartFfmpeg(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        out Task<string> errorReader)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("Не удалось запустить ffmpeg.exe.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        errorReader = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static unsafe void WriteBitmapRows(Stream destination, SKBitmap bitmap, int rowBytes)
    {
        byte* pixels = (byte*)bitmap.GetPixels();
        for (int y = 0; y < bitmap.Height; y++)
        {
            destination.Write(new ReadOnlySpan<byte>(pixels + (long)y * bitmap.RowBytes, rowBytes));
        }
    }

    private static string ResolveFfmpegPath()
    {
        if (File.Exists(PreferredFfmpegPath))
        {
            return PreferredFfmpegPath;
        }

        string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(local))
        {
            return local;
        }

        if (!string.IsNullOrWhiteSpace(VideoDecoderService.ResolvedFfmpegRoot))
        {
            string resolved = Path.Combine(VideoDecoderService.ResolvedFfmpegRoot, "ffmpeg.exe");
            if (File.Exists(resolved))
            {
                return resolved;
            }
        }

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry.Trim().Trim('"'), "ffmpeg.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        // Last resort: let the OS resolve ffmpeg.exe through PATH.
        return "ffmpeg.exe";
    }

    private static bool IsEncoderAvailable(string ffmpegPath, string encoderName)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var argument in new[]
                     {
                         "-hide_banner", "-loglevel", "error",
                         "-f", "lavfi", "-i", "color=c=black:s=256x144:r=30:d=0.05",
                         "-c:v", encoderName,
                         "-f", "null", "-"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            // Actually initialise the encoder (NVENC fails when no supported GPU/driver is present).
            var errorTask = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEnd();
            _ = errorTask.GetAwaiter().GetResult();

            if (!process.WaitForExit(15000))
            {
                KillQuietly(process);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"VideoExportService.IsEncoderAvailable: {ex.Message}");
            return false;
        }
    }

    private static int MakeEven(int value)
    {
        return value % 2 == 0 ? value : value - 1;
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process may have already exited.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"VideoExportService.TryDeleteFile: {ex.Message}");
        }
    }

    private static string TrimError(string error)
    {
        error = error.Trim();
        if (error.Length == 0)
        {
            return "(без описания)";
        }

        return error.Length <= 1200 ? error : error[^1200..];
    }

    private static string SafeReadError(Task<string> errorReader)
    {
        try
        {
            return errorReader.GetAwaiter().GetResult();
        }
        catch
        {
            return string.Empty;
        }
    }
}
