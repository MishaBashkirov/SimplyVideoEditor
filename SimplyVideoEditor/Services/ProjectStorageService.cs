using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimplyVideoEditor.Models;

namespace SimplyVideoEditor.Services;

/// <summary>
/// Saves and loads editor projects in the native <c>.sve</c> format: human readable
/// JSON with DTO models for tracks and concrete clip types (video, audio, image, text).
/// </summary>
public sealed class ProjectStorageService
{
    public const string FileExtension = ".sve";

    public const string FileFilter =
        "Проект SimplyVideoEditor (*.sve)|*.sve|Все файлы (*.*)|*.*";

    private const string FormatIdentifier = "SimplyVideoEditor";
    private const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Writes the whole project (format, tracks, clips and the magnetic timeline mode)
    /// into a <c>.sve</c> file.
    /// </summary>
    public void Save(EditorProject project, string filePath, bool isAutoRippleEnabled)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Не указан путь к файлу проекта.", nameof(filePath));
        }

        var document = new ProjectFileDto
        {
            Format = FormatIdentifier,
            Version = CurrentFormatVersion,
            Width = project.Width,
            Height = project.Height,
            Fps = project.Fps,
            IsAutoRippleEnabled = isAutoRippleEnabled,
            MediaPool = project.MediaPoolPaths.ToList(),
            Tracks = project.Tracks.Select(ToDto).ToList()
        };

        string json = JsonSerializer.Serialize(document, SerializerOptions);

        string fullPath = Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // File.WriteAllText writes UTF-8 without a BOM, which keeps the JSON clean.
        File.WriteAllText(fullPath, json);
    }

    /// <summary>
    /// Reads a <c>.sve</c> file and restores the project model. The returned result also
    /// lists source media files that are missing from disk; loading still succeeds.
    /// </summary>
    public ProjectLoadResult Load(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Не указан путь к файлу проекта.", nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Файл проекта не найден.", filePath);
        }

        ProjectFileDto? document;
        try
        {
            string json = File.ReadAllText(filePath);
            document = JsonSerializer.Deserialize<ProjectFileDto>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Файл проекта повреждён или имеет неверный формат.", ex);
        }

        if (document is null)
        {
            throw new InvalidDataException("Файл проекта пуст.");
        }

        if (!string.Equals(document.Format, FormatIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Файл не является проектом SimplyVideoEditor.");
        }

        if (document.Version > CurrentFormatVersion)
        {
            throw new InvalidDataException(
                $"Версия файла проекта ({document.Version}) не поддерживается этой версией программы.");
        }

        var project = new EditorProject
        {
            Width = document.Width > 0 ? document.Width : EditorProject.DefaultWidth,
            Height = document.Height > 0 ? document.Height : EditorProject.DefaultHeight,
            Fps = document.Fps > 0 ? document.Fps : EditorProject.DefaultFps
        };

        project.Tracks.Clear();

        var missingFiles = new List<string>();
        var seenMissingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Restore the Media Pool path list. Older projects do not have this section.
        if (document.MediaPool is { Count: > 0 })
        {
            var seenPoolPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in document.MediaPool)
            {
                if (string.IsNullOrWhiteSpace(path) || !seenPoolPaths.Add(path))
                {
                    continue;
                }

                project.MediaPoolPaths.Add(path);

                if (!File.Exists(path) && seenMissingFiles.Add(path))
                {
                    missingFiles.Add(path);
                }
            }
        }

        var trackDtos = document.Tracks ?? new List<TrackDto>();
        foreach (var trackDto in trackDtos.OrderBy(t => t.LayerIndex))
        {
            var track = new Track
            {
                LayerIndex = project.Tracks.Count,
                Name = string.IsNullOrWhiteSpace(trackDto.Name) ? "Дорожка" : trackDto.Name,
                Kind = Enum.IsDefined(trackDto.Kind) ? trackDto.Kind : TrackKind.Video
            };

            foreach (var clipDto in trackDto.Clips ?? new List<ClipDto>())
            {
                var clip = FromDto(clipDto);
                track.Clips.Add(clip);

                if (clip is not TextClip &&
                    !string.IsNullOrWhiteSpace(clip.FilePath) &&
                    !File.Exists(clip.FilePath) &&
                    seenMissingFiles.Add(clip.FilePath))
                {
                    missingFiles.Add(clip.FilePath);
                }
            }

            project.Tracks.Add(track);
        }

        // A file without tracks is unusual, but the editor must still open a usable project.
        if (project.Tracks.Count == 0)
        {
            foreach (var fallbackTrack in new EditorProject().Tracks)
            {
                project.Tracks.Add(fallbackTrack);
            }
        }

        return new ProjectLoadResult(project, document.IsAutoRippleEnabled, missingFiles);
    }

    private static TrackDto ToDto(Track track)
    {
        return new TrackDto
        {
            LayerIndex = track.LayerIndex,
            Name = track.Name,
            Kind = track.Kind,
            Clips = track.Clips.Select(ToDto).ToList()
        };
    }

    private static ClipDto ToDto(TimelineClip clip)
    {
        var dto = new ClipDto
        {
            Type = clip switch
            {
                TextClip => ClipTypes.Text,
                AudioClip => ClipTypes.Audio,
                ImageClip => ClipTypes.Image,
                _ => ClipTypes.Video
            },
            Id = clip.Id,
            LinkedGroupId = clip.LinkedGroupId,
            Name = clip.Name,
            FilePath = clip.FilePath,
            StartTime = clip.StartTime,
            Duration = clip.Duration,
            SourceOffset = clip.SourceOffset,
            Opacity = clip.Opacity,
            Volume = clip.Volume,
            FadeInDuration = clip.FadeInDuration,
            FadeOutDuration = clip.FadeOutDuration,
            FadeInIsManual = clip.FadeInIsManual,
            FadeOutIsManual = clip.FadeOutIsManual
        };

        if (clip is TextClip text)
        {
            dto.Text = text.Text;
            dto.FontSize = text.FontSize;
            dto.TextColorHex = text.TextColorHex;
            dto.PositionX = text.PositionX;
            dto.PositionY = text.PositionY;
        }

        if (clip is VideoClip visual)
        {
            dto.ScaleX = visual.ScaleX;
            dto.ScaleY = visual.ScaleY;

            // Keep the pre-2.1 uniform "scale" field for files that are read by older
            // builds; it only makes sense while both axes are equal.
            if (Math.Abs(visual.ScaleX - visual.ScaleY) < 0.0001)
            {
                dto.Scale = visual.ScaleX;
            }

            dto.OffsetX = visual.OffsetX;
            dto.OffsetY = visual.OffsetY;

            if (visual.IsGrayscale)
            {
                dto.IsGrayscale = true;
            }
        }

        return dto;
    }

    private static TimelineClip FromDto(ClipDto dto)
    {
        TimelineClip clip = (dto.Type ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            ClipTypes.Audio => new AudioClip(),
            ClipTypes.Image => new ImageClip(),
            ClipTypes.Text => new TextClip(),
            _ => new VideoClip()
        };

        clip.Id = dto.Id != Guid.Empty ? dto.Id : Guid.NewGuid();
        clip.LinkedGroupId = dto.LinkedGroupId;
        clip.Name = dto.Name ?? string.Empty;
        clip.FilePath = string.IsNullOrWhiteSpace(dto.FilePath) ? null : dto.FilePath;
        clip.StartTime = dto.StartTime < TimeSpan.Zero ? TimeSpan.Zero : dto.StartTime;
        clip.Duration = dto.Duration > TimeSpan.Zero
            ? dto.Duration
            : TimeSpan.FromSeconds(5);
        clip.SourceOffset = dto.SourceOffset < TimeSpan.Zero ? TimeSpan.Zero : dto.SourceOffset;
        clip.Opacity = dto.Opacity;
        clip.Volume = dto.Volume;
        clip.FadeInDuration = dto.FadeInDuration < TimeSpan.Zero ? TimeSpan.Zero : dto.FadeInDuration;
        clip.FadeOutDuration = dto.FadeOutDuration < TimeSpan.Zero ? TimeSpan.Zero : dto.FadeOutDuration;
        clip.FadeInIsManual = dto.FadeInIsManual;
        clip.FadeOutIsManual = dto.FadeOutIsManual;

        if (clip is TextClip text)
        {
            text.Text = dto.Text ?? string.Empty;
            text.FontSize = dto.FontSize is > 0 ? dto.FontSize.Value : 48.0;
            text.TextColorHex = string.IsNullOrWhiteSpace(dto.TextColorHex)
                ? "#FFFFFFFF"
                : dto.TextColorHex;
            text.PositionX = Math.Clamp(dto.PositionX ?? 0.5, 0.0, 1.0);
            text.PositionY = Math.Clamp(dto.PositionY ?? 0.5, 0.0, 1.0);
        }

        if (clip is VideoClip visual)
        {
            // Older projects only have the uniform "scale" field; fall back to it so files
            // saved by version 2.1 open exactly as they looked. Files from before any
            // transform support default to the fit-to-frame appearance.
            double legacyScale = dto.Scale ?? 1.0;
            visual.ScaleX = dto.ScaleX ?? legacyScale;
            visual.ScaleY = dto.ScaleY ?? legacyScale;
            visual.OffsetX = dto.OffsetX ?? 0.0;
            visual.OffsetY = dto.OffsetY ?? 0.0;
            visual.IsGrayscale = dto.IsGrayscale ?? false;
        }

        return clip;
    }

    /// <summary>Serialized concrete clip kind stored in the "type" field.</summary>
    private static class ClipTypes
    {
        public const string Video = "video";
        public const string Audio = "audio";
        public const string Image = "image";
        public const string Text = "text";
    }

    private sealed class ProjectFileDto
    {
        public string? Format { get; set; }

        public int Version { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public double Fps { get; set; }

        public bool IsAutoRippleEnabled { get; set; } = true;

        public List<string>? MediaPool { get; set; }

        public List<TrackDto>? Tracks { get; set; }
    }

    private sealed class TrackDto
    {
        public int LayerIndex { get; set; }

        public string? Name { get; set; }

        public TrackKind Kind { get; set; }

        public List<ClipDto>? Clips { get; set; }
    }

    private sealed class ClipDto
    {
        public string? Type { get; set; }

        public Guid Id { get; set; }

        public Guid? LinkedGroupId { get; set; }

        public string? Name { get; set; }

        public string? FilePath { get; set; }

        public TimeSpan StartTime { get; set; }

        public TimeSpan Duration { get; set; }

        public TimeSpan SourceOffset { get; set; }

        public double Opacity { get; set; } = 1.0;

        public double Volume { get; set; } = 1.0;

        public TimeSpan FadeInDuration { get; set; }

        public TimeSpan FadeOutDuration { get; set; }

        public bool FadeInIsManual { get; set; }

        public bool FadeOutIsManual { get; set; }

        public string? Text { get; set; }

        public double? FontSize { get; set; }

        public string? TextColorHex { get; set; }

        public double? PositionX { get; set; }

        public double? PositionY { get; set; }

        public double? Scale { get; set; }

        public double? ScaleX { get; set; }

        public double? ScaleY { get; set; }

        public double? OffsetX { get; set; }

        public double? OffsetY { get; set; }

        public bool? IsGrayscale { get; set; }
    }
}

/// <summary>Project restored from a <c>.sve</c> file plus the files missing from disk.</summary>
public sealed class ProjectLoadResult
{
    public ProjectLoadResult(
        EditorProject project,
        bool isAutoRippleEnabled,
        IReadOnlyList<string> missingFiles)
    {
        Project = project;
        IsAutoRippleEnabled = isAutoRippleEnabled;
        MissingFiles = missingFiles;
    }

    public EditorProject Project { get; }

    public bool IsAutoRippleEnabled { get; }

    public IReadOnlyList<string> MissingFiles { get; }
}
