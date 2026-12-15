using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.ViewModels;

/// <summary>Kind of a media file shown in the Media Pool tab.</summary>
public enum MediaPoolKind
{
    Video,
    Audio,
    Image
}

/// <summary>
/// Card shown in the Media Pool. The source file path is persisted in the project's
/// <c>.sve</c> file; metadata and the thumbnail are resolved when the project is opened.
/// </summary>
public sealed partial class MediaPoolItem : ObservableObject
{
    public MediaPoolItem(string filePath, MediaPoolKind kind, TimeSpan? duration)
    {
        FilePath = filePath;
        Kind = kind;
        Name = Path.GetFileNameWithoutExtension(filePath);
        Duration = duration;
    }

    public string FilePath { get; }

    public string Name { get; }

    public MediaPoolKind Kind { get; }

    public TimeSpan? Duration { get; }

    public string KindLabel => Kind switch
    {
        MediaPoolKind.Audio => "Аудио",
        MediaPoolKind.Image => "Изображение",
        _ => "Видео"
    };

    public string SubtitleDisplay => Duration is { } duration
        ? $"{KindLabel} • {FormatDuration(duration)}"
        : KindLabel;

    /// <summary>Placeholder glyph shown when no frame thumbnail is available (audio, missing file).</summary>
    public string Glyph => Kind switch
    {
        MediaPoolKind.Audio => "♪",
        MediaPoolKind.Image => "▣",
        _ => "▶"
    };

    private ImageSource? _thumbnail;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (SetProperty(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(ShowGlyph));
            }
        }
    }

    /// <summary>True while the card should show the kind glyph instead of a thumbnail image.</summary>
    public bool ShowGlyph => _thumbnail is null;

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }
}
