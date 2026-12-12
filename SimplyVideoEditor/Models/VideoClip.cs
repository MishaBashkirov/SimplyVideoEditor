namespace SimplyVideoEditor.Models;

/// <summary>Video clip decoded from a file through FFmpeg.</summary>
public partial class VideoClip : TimelineClip
{
    public VideoClip()
    {
    }

    public VideoClip(string name, string? filePath, TimeSpan startTime, TimeSpan duration)
        : base(name, filePath, startTime, duration)
    {
    }
}
