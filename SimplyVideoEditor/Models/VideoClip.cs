using CommunityToolkit.Mvvm.ComponentModel;

namespace SimplyVideoEditor.Models;

/// <summary>Video clip decoded from a file through FFmpeg.</summary>
public partial class VideoClip : TimelineClip
{
    public const double MinScale = 0.05;
    public const double MaxScale = 5.0;

    private double _scaleX = 1.0;

    /// <summary>
    /// Horizontal frame scale where 1.0 is the standard "fit to frame" width. Used by the
    /// picture-in-picture transform controls (0.05–5.0, i.e. 5%–500%).
    /// </summary>
    public double ScaleX
    {
        get => _scaleX;
        set
        {
            if (SetProperty(ref _scaleX, Math.Clamp(value, MinScale, MaxScale)))
            {
                OnPropertyChanged(nameof(IsTransformed));
                OnPropertyChanged(nameof(Scale));
            }
        }
    }

    private double _scaleY = 1.0;

    /// <summary>
    /// Vertical frame scale where 1.0 is the standard "fit to frame" height. Used by the
    /// picture-in-picture transform controls (0.05–5.0, i.e. 5%–500%).
    /// </summary>
    public double ScaleY
    {
        get => _scaleY;
        set
        {
            if (SetProperty(ref _scaleY, Math.Clamp(value, MinScale, MaxScale)))
            {
                OnPropertyChanged(nameof(IsTransformed));
                OnPropertyChanged(nameof(Scale));
            }
        }
    }

    /// <summary>
    /// Backwards-compatible uniform scale: reading returns <see cref="ScaleX"/> and writing
    /// updates both axes at once.
    /// </summary>
    public double Scale
    {
        get => ScaleX;
        set
        {
            ScaleX = value;
            ScaleY = value;
        }
    }

    private double _offsetX;

    /// <summary>
    /// Horizontal offset from the centre of the frame in normalized coordinates:
    /// 1.0 is one full frame width to the right, -1.0 is one full frame width to the left.
    /// </summary>
    public double OffsetX
    {
        get => _offsetX;
        set
        {
            if (SetProperty(ref _offsetX, Math.Clamp(value, -1.0, 1.0)))
            {
                OnPropertyChanged(nameof(IsTransformed));
            }
        }
    }

    private double _offsetY;

    /// <summary>
    /// Vertical offset from the centre of the frame in normalized coordinates:
    /// 1.0 is one full frame height down, -1.0 is one full frame height up.
    /// </summary>
    public double OffsetY
    {
        get => _offsetY;
        set
        {
            if (SetProperty(ref _offsetY, Math.Clamp(value, -1.0, 1.0)))
            {
                OnPropertyChanged(nameof(IsTransformed));
            }
        }
    }

    private bool _isGrayscale;

    /// <summary>
    /// Applies a black-and-white filter to the clip. Kept as a separate effect flag so the
    /// compositor can add more colour filters next to it later.
    /// </summary>
    public bool IsGrayscale
    {
        get => _isGrayscale;
        set => SetProperty(ref _isGrayscale, value);
    }

    /// <summary>True when the clip is resized or moved away from the default fit-to-frame position.</summary>
    public bool IsTransformed => Math.Abs(ScaleX - 1.0) > 0.0001 ||
                                 Math.Abs(ScaleY - 1.0) > 0.0001 ||
                                 Math.Abs(OffsetX) > 0.0001 ||
                                 Math.Abs(OffsetY) > 0.0001;

    public VideoClip()
    {
    }

    public VideoClip(string name, string? filePath, TimeSpan startTime, TimeSpan duration)
        : base(name, filePath, startTime, duration)
    {
    }
}
