using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.Models;

/// <summary>Semantic role of a timeline track.</summary>
public enum TrackKind
{
    Audio,
    Video,
    Image,
    Text
}

/// <summary>
/// A single timeline track. The layer index defines the stacking order:
/// 0 is the bottom layer, higher values are drawn on top.
/// </summary>
public partial class Track : ObservableObject
{
    [ObservableProperty]
    private int _layerIndex;

    [ObservableProperty]
    private string _name = string.Empty;

    /// <summary>
    /// Role of the track. New audio tracks are inserted into the audio block,
    /// new video tracks are inserted above the existing video tracks.
    /// </summary>
    [ObservableProperty]
    private TrackKind _kind = TrackKind.Video;

    public ObservableCollection<TimelineClip> Clips { get; } = new();

    public Track()
    {
    }

    public Track(int layerIndex, string name)
        : this(layerIndex, name, TrackKind.Video)
    {
    }

    public Track(int layerIndex, string name, TrackKind kind)
    {
        LayerIndex = layerIndex;
        Name = name;
        Kind = kind;
    }
}
