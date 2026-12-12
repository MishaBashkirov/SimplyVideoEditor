namespace SimplyVideoEditor.Models;

/// <summary>
/// Still image clip. Inherits from <see cref="VideoClip"/> so the compositor and the
/// thumbnail service keep treating it as a visual clip decoded by file extension.
/// </summary>
public partial class ImageClip : VideoClip
{
    public ImageClip()
    {
    }

    public ImageClip(string name, string? filePath, TimeSpan startTime, TimeSpan duration)
        : base(name, filePath, startTime, duration)
    {
    }
}
