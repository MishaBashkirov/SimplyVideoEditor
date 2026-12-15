using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.Models;

/// <summary>
/// Root data model of the editor project: output format and the track collection.
/// </summary>
public partial class EditorProject : ObservableObject
{
    public const int DefaultWidth = 1920;
    public const int DefaultHeight = 1080;
    public const double DefaultFps = 30.0;

    [ObservableProperty]
    private int _width = DefaultWidth;

    [ObservableProperty]
    private int _height = DefaultHeight;

    [ObservableProperty]
    private double _fps = DefaultFps;

    /// <summary>
    /// Tracks ordered by layer index: index 0 is the bottom layer, the last one is the top layer.
    /// </summary>
    public ObservableCollection<Track> Tracks { get; } = new();

    /// <summary>
    /// Absolute paths of media files imported into the project's Media Pool. Persisted in
    /// the .sve file so the same source can be reused on the timeline after reopening.
    /// </summary>
    public ObservableCollection<string> MediaPoolPaths { get; } = new();

    public EditorProject()
    {
        // Default layout: audio at the bottom, then video, images and text overlay on top.
        Tracks.Add(new Track(0, "Аудио", TrackKind.Audio));
        Tracks.Add(new Track(1, "Видео", TrackKind.Video));
        Tracks.Add(new Track(2, "Изображения", TrackKind.Image));
        Tracks.Add(new Track(3, "Текст", TrackKind.Text));
    }

    /// <summary>Total duration of the project (the end of the longest clip).</summary>
    public TimeSpan Duration
    {
        get
        {
            var duration = TimeSpan.Zero;
            foreach (var track in Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    var clipEnd = clip.StartTime + clip.Duration;
                    if (clipEnd > duration)
                    {
                        duration = clipEnd;
                    }
                }
            }

            return duration;
        }
    }
}
