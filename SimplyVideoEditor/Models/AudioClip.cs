namespace SimplyVideoEditor.Models;

/// <summary>Audio clip played back through NAudio.</summary>
public partial class AudioClip : TimelineClip
{
    public AudioClip()
    {
    }

    public AudioClip(string name, string? filePath, TimeSpan startTime, TimeSpan duration)
        : base(name, filePath, startTime, duration)
    {
    }
}
