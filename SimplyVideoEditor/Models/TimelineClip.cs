using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.Models;

/// <summary>
/// Base timeline clip. All positions and durations are expressed in timeline time.
/// </summary>
public partial class TimelineClip : ObservableObject
{
    [ObservableProperty]
    private Guid _id = Guid.NewGuid();

    /// <summary>
    /// Identifier shared by clips that must be edited together (a video clip and its
    /// detached audio track). Null means the clip is not linked to anything.
    /// </summary>
    [ObservableProperty]
    private Guid? _linkedGroupId;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _filePath;

    /// <summary>Position of the clip on the timeline.</summary>
    [ObservableProperty]
    private TimeSpan _startTime;

    /// <summary>Visible length of the clip on the timeline.</summary>
    [ObservableProperty]
    private TimeSpan _duration = TimeSpan.FromSeconds(5);

    /// <summary>Offset from the beginning of the source file.</summary>
    [ObservableProperty]
    private TimeSpan _sourceOffset;

    private double _opacity = 1.0;

    /// <summary>Clip opacity in the range 0.0 (transparent) to 1.0 (opaque).</summary>
    public double Opacity
    {
        get => _opacity;
        set => SetProperty(ref _opacity, Math.Clamp(value, 0.0, 1.0));
    }

    [ObservableProperty]
    private TimeSpan _fadeInDuration;

    [ObservableProperty]
    private TimeSpan _fadeOutDuration;

    private double _volume = 1.0;

    /// <summary>Audio volume of the clip in the range 0.0 (muted) to 1.0 (full volume).</summary>
    public double Volume
    {
        get => _volume;
        set => SetProperty(ref _volume, Math.Clamp(value, 0.0, 1.0));
    }

    /// <summary>
    /// Fade values edited in the properties panel are kept when the automatic
    /// cross-dissolve recalculation runs on the same track.
    /// </summary>
    public bool FadeInIsManual { get; set; }

    public bool FadeOutIsManual { get; set; }

    /// <summary>Timeline position where the clip ends.</summary>
    public TimeSpan EndTime => StartTime + Duration;

    /// <summary>True when this clip belongs to a linked video/audio group.</summary>
    public bool IsLinked => LinkedGroupId.HasValue;

    public TimelineClip()
    {
    }

    public TimelineClip(string name, string? filePath, TimeSpan startTime, TimeSpan duration)
    {
        Name = name;
        FilePath = filePath;
        StartTime = startTime;
        Duration = duration;
    }

    partial void OnLinkedGroupIdChanged(Guid? value) => OnPropertyChanged(nameof(IsLinked));

    partial void OnStartTimeChanged(TimeSpan value) => OnPropertyChanged(nameof(EndTime));

    partial void OnDurationChanged(TimeSpan value) => OnPropertyChanged(nameof(EndTime));
}
