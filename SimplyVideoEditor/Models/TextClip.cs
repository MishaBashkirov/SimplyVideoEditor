using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.Models;

/// <summary>
/// Text overlay drawn on top of the video frame.
/// PositionX/PositionY are normalized coordinates: 0.0 is the left/top edge, 1.0 is the right/bottom edge.
/// </summary>
public partial class TextClip : TimelineClip
{
    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private double _fontSize = 48.0;

    [ObservableProperty]
    private string _textColorHex = "#FFFFFFFF";

    [ObservableProperty]
    private double _positionX = 0.5;

    [ObservableProperty]
    private double _positionY = 0.5;

    public TextClip()
    {
    }

    public TextClip(string text, TimeSpan startTime, TimeSpan duration)
    {
        Name = text;
        Text = text;
        StartTime = startTime;
        Duration = duration;
    }
}
