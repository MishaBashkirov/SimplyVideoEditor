using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using SkiaSharp;
using SimplyVideoEditor.Models;
using SimplyVideoEditor.Services;

namespace SimplyVideoEditor.ViewModels;

/// <summary>
/// Main window view model: playback, timeline editing and clip selection.
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private const double PlaybackFps = 30.0;
    private static readonly TimeSpan MinimumClipDuration = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DefaultClipDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultTextDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SplitMargin = TimeSpan.FromMilliseconds(50);

    /// <summary>Lower bound of the timeline zoom (pixels per second).</summary>
    public const double MinPixelsPerSecond = 5.0;

    /// <summary>Upper bound of the timeline zoom (pixels per second).</summary>
    public const double MaxPixelsPerSecond = 300.0;

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".aac", ".flac", ".m4a", ".ogg", ".wma"
    };

    private const string MediaFileFilter =
        "Медиафайлы|*.mp4;*.mov;*.avi;*.mkv;*.webm;*.wmv;*.m4v;*.mp3;*.wav;*.aac;*.flac;*.m4a;*.ogg;*.wma;*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.tif;*.tiff|" +
        "Видео|*.mp4;*.mov;*.avi;*.mkv;*.webm;*.wmv;*.m4v|" +
        "Аудио|*.mp3;*.wav;*.aac;*.flac;*.m4a;*.ogg;*.wma|" +
        "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.tif;*.tiff|" +
        "Все файлы|*.*";

    private readonly VideoDecoderService _decoder;
    private readonly FrameCompositorService _compositor;
    private readonly PreviewRenderService _previewRenderer;
    private readonly AudioPlaybackService _audio;
    private readonly ThumbnailService _thumbnails;
    private readonly AudioWaveformService _waveforms;
    private readonly ProjectStorageService _storage;
    private readonly DispatcherTimer _playbackTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _vuTimer;
    private readonly Stopwatch _playbackClock = new();
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    private TimeSpan _lastTickTime;
    private bool _updatingFromPlaybackTick;
    private bool _isScrubbing;
    private bool _resumeAfterScrub;
    private bool _isApplyingProject;
    private bool _disposed;

    /// <summary>Raised whenever the preview frame should be repainted.</summary>
    public event EventHandler? PreviewInvalidated;

    /// <summary>Background preview renderer; the view blits its ready frame.</summary>
    public PreviewRenderService PreviewRenderer => _previewRenderer;

    /// <summary>Current left-channel peak level for the stereo VU meter (0.0..1.0).</summary>
    [ObservableProperty]
    private double _leftPeak;

    /// <summary>Current right-channel peak level for the stereo VU meter (0.0..1.0).</summary>
    [ObservableProperty]
    private double _rightPeak;

    /// <summary>Project currently opened in the editor.</summary>
    public EditorProject Project { get; }

    /// <summary>Playhead position on the timeline.</summary>
    [ObservableProperty]
    private TimeSpan _currentTime;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private TimelineClip? _selectedClip;

    /// <summary>
    /// Safe preview mode: the 8-handle transform frame, dragging and wheel scaling of
    /// visual clips work only while this is enabled (toolbar toggle or the T key).
    /// </summary>
    [ObservableProperty]
    private bool _isTransformModeEnabled = false;

    private TimelineClip? _transitionLeft;
    private TimelineClip? _transitionRight;
    private Track? _transitionTrack;

    /// <summary>
    /// All clips currently selected on the timeline. Shift+Click adds a clip to the
    /// selection; <see cref="SelectedClip"/> always points at the primary (last) clip.
    /// </summary>
    public ObservableCollection<TimelineClip> SelectedClips { get; } = new();

    /// <summary>Cards shown in the Media Pool tab; backed by the project's media path list.</summary>
    public ObservableCollection<MediaPoolItem> MediaPoolItems { get; } = new();

    private bool _syncingSelection;

    /// <summary>Timeline zoom in pixels per second (5–300).</summary>
    [ObservableProperty]
    private double _pixelsPerSecond = 45.0;

    /// <summary>Horizontal timeline scroll offset in pixels.</summary>
    [ObservableProperty]
    private double _timelineScrollOffset;

    /// <summary>Maximum horizontal scroll offset for the current zoom and project length.</summary>
    [ObservableProperty]
    private double _timelineScrollMaximum;

    /// <summary>
    /// When enabled, clips on a track are packed together without gaps and subsequent
    /// clips follow the edited clip like a magnetic timeline.
    /// </summary>
    [ObservableProperty]
    private bool _isAutoRippleEnabled = true;

    /// <summary>True while a background MP4 export is running.</summary>
    [ObservableProperty]
    private bool _isExporting;

    /// <summary>Path of the opened/saved .sve project file, or null for an unsaved project.</summary>
    [ObservableProperty]
    private string? _projectFilePath;

    /// <summary>Short-lived status line in the toolbar (for example "Проект сохранен").</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>Export progress in percent (0..100) for the toolbar progress bar.</summary>
    [ObservableProperty]
    private double _exportProgress;

    /// <summary>Human readable export status such as "Рендер: 45% (кадр 135 из 300)".</summary>
    [ObservableProperty]
    private string _exportStatusText = string.Empty;

    private CancellationTokenSource? _exportCancellation;

    /// <summary>Preview resolution cap. Export always renders at the full output resolution.</summary>
    [ObservableProperty]
    private PreviewQuality _selectedPreviewQuality = PreviewQuality.Balanced720;

    /// <summary>Options displayed in the preview quality drop-down.</summary>
    public IReadOnlyList<PreviewQualityOption> PreviewQualityOptions { get; } = new PreviewQualityOption[]
    {
        new("540p (Макс. скорость)", PreviewQuality.MaxSpeed540),
        new("720p (Сбалансированное)", PreviewQuality.Balanced720),
        new("1080p (Полное)", PreviewQuality.Full1080)
    };

    /// <summary>Background thumbnail cache used by the timeline control.</summary>
    public ThumbnailService Thumbnails => _thumbnails;

    /// <summary>Background audio peak cache used to draw waveforms on audio clips.</summary>
    public AudioWaveformService Waveforms => _waveforms;

    public MainViewModel()
    {
        Project = new EditorProject();
        _decoder = new VideoDecoderService();
        _compositor = new FrameCompositorService(_decoder);
        _previewRenderer = new PreviewRenderService(_compositor);
        _audio = new AudioPlaybackService();
        _thumbnails = new ThumbnailService();
        _thumbnails.ThumbnailsUpdated += OnThumbnailsUpdated;
        _waveforms = new AudioWaveformService();
        _waveforms.WaveformsUpdated += OnWaveformsUpdated;
        _storage = new ProjectStorageService();

        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromSeconds(1.0 / PlaybackFps)
        };
        _playbackTimer.Tick += OnPlaybackTick;

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(4.0)
        };
        _statusTimer.Tick += OnStatusTimerTick;

        _vuTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _vuTimer.Tick += OnVuMeterTick;
        _vuTimer.Start();

        Project.Tracks.CollectionChanged += OnTracksChanged;
        foreach (var track in Project.Tracks)
        {
            SubscribeTrack(track);
        }
    }

    /// <summary>Window title with the name of the opened project file.</summary>
    public string WindowTitle => string.IsNullOrWhiteSpace(ProjectFilePath)
        ? "SimplyVideoEditor — Новый проект"
        : $"SimplyVideoEditor — {Path.GetFileName(ProjectFilePath)}";

    /// <summary>Short project name shown in the top toolbar next to the project buttons.</summary>
    public string ProjectNameDisplay => string.IsNullOrWhiteSpace(ProjectFilePath)
        ? "Новый проект"
        : Path.GetFileNameWithoutExtension(ProjectFilePath);

    /// <summary>Project format caption such as "1920 × 1080 • 30 FPS".</summary>
    public string ProjectFormatDisplay => $"{Project.Width} × {Project.Height} • {Project.Fps:0.##} FPS";

    partial void OnProjectFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectNameDisplay));
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        StatusMessage = string.Empty;
    }

    private void ShowStatus(string message)
    {
        StatusMessage = message;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    /// <summary>Caption of the play/pause button: pause glyph while playing, play glyph otherwise.</summary>
    public string PlayPauseButtonText => IsPlaying ? "⏸" : "▶";

    public string CurrentTimeDisplay => FormatTime(CurrentTime);

    public string ProjectDurationDisplay => FormatTime(Project.Duration);

    public string SelectedClipType => SelectedClip switch
    {
        TextClip => "Текст",
        AudioClip => "Аудио",
        VideoClip video when !string.IsNullOrWhiteSpace(video.FilePath) && VideoDecoderService.IsImageFile(video.FilePath)
            => "Изображение",
        VideoClip => "Видео",
        null => "-",
        _ => "Клип"
    };

    public string SelectedClipStartDisplay => SelectedClip is null ? "-" : FormatTime(SelectedClip.StartTime);

    public string SelectedClipDurationDisplay => SelectedClip is null ? "-" : FormatTime(SelectedClip.Duration);

    public string SelectedClipEndDisplay => SelectedClip is null ? "-" : FormatTime(SelectedClip.EndTime);

    public string SelectedClipFadeInDisplay => SelectedClip is null ? "-" : FormatTime(SelectedClip.FadeInDuration);

    public string SelectedClipFadeOutDisplay => SelectedClip is null ? "-" : FormatTime(SelectedClip.FadeOutDuration);

    /// <summary>Selected clip when it is a text clip, used by the properties panel.</summary>
    public TextClip? SelectedTextClip => SelectedClip as TextClip;

    /// <summary>True when the selected clip carries an audio stream (volume controls are relevant).</summary>
    public bool SelectedClipHasAudio => SelectedClip switch
    {
        AudioClip => true,
        VideoClip video => !video.LinkedGroupId.HasValue &&
                           !string.IsNullOrWhiteSpace(video.FilePath) &&
                           !VideoDecoderService.IsImageFile(video.FilePath),
        _ => false
    };

    /// <summary>True when a Cross-Dissolve transition between two clips is selected.</summary>
    public bool HasSelectedTransition =>
        _transitionLeft is not null &&
        _transitionRight is not null &&
        _transitionTrack is not null &&
        _transitionTrack.Clips.Contains(_transitionLeft) &&
        _transitionTrack.Clips.Contains(_transitionRight);

    /// <summary>True when the inspector has either a clip or a transition to display.</summary>
    public bool HasInspectorSelection => SelectedClip is not null || HasSelectedTransition;

    /// <summary>Caption of the inspector type badge: clip kind or "Переход".</summary>
    public string InspectorSelectionType => HasSelectedTransition ? "Переход" : SelectedClipType;

    /// <summary>Names of the two clips joined by the selected transition.</summary>
    public string SelectedTransitionPairDisplay
    {
        get
        {
            if (!HasSelectedTransition || _transitionLeft is null || _transitionRight is null)
            {
                return "-";
            }

            static string ClipName(TimelineClip clip) =>
                string.IsNullOrWhiteSpace(clip.Name) ? "Клип" : clip.Name;

            return $"{ClipName(_transitionLeft)} → {ClipName(_transitionRight)}";
        }
    }

    /// <summary>Selected transition overlap in seconds, formatted for the inspector.</summary>
    public string SelectedTransitionDurationDisplay =>
        $"{SelectedTransitionDurationSeconds.ToString("0.0", CultureInfo.InvariantCulture)} с";

    /// <summary>
    /// Current overlap of the selected Cross-Dissolve transition. Changing it shifts the
    /// right-hand clip (and following clips when the magnet is on) to resize the overlap
    /// and synchronizes FadeOut/FadeIn durations on the visual and linked audio clips.
    /// </summary>
    public double SelectedTransitionDurationSeconds
    {
        get
        {
            if (!HasSelectedTransition || _transitionLeft is null || _transitionRight is null)
            {
                return 0.0;
            }

            var overlap = _transitionLeft.EndTime - _transitionRight.StartTime;
            return Math.Max(0.0, overlap.TotalSeconds);
        }
        set
        {
            if (!HasSelectedTransition ||
                _transitionLeft is null ||
                _transitionRight is null ||
                _transitionTrack is null)
            {
                return;
            }

            if (UpdateTransitionDuration(_transitionTrack, _transitionLeft, _transitionRight, value))
            {
                NotifyTransitionStateChanged();
            }
        }
    }

    /// <summary>Maximum allowed duration for the selected transition (half of the shorter clip).</summary>
    public double TransitionMaxDurationSeconds
    {
        get
        {
            if (!HasSelectedTransition || _transitionLeft is null || _transitionRight is null)
            {
                return 1.0;
            }

            return Math.Max(0.5, GetMaxTransitionDuration(_transitionLeft, _transitionRight));
        }
    }

    /// <summary>True when the specified pair of clips is the currently selected transition.</summary>
    public bool IsSelectedTransition(TimelineClip left, TimelineClip right)
    {
        return HasSelectedTransition &&
               ReferenceEquals(_transitionLeft, left) &&
               ReferenceEquals(_transitionRight, right);
    }

    /// <summary>
    /// Selects an existing Cross-Dissolve transition (for example by clicking its badge on
    /// the timeline) so the inspector can edit its duration or delete it.
    /// </summary>
    public void SelectTransition(TimelineClip left, TimelineClip right)
    {
        if (!TryResolveTransitionPair(left, right, out var track, out _) || track is null)
        {
            return;
        }

        if (left.EndTime <= right.StartTime)
        {
            return;
        }

        if (SelectedClip is not null)
        {
            SelectedClip = null;
        }

        _transitionLeft = left;
        _transitionRight = right;
        _transitionTrack = track;
        NotifyTransitionStateChanged();
        InvalidatePreview();
    }

    /// <summary>Clears the selected transition; the inspector returns to the clip selection.</summary>
    public void ClearTransitionSelection()
    {
        if (_transitionLeft is null && _transitionRight is null && _transitionTrack is null)
        {
            return;
        }

        _transitionLeft = null;
        _transitionRight = null;
        _transitionTrack = null;
        NotifyTransitionStateChanged();
    }

    private void NotifyTransitionStateChanged()
    {
        OnPropertyChanged(nameof(HasSelectedTransition));
        OnPropertyChanged(nameof(HasInspectorSelection));
        OnPropertyChanged(nameof(InspectorSelectionType));
        OnPropertyChanged(nameof(SelectedTransitionPairDisplay));
        OnPropertyChanged(nameof(SelectedTransitionDurationSeconds));
        OnPropertyChanged(nameof(SelectedTransitionDurationDisplay));
        OnPropertyChanged(nameof(TransitionMaxDurationSeconds));
    }

    /// <summary>Caption of the link/unlink button in the properties panel.</summary>
    public string LinkButtonText => IsSelectionLinked
        ? "Разъединить (Ctrl+L)"
        : "Связать (Ctrl+L)";

    /// <summary>True when the current selection can be linked or unlinked.</summary>
    public bool CanToggleLink => SelectedClip is not null &&
                                 (IsSelectionLinked || TryGetLinkPair(out _, out _));

    private bool IsSelectionLinked => SelectedClips.Count > 0
        ? SelectedClips.Any(c => c.IsLinked)
        : SelectedClip?.IsLinked == true;

    /// <summary>Zoom value shown next to the "-" / "+" timeline buttons.</summary>
    public string TimelineZoomDisplay => $"{PixelsPerSecond:F0} px/с";

    /// <summary>Clip opacity as a 0-100 value for the properties panel slider.</summary>
    public double SelectedOpacityPercent
    {
        get => (SelectedClip?.Opacity ?? 1.0) * 100.0;
        set
        {
            if (SelectedClip is not { } clip)
            {
                return;
            }

            clip.Opacity = Math.Clamp(value / 100.0, 0.0, 1.0);
            OnPropertyChanged();
        }
    }

    /// <summary>Clip volume as a 0-100 value for the properties panel slider.</summary>
    public double SelectedVolumePercent
    {
        get => (SelectedClip?.Volume ?? 1.0) * 100.0;
        set
        {
            if (SelectedClip is not { } clip)
            {
                return;
            }

            clip.Volume = Math.Clamp(value / 100.0, 0.0, 1.0);
            OnPropertyChanged();
        }
    }

    /// <summary>Fade-in length in seconds; editing it marks the fade as manually set.</summary>
    public double SelectedFadeInSeconds
    {
        get => SelectedClip?.FadeInDuration.TotalSeconds ?? 0.0;
        set
        {
            if (SelectedClip is not { } clip)
            {
                return;
            }

            var maximum = Math.Max(0.0, clip.Duration.TotalSeconds);
            var seconds = Math.Clamp(value, 0.0, maximum);
            clip.FadeInIsManual = true;
            clip.FadeInDuration = TimeSpan.FromSeconds(seconds);
            OnPropertyChanged();
        }
    }

    /// <summary>Fade-out length in seconds; editing it marks the fade as manually set.</summary>
    public double SelectedFadeOutSeconds
    {
        get => SelectedClip?.FadeOutDuration.TotalSeconds ?? 0.0;
        set
        {
            if (SelectedClip is not { } clip)
            {
                return;
            }

            var maximum = Math.Max(0.0, clip.Duration.TotalSeconds);
            var seconds = Math.Clamp(value, 0.0, maximum);
            clip.FadeOutIsManual = true;
            clip.FadeOutDuration = TimeSpan.FromSeconds(seconds);
            OnPropertyChanged();
        }
    }

    /// <summary>Upper bound for the fade sliders (the clip length).</summary>
    public double SelectedClipDurationSeconds => SelectedClip?.Duration.TotalSeconds ?? 0.0;

    /// <summary>Font size of the selected text clip as a number.</summary>
    public double SelectedFontSize
    {
        get => SelectedTextClip?.FontSize ?? 0.0;
        set
        {
            if (SelectedTextClip is not { } clip)
            {
                return;
            }

            clip.FontSize = Math.Clamp(value, 8.0, 400.0);
            OnPropertyChanged();
        }
    }

    /// <summary>True when the selected clip is a video or image and can be transformed.</summary>
    public bool HasClipTransform => SelectedClip is VideoClip;

    /// <summary>Black-and-white filter toggle for the selected visual clip (Effects tab).</summary>
    public bool SelectedGrayscale
    {
        get => (SelectedClip as VideoClip)?.IsGrayscale ?? false;
        set
        {
            if (SelectedClip is not VideoClip clip || clip.IsGrayscale == value)
            {
                return;
            }

            clip.IsGrayscale = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// When enabled, the single scale slider changes both axes together. Disabling it
    /// reveals separate "Ширина" and "Высота" sliders.
    /// </summary>
    [ObservableProperty]
    private bool _keepAspectRatio = true;

    /// <summary>True when the properties panel shows separate width/height scale sliders.</summary>
    public bool ShowSeparateScale => !KeepAspectRatio;

    partial void OnKeepAspectRatioChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSeparateScale));
    }

    /// <summary>Uniform picture-in-picture scale as a 5-500 percent value.</summary>
    public double SelectedScalePercent
    {
        get => (SelectedClip as VideoClip)?.ScaleX * 100.0 ?? 100.0;
        set
        {
            if (SelectedClip is not VideoClip clip)
            {
                return;
            }

            clip.Scale = Math.Clamp(value / 100.0, VideoClip.MinScale, VideoClip.MaxScale);
            OnPropertyChanged();
        }
    }

    /// <summary>Horizontal scale as a 5-500 percent value.</summary>
    public double SelectedScaleXPercent
    {
        get => (SelectedClip as VideoClip)?.ScaleX * 100.0 ?? 100.0;
        set
        {
            if (SelectedClip is not VideoClip clip)
            {
                return;
            }

            clip.ScaleX = Math.Clamp(value / 100.0, VideoClip.MinScale, VideoClip.MaxScale);
            OnPropertyChanged();
        }
    }

    /// <summary>Vertical scale as a 5-500 percent value.</summary>
    public double SelectedScaleYPercent
    {
        get => (SelectedClip as VideoClip)?.ScaleY * 100.0 ?? 100.0;
        set
        {
            if (SelectedClip is not VideoClip clip)
            {
                return;
            }

            clip.ScaleY = Math.Clamp(value / 100.0, VideoClip.MinScale, VideoClip.MaxScale);
            OnPropertyChanged();
        }
    }

    /// <summary>Horizontal offset from the frame centre as a -100..100 percent value.</summary>
    public double SelectedOffsetXPercent
    {
        get => (SelectedClip as VideoClip)?.OffsetX * 100.0 ?? 0.0;
        set
        {
            if (SelectedClip is not VideoClip clip)
            {
                return;
            }

            clip.OffsetX = Math.Clamp(value / 100.0, -1.0, 1.0);
            OnPropertyChanged();
        }
    }

    /// <summary>Vertical offset from the frame centre as a -100..100 percent value.</summary>
    public double SelectedOffsetYPercent
    {
        get => (SelectedClip as VideoClip)?.OffsetY * 100.0 ?? 0.0;
        set
        {
            if (SelectedClip is not VideoClip clip)
            {
                return;
            }

            clip.OffsetY = Math.Clamp(value / 100.0, -1.0, 1.0);
            OnPropertyChanged();
        }
    }

    /// <summary>Resets the selected video/image to 100% scale and the centre of the frame.</summary>
    [RelayCommand]
    private void ResetTransform()
    {
        if (SelectedClip is not VideoClip clip)
        {
            return;
        }

        clip.Scale = 1.0;
        clip.OffsetX = 0.0;
        clip.OffsetY = 0.0;
        RaiseSelectedClipDisplayProperties();
        InvalidatePreview();
    }

    partial void OnCurrentTimeChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(CurrentTimeDisplay));
        InvalidatePreview();

        // Any playhead change that does not come from the playback timer is a seek:
        // restart the audio mix and the playback clock so both stay in sync.
        if (IsPlaying && !_updatingFromPlaybackTick && !_isScrubbing)
        {
            ResyncPlayback(value);
        }
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayPauseButtonText));
    }

    partial void OnIsAutoRippleEnabledChanged(bool value)
    {
        // Loading a project restores clip positions exactly as they were saved;
        // the magnetic timeline must not repack them during the load.
        if (!value || _isApplyingProject)
        {
            return;
        }

        // Enabling the magnet immediately packs every track.
        foreach (var track in Project.Tracks)
        {
            RippleTrack(track);
        }

        InvalidateProject();
    }

    partial void OnPixelsPerSecondChanged(double value)
    {
        OnPropertyChanged(nameof(TimelineZoomDisplay));
    }

    private void OnThumbnailsUpdated(object? sender, EventArgs e)
    {
        // Thumbnails arrive on a background thread; the listeners marshal to the UI thread.
        InvalidatePreview();
    }

    private void OnWaveformsUpdated(object? sender, EventArgs e)
    {
        // Peaks arrive on a background thread; the listeners marshal to the UI thread.
        InvalidatePreview();
    }

    partial void OnSelectedPreviewQualityChanged(PreviewQuality value)
    {
        InvalidatePreview();
    }

    partial void OnSelectedClipChanged(TimelineClip? value)
    {
        if (value is not null)
        {
            ClearTransitionSelection();
        }

        if (!_syncingSelection)
        {
            SelectedClips.Clear();

            if (value is not null)
            {
                SelectedClips.Add(value);
            }
        }

        OnPropertyChanged(nameof(SelectedTextClip));
        OnPropertyChanged(nameof(SelectedClipHasAudio));
        OnPropertyChanged(nameof(HasClipTransform));
        OnPropertyChanged(nameof(HasInspectorSelection));
        OnPropertyChanged(nameof(InspectorSelectionType));
        RaiseSelectedClipDisplayProperties();
        NotifySelectionState();
        InvalidatePreview();
    }

    /// <summary>
    /// Selects a clip. With <paramref name="additive"/> (Shift+Click) the clip is
    /// added to or removed from the multi-selection, which is used by "Связать".
    /// </summary>
    public void SelectClip(TimelineClip? clip, bool additive = false)
    {
        ClearTransitionSelection();

        if (!additive)
        {
            SelectedClip = clip;
            return;
        }

        if (clip is null)
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            if (SelectedClips.Contains(clip))
            {
                SelectedClips.Remove(clip);

                if (ReferenceEquals(SelectedClip, clip))
                {
                    SelectedClip = SelectedClips.LastOrDefault();
                }
            }
            else
            {
                SelectedClips.Add(clip);
                SelectedClip = clip;
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        RaiseSelectedClipDisplayProperties();
        NotifySelectionState();
        InvalidatePreview();
    }

    /// <summary>Keeps the primary clip selected while dropping any extra selection.</summary>
    private void SetSingleSelection(TimelineClip? clip)
    {
        _syncingSelection = true;
        try
        {
            SelectedClip = clip;
            SelectedClips.Clear();

            if (clip is not null)
            {
                SelectedClips.Add(clip);
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        RaiseSelectedClipDisplayProperties();
        NotifySelectionState();
        InvalidatePreview();
    }

    /// <summary>
    /// Requests an asynchronous preview render of the current project state. Must be
    /// called on the UI thread because it snapshots the project before queueing; the
    /// renderer coalesces requests and decodes/composites on its background worker.
    /// </summary>
    public void RequestPreviewRender()
    {
        if (_disposed)
        {
            return;
        }

        var (width, height) = GetPreviewDecodeSize();
        var snapshot = VideoExportService.SnapshotProject(Project);
        _previewRenderer.RequestRender(snapshot, CurrentTime, width, height);
    }

    /// <summary>
    /// Maximum frame dimensions decoded for the interactive preview. The preview only
    /// downscales relative to the project; export ignores this and uses the output size.
    /// </summary>
    public (int Width, int Height) GetPreviewDecodeSize()
    {
        int projectWidth = Math.Max(1, Project.Width);
        int projectHeight = Math.Max(1, Project.Height);

        double scale = SelectedPreviewQuality switch
        {
            PreviewQuality.MaxSpeed540 => Math.Min(1.0, 540.0 / projectHeight),
            PreviewQuality.Balanced720 => Math.Min(1.0, 720.0 / projectHeight),
            _ => 1.0
        };

        return (
            Math.Max(1, (int)Math.Round(projectWidth * scale)),
            Math.Max(1, (int)Math.Round(projectHeight * scale)));
    }

    /// <summary>
    /// Returns the native pixel size of the selected visual clip's frame at the playhead.
    /// Used by the preview for hit testing the transformed picture-in-picture rectangle.
    /// </summary>
    public bool TryGetVisualClipSize(VideoClip clip, out int width, out int height)
    {
        width = Math.Max(1, Project.Width);
        height = Math.Max(1, Project.Height);

        if (clip is null || string.IsNullOrWhiteSpace(clip.FilePath))
        {
            return false;
        }

        var localTime = CurrentTime - clip.StartTime;
        if (localTime < TimeSpan.Zero)
        {
            localTime = TimeSpan.Zero;
        }

        var (previewWidth, previewHeight) = GetPreviewDecodeSize();
        using var frame = _decoder.GetFrameAtTime(
            clip.FilePath,
            clip.SourceOffset + localTime,
            previewWidth,
            previewHeight,
            highQuality: false);
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return false;
        }

        width = frame.Width;
        height = frame.Height;
        return true;
    }

    /// <summary>
    /// Adds a media file to the given track at the given timeline position. Video files
    /// with an audio stream also get a linked audio clip on the audio track.
    /// </summary>
    public TimelineClip? AddClip(string filePath, Track track, TimeSpan startTime)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        if (startTime < TimeSpan.Zero)
        {
            startTime = TimeSpan.Zero;
        }

        // Files inserted directly onto the timeline (for example dropped from Explorer)
        // also become available in the Media Pool for reuse.
        AddToMediaPool(filePath);

        var name = Path.GetFileNameWithoutExtension(filePath);
        var extension = Path.GetExtension(filePath);
        var targetTrack = track;
        TimelineClip clip;
        AudioClip? linkedAudio = null;
        Track? linkedAudioTrack = null;

        if (VideoDecoderService.IsImageFile(filePath))
        {
            clip = new ImageClip(name, filePath, startTime, DefaultClipDuration);
        }
        else
        {
            var duration = _decoder.GetMediaDuration(filePath) ?? DefaultClipDuration;
            if (duration <= TimeSpan.Zero)
            {
                duration = DefaultClipDuration;
            }

            if (AudioExtensions.Contains(extension))
            {
                clip = new AudioClip(name, filePath, startTime, duration);
            }
            else
            {
                var video = new VideoClip(name, filePath, startTime, duration);
                clip = video;

                var audioTrack = GetAudioTrack();
                if (audioTrack is not null)
                {
                    // A video dropped on the audio lane still belongs to a video lane.
                    if (targetTrack.Kind == TrackKind.Audio)
                    {
                        targetTrack = GetVideoTrack() ?? targetTrack;
                    }

                    if (!ReferenceEquals(audioTrack, targetTrack) && _decoder.HasAudioStream(filePath))
                    {
                        var groupId = Guid.NewGuid();
                        video.LinkedGroupId = groupId;

                        linkedAudio = new AudioClip(name, filePath, startTime, duration)
                        {
                            LinkedGroupId = groupId,
                            SourceOffset = video.SourceOffset
                        };
                        linkedAudioTrack = audioTrack;
                    }
                }
            }
        }

        targetTrack.Clips.Add(clip);

        if (linkedAudio is not null && linkedAudioTrack is not null)
        {
            linkedAudioTrack.Clips.Add(linkedAudio);
        }

        if (IsAutoRippleEnabled)
        {
            RippleTrack(targetTrack, clip);

            if (linkedAudio is not null && linkedAudioTrack is not null)
            {
                RippleTrack(linkedAudioTrack, linkedAudio);
                SyncLinkedPosition(clip, linkedAudio);
            }
        }
        else
        {
            ApplyCrossfadesAndSync(targetTrack);

            if (linkedAudio is not null && linkedAudioTrack is not null)
            {
                ApplyCrossfadesAndSync(linkedAudioTrack);
                SyncLinkedPosition(clip, linkedAudio);
            }
        }

        SelectedClip = clip;
        InvalidateProject();
        return clip;
    }

    /// <summary>Picks a sensible track for a dropped file when the pointer is not over a track row.</summary>
    public Track? GetDefaultTrackForFile(string filePath)
    {
        if (AudioExtensions.Contains(Path.GetExtension(filePath)))
        {
            return GetAudioTrack() ?? Project.Tracks.FirstOrDefault();
        }

        if (VideoDecoderService.IsImageFile(filePath))
        {
            return Project.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Image)
                   ?? GetVideoTrack()
                   ?? Project.Tracks.FirstOrDefault();
        }

        return GetVideoTrack() ?? Project.Tracks.FirstOrDefault();
    }

    /// <summary>True when a media file can be inserted onto the specified track kind.</summary>
    public bool CanDropFileOnTrack(string filePath, Track track)
    {
        if (string.IsNullOrWhiteSpace(filePath) || track is null)
        {
            return false;
        }

        if (AudioExtensions.Contains(Path.GetExtension(filePath)))
        {
            return track.Kind == TrackKind.Audio;
        }

        return track.Kind is TrackKind.Video or TrackKind.Image;
    }

    /// <summary>
    /// Uses the hovered track when it accepts the file, otherwise falls back to the default
    /// lane for that media kind (audio, images, video).
    /// </summary>
    public Track? ResolveDropTrack(string filePath, Track? hoveredTrack)
    {
        if (hoveredTrack is not null && CanDropFileOnTrack(filePath, hoveredTrack))
        {
            return hoveredTrack;
        }

        return GetDefaultTrackForFile(filePath);
    }

    /// <summary>Opens a dialog and adds the chosen media files to the Media Pool tab.</summary>
    [RelayCommand]
    private void ImportMedia()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Импорт медиа в медиапул",
            Multiselect = true,
            CheckFileExists = true,
            Filter = MediaFileFilter
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        int added = 0;
        foreach (var file in dialog.FileNames)
        {
            if (AddToMediaPool(file))
            {
                added++;
            }
        }

        if (added > 0)
        {
            ShowStatus($"Импортировано в медиапул: {added}");
        }
    }

    /// <summary>Inserts a Media Pool card onto a suitable timeline track at the playhead.</summary>
    [RelayCommand]
    private void AddMediaPoolItemToTimeline(MediaPoolItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (!File.Exists(item.FilePath))
        {
            ShowStatus($"Файл не найден: {item.Name}");
            return;
        }

        var track = GetDefaultTrackForFile(item.FilePath);
        if (track is null)
        {
            return;
        }

        AddClip(item.FilePath, track, CurrentTime);
    }

    /// <summary>
    /// Registers a file in the project Media Pool and adds its card to the left panel.
    /// Returns false when the file is already present.
    /// </summary>
    public bool AddToMediaPool(string filePath)
    {
        return AddMediaPoolEntry(filePath, persist: true);
    }

    private bool AddMediaPoolEntry(string filePath, bool persist)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception)
        {
            return false;
        }

        if (MediaPoolItems.Any(item =>
                string.Equals(item.FilePath, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (persist)
        {
            Project.MediaPoolPaths.Add(fullPath);
        }

        MediaPoolKind kind;
        TimeSpan? duration;
        if (VideoDecoderService.IsImageFile(fullPath))
        {
            kind = MediaPoolKind.Image;
            duration = null;
        }
        else if (AudioExtensions.Contains(Path.GetExtension(fullPath)))
        {
            kind = MediaPoolKind.Audio;
            duration = _decoder.GetMediaDuration(fullPath);
        }
        else
        {
            kind = MediaPoolKind.Video;
            duration = _decoder.GetMediaDuration(fullPath);
        }

        var item = new MediaPoolItem(fullPath, kind, duration);
        MediaPoolItems.Add(item);

        if (kind != MediaPoolKind.Audio)
        {
            _ = LoadMediaThumbnailAsync(item);
        }

        return true;
    }

    private async Task LoadMediaThumbnailAsync(MediaPoolItem item)
    {
        try
        {
            var thumbnail = await _thumbnails.GetMediaThumbnailAsync(item.FilePath).ConfigureAwait(true);
            if (thumbnail is null || _disposed || !MediaPoolItems.Contains(item))
            {
                return;
            }

            item.Thumbnail = thumbnail;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Media pool thumbnail failed: {ex.Message}");
        }
    }

    private void RebuildMediaPoolItems()
    {
        MediaPoolItems.Clear();
        foreach (var path in Project.MediaPoolPaths)
        {
            AddMediaPoolEntry(path, persist: false);
        }
    }

    /// <summary>Lowest audio track, used for the audio half of a video file.</summary>
    private Track? GetAudioTrack()
    {
        return Project.Tracks
            .Where(t => t.Kind == TrackKind.Audio)
            .OrderBy(t => t.LayerIndex)
            .FirstOrDefault();
    }

    /// <summary>Lowest regular video track, used when a video is dropped onto an audio lane.</summary>
    private Track? GetVideoTrack()
    {
        return Project.Tracks
            .Where(t => t.Kind == TrackKind.Video)
            .OrderBy(t => t.LayerIndex)
            .FirstOrDefault();
    }

    /// <summary>Text overlay track, if the user has not removed it.</summary>
    public Track? GetTextTrack()
    {
        return Project.Tracks
            .Where(t => t.Kind == TrackKind.Text)
            .OrderBy(t => t.LayerIndex)
            .FirstOrDefault();
    }

    private TextClip? AddTextClip(
        string text,
        double fontSize,
        string colorHex,
        double positionX,
        double positionY,
        TimeSpan? startTime = null,
        bool preservePosition = false)
    {
        var track = GetTextTrack() ?? Project.Tracks.OrderByDescending(t => t.LayerIndex).FirstOrDefault();
        if (track is null)
        {
            return null;
        }

        var start = startTime ?? CurrentTime;
        if (start < TimeSpan.Zero)
        {
            start = TimeSpan.Zero;
        }

        var clip = new TextClip(text, start, DefaultTextDuration)
        {
            FontSize = fontSize,
            TextColorHex = colorHex,
            PositionX = positionX,
            PositionY = positionY
        };

        track.Clips.Add(clip);

        if (IsAutoRippleEnabled && !preservePosition)
        {
            RippleTrack(track, clip);
        }
        else
        {
            ApplyCrossfadesAndSync(track);
        }

        SelectedClip = clip;
        InvalidateProject();
        return clip;
    }

    /// <summary>
    /// Creates a standard text clip at the given timeline position. Used when the
    /// "Обычный текст" tile is dropped onto the text track under the mouse pointer; the
    /// user then adjusts font size, colour and position in the properties inspector.
    /// </summary>
    public TextClip? AddTextAt(TimeSpan startTime)
    {
        var start = startTime < TimeSpan.Zero ? TimeSpan.Zero : startTime;
        return AddTextClip("Новый текст", 72, "#FFFFFFFF", 0.5, 0.5, start, preservePosition: true);
    }

    /// <summary>
    /// True when a clip may live on the given track: audio clips only move between audio
    /// tracks, visual clips move between video/image lanes, and text between visual lanes.
    /// </summary>
    public static bool CanMoveClipToTrack(TimelineClip clip, Track track)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(track);

        return clip switch
        {
            AudioClip => track.Kind == TrackKind.Audio,
            TextClip => track.Kind != TrackKind.Audio,
            _ => track.Kind is TrackKind.Video or TrackKind.Image
        };
    }

    /// <summary>
    /// Moves a clip in time and, optionally, to another compatible track. Linked audio keeps
    /// its LinkedGroupId and follows the video (and vice versa) in time only.
    /// </summary>
    public void MoveClip(
        TimelineClip clip,
        Track sourceTrack,
        Track targetTrack,
        TimeSpan newStartTime,
        bool independentEditing = false)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(sourceTrack);
        ArgumentNullException.ThrowIfNull(targetTrack);

        if (newStartTime < TimeSpan.Zero)
        {
            newStartTime = TimeSpan.Zero;
        }

        var currentTrack = FindTrack(clip) ?? sourceTrack;
        if (!CanMoveClipToTrack(clip, targetTrack))
        {
            targetTrack = currentTrack;
        }

        bool trackChanged = !ReferenceEquals(currentTrack, targetTrack);
        var delta = newStartTime - clip.StartTime;
        if (delta == TimeSpan.Zero && !trackChanged)
        {
            return;
        }

        var linked = independentEditing ? null : FindLinkedClip(clip);

        if (trackChanged)
        {
            // Add to the new track before removing from the old one so the clip stays
            // selected while the collection notifications are processed.
            targetTrack.Clips.Add(clip);
            currentTrack.Clips.Remove(clip);
        }

        clip.StartTime = newStartTime;

        if (linked is { } linkedClip)
        {
            linkedClip.Clip.StartTime = Max(TimeSpan.Zero, linkedClip.Clip.StartTime + delta);
        }

        if (IsAutoRippleEnabled)
        {
            // The magnet repacks both lanes: the one the clip left and the one it joined.
            if (trackChanged)
            {
                RippleTrack(currentTrack);
            }

            RippleTrack(targetTrack, clip);

            if (linked is { } linkedRipple && !ReferenceEquals(linkedRipple.Track, targetTrack))
            {
                RippleTrack(linkedRipple.Track, linkedRipple.Clip);
            }
        }
        else
        {
            if (trackChanged)
            {
                ApplyCrossfades(currentTrack);
            }

            ApplyCrossfadesAndSync(targetTrack);

            if (linked is { } linkedFades && !ReferenceEquals(linkedFades.Track, targetTrack))
            {
                ApplyCrossfadesAndSync(linkedFades.Track);
            }
        }

        if (linked is { } synced)
        {
            SyncLinkedPosition(clip, synced.Clip);
        }
    }

    /// <summary>Moves the left edge of a clip, adjusting duration and source offset.</summary>
    public void TrimClipStart(
        TimelineClip clip,
        Track track,
        TimeSpan desiredStartTime,
        bool independentEditing = false)
    {
        var endTime = clip.EndTime;
        var earliestStart = HasSourceLimits(clip)
            ? clip.StartTime - clip.SourceOffset
            : TimeSpan.Zero;

        if (earliestStart < TimeSpan.Zero)
        {
            earliestStart = TimeSpan.Zero;
        }

        var latestStart = endTime - MinimumClipDuration;
        if (latestStart < earliestStart)
        {
            latestStart = earliestStart;
        }

        var newStartTime = Clamp(desiredStartTime, earliestStart, latestStart);
        var delta = newStartTime - clip.StartTime;
        if (delta == TimeSpan.Zero)
        {
            return;
        }

        if (HasSourceLimits(clip))
        {
            var newOffset = clip.SourceOffset + delta;
            clip.SourceOffset = newOffset < TimeSpan.Zero ? TimeSpan.Zero : newOffset;
        }

        clip.StartTime = newStartTime;
        clip.Duration = endTime - newStartTime;

        var linked = independentEditing ? null : FindLinkedClip(clip);
        if (linked is { } linkedClip)
        {
            SyncLinkedPosition(clip, linkedClip.Clip);
        }

        RippleAfterEdit(clip, track, linked);

        if (linked is { } synced)
        {
            SyncLinkedPosition(clip, synced.Clip);
        }
    }

    /// <summary>Moves the right edge of a clip, changing its duration.</summary>
    public void TrimClipEnd(
        TimelineClip clip,
        Track track,
        TimeSpan desiredEndTime,
        bool independentEditing = false)
    {
        var minimumEnd = clip.StartTime + MinimumClipDuration;
        var newEndTime = desiredEndTime < minimumEnd ? minimumEnd : desiredEndTime;

        var maxDuration = GetMaxDuration(clip);
        if (maxDuration.HasValue)
        {
            var maximumEnd = clip.StartTime + maxDuration.Value;
            if (newEndTime > maximumEnd)
            {
                newEndTime = maximumEnd;
            }

            if (newEndTime < minimumEnd)
            {
                newEndTime = minimumEnd;
            }
        }

        var newDuration = newEndTime - clip.StartTime;
        if (newDuration == clip.Duration)
        {
            return;
        }

        clip.Duration = newDuration;

        var linked = independentEditing ? null : FindLinkedClip(clip);
        if (linked is { } linkedClip)
        {
            SyncLinkedPosition(clip, linkedClip.Clip);
        }

        RippleAfterEdit(clip, track, linked);

        if (linked is { } synced)
        {
            SyncLinkedPosition(clip, synced.Clip);
        }
    }

    /// <summary>
    /// Applies the magnetic timeline after an edit: the edited track (and the track of its
    /// linked clip) is compacted so no empty gaps remain to the right of the edit.
    /// </summary>
    private void RippleAfterEdit(
        TimelineClip clip,
        Track track,
        (TimelineClip Clip, Track Track)? linked)
    {
        if (IsAutoRippleEnabled)
        {
            RippleTrack(track, clip);

            if (linked is { } linkedClip && !ReferenceEquals(linkedClip.Track, track))
            {
                RippleTrack(linkedClip.Track, linkedClip.Clip);
            }
        }
        else
        {
            ApplyCrossfadesAndSync(track);

            if (linked is { } linkedClip && !ReferenceEquals(linkedClip.Track, track))
            {
                ApplyCrossfadesAndSync(linkedClip.Track);
            }
        }
    }

    /// <summary>Compacts one track so its clips have no empty gaps.</summary>
    private void RippleTrack(Track track, TimelineClip? preserveFirstPosition = null)
    {
        var clips = track.Clips
            .OrderBy(c => c.StartTime)
            .ThenBy(c => c.Id)
            .ToList();

        if (clips.Count == 0)
        {
            return;
        }

        if (!IsAutoRippleEnabled)
        {
            ApplyCrossfadesAndSync(track);
            return;
        }

        // Remember existing cross-dissolve overlaps so the magnetic timeline does not
        // destroy them while pulling clips together.
        var overlaps = new TimeSpan[clips.Count];
        for (int i = 1; i < clips.Count; i++)
        {
            var overlap = clips[i - 1].EndTime - clips[i].StartTime;
            overlaps[i] = overlap > TimeSpan.Zero ? overlap : TimeSpan.Zero;
        }

        var first = clips[0];
        if (preserveFirstPosition is null || !ReferenceEquals(first, preserveFirstPosition))
        {
            first.StartTime = TimeSpan.Zero;
        }
        else if (first.StartTime < TimeSpan.Zero)
        {
            first.StartTime = TimeSpan.Zero;
        }

        var cursor = first.EndTime;
        for (int i = 1; i < clips.Count; i++)
        {
            var start = cursor - overlaps[i];
            if (start < TimeSpan.Zero)
            {
                start = TimeSpan.Zero;
            }

            clips[i].StartTime = start;
            cursor = clips[i].EndTime;
        }

        ApplyCrossfadesAndSync(track);
    }

    /// <summary>Finds the clip that shares this clip's linked group, if any.</summary>
    private (TimelineClip Clip, Track Track)? FindLinkedClip(TimelineClip clip)
    {
        if (clip.LinkedGroupId is not { } groupId)
        {
            return null;
        }

        foreach (var track in Project.Tracks)
        {
            foreach (var candidate in track.Clips)
            {
                if (!ReferenceEquals(candidate, clip) && candidate.LinkedGroupId == groupId)
                {
                    return (candidate, track);
                }
            }
        }

        return null;
    }

    private static void SyncLinkedPosition(TimelineClip source, TimelineClip target)
    {
        target.StartTime = source.StartTime;
        target.Duration = source.Duration;
        target.SourceOffset = source.SourceOffset;
    }

    /// <summary>
    /// Recalculates automatic cross-dissolves: overlapping neighbours on the same track
    /// receive FadeOut on the left clip and FadeIn on the right clip.
    /// </summary>
    public static void ApplyCrossfades(Track track)
    {
        var clips = track.Clips.OrderBy(c => c.StartTime).ToList();

        foreach (var clip in clips)
        {
            if (!clip.FadeInIsManual)
            {
                clip.FadeInDuration = TimeSpan.Zero;
            }

            if (!clip.FadeOutIsManual)
            {
                clip.FadeOutDuration = TimeSpan.Zero;
            }
        }

        for (int i = 0; i < clips.Count - 1; i++)
        {
            var left = clips[i];
            var right = clips[i + 1];
            var overlap = left.EndTime - right.StartTime;
            if (overlap <= TimeSpan.Zero)
            {
                continue;
            }

            if (!left.FadeOutIsManual)
            {
                left.FadeOutDuration = Min(overlap, left.Duration);
            }

            if (!right.FadeInIsManual)
            {
                right.FadeInDuration = Min(overlap, right.Duration);
            }
        }
    }

    /// <summary>Recalculates crossfades and copies them onto linked audio clips.</summary>
    private void ApplyCrossfadesAndSync(Track track)
    {
        ApplyCrossfades(track);
        SyncLinkedAudioFades();
    }

    /// <summary>
    /// A video cross-dissolve must also fade the sound of the linked audio clips
    /// (matched through <see cref="TimelineClip.LinkedGroupId"/>), otherwise the
    /// audio cuts abruptly at the junction.
    /// </summary>
    private void SyncLinkedAudioFades()
    {
        var audioByGroup = new Dictionary<Guid, List<AudioClip>>();

        foreach (var track in Project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip is AudioClip audio && audio.LinkedGroupId is { } groupId)
                {
                    if (!audioByGroup.TryGetValue(groupId, out var list))
                    {
                        list = new List<AudioClip>();
                        audioByGroup[groupId] = list;
                    }

                    list.Add(audio);
                }
            }
        }

        if (audioByGroup.Count == 0)
        {
            return;
        }

        foreach (var track in Project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip is not VideoClip video || video.LinkedGroupId is not { } groupId ||
                    !audioByGroup.TryGetValue(groupId, out var audioClips))
                {
                    continue;
                }

                foreach (var audio in audioClips)
                {
                    audio.FadeInDuration = video.FadeInDuration;
                    audio.FadeOutDuration = video.FadeOutDuration;
                }
            }
        }
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        if (IsPlaying)
        {
            PausePlayback();
            return;
        }

        if (Project.Duration <= TimeSpan.Zero)
        {
            return;
        }

        if (CurrentTime >= Project.Duration)
        {
            CurrentTime = TimeSpan.Zero;
        }

        StartPlaybackAt(CurrentTime);
    }

    [RelayCommand]
    private void Stop()
    {
        _playbackTimer.Stop();
        _playbackClock.Reset();
        _audio.Stop();
        IsPlaying = false;
        CurrentTime = TimeSpan.Zero;
    }

    /// <summary>Opens a file dialog and inserts the selected media files at the playhead.</summary>
    [RelayCommand]
    private void AddMedia()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить медиа",
            Multiselect = true,
            CheckFileExists = true,
            Filter = MediaFileFilter
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var insertTime = CurrentTime;
        foreach (var file in dialog.FileNames)
        {
            var track = GetDefaultTrackForFile(file);
            if (track is null)
            {
                continue;
            }

            var clip = AddClip(file, track, insertTime);
            if (clip is not null)
            {
                insertTime = clip.StartTime + clip.Duration;
            }
        }
    }

    /// <summary>
    /// Creates an empty project with the four default tracks. Confirms first when the
    /// current project already contains clips (Ctrl+N).
    /// </summary>
    [RelayCommand]
    private void NewProject()
    {
        if (ProjectHasClips())
        {
            var answer = MessageBox.Show(
                "Текущий проект содержит клипы. Несохранённые изменения будут потеряны.\n\nСоздать новый проект?",
                "Новый проект",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        ApplyProject(new EditorProject(), isAutoRippleEnabled: true, filePath: null);
        ShowStatus("Новый проект создан");
    }

    /// <summary>Opens a .sve project file selected in the standard dialog (Ctrl+O).</summary>
    [RelayCommand]
    private void OpenProject()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Открыть проект",
            Filter = ProjectStorageService.FileFilter,
            DefaultExt = ProjectStorageService.FileExtension,
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        LoadProjectFromFile(dialog.FileName);
    }

    /// <summary>
    /// Saves to the current .sve file, or asks for a path the first time (Ctrl+S).
    /// </summary>
    [RelayCommand]
    private void SaveProject()
    {
        if (string.IsNullOrWhiteSpace(ProjectFilePath))
        {
            SaveProjectAs();
            return;
        }

        SaveProjectToFile(ProjectFilePath);
    }

    /// <summary>Always asks for a destination path (Ctrl+Shift+S).</summary>
    [RelayCommand]
    private void SaveProjectAs()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить проект",
            Filter = ProjectStorageService.FileFilter,
            DefaultExt = ProjectStorageService.FileExtension,
            AddExtension = true,
            OverwritePrompt = true
        };

        if (!string.IsNullOrWhiteSpace(ProjectFilePath))
        {
            string? directory = Path.GetDirectoryName(ProjectFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                dialog.InitialDirectory = directory;
            }

            dialog.FileName = Path.GetFileName(ProjectFilePath);
        }
        else
        {
            dialog.FileName = "Проект.sve";
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        SaveProjectToFile(dialog.FileName);
    }

    private void SaveProjectToFile(string filePath)
    {
        try
        {
            _storage.Save(Project, filePath, IsAutoRippleEnabled);
            ProjectFilePath = filePath;
            ShowStatus("Проект сохранен");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось сохранить проект:\n{ex.Message}",
                "Ошибка сохранения",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void LoadProjectFromFile(string filePath)
    {
        try
        {
            var result = _storage.Load(filePath);
            ApplyProject(result.Project, result.IsAutoRippleEnabled, filePath);
            ShowStatus("Проект загружен");

            if (result.MissingFiles.Count > 0)
            {
                const int maxListedFiles = 12;
                string lines = string.Join(
                    Environment.NewLine,
                    result.MissingFiles.Take(maxListedFiles).Select(path => "• " + path));

                if (result.MissingFiles.Count > maxListedFiles)
                {
                    lines += Environment.NewLine +
                             $"…и ещё {result.MissingFiles.Count - maxListedFiles}";
                }

                MessageBox.Show(
                    "Не удалось найти следующие медиафайлы:\n\n" + lines + "\n\n" +
                    "Клипы останутся на таймлайне, но их содержимое не будет отображаться.",
                    "Пропавшие медиафайлы",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось открыть проект:\n{ex.Message}",
                "Ошибка открытия",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Replaces the timeline content with a loaded or freshly created project, resets the
    /// playhead to 00:00:00 and restarts thumbnail extraction for every visual clip.
    /// </summary>
    private void ApplyProject(EditorProject source, bool isAutoRippleEnabled, string? filePath)
    {
        PausePlayback();

        _isApplyingProject = true;
        try
        {
            ClearTransitionSelection();
            SelectedClip = null;

            Project.Tracks.Clear();
            foreach (var track in source.Tracks)
            {
                Project.Tracks.Add(track);
            }

            Project.Width = source.Width;
            Project.Height = source.Height;
            Project.Fps = source.Fps;

            Project.MediaPoolPaths.Clear();
            foreach (var mediaPath in source.MediaPoolPaths)
            {
                Project.MediaPoolPaths.Add(mediaPath);
            }

            IsAutoRippleEnabled = isAutoRippleEnabled;
            ProjectFilePath = filePath;
            CurrentTime = TimeSpan.Zero;
            TimelineScrollOffset = 0.0;

            // Old strips belong to the previous project; new clips must be extracted again.
            _thumbnails.ClearCache();
        }
        finally
        {
            _isApplyingProject = false;
        }

        OnPropertyChanged(nameof(ProjectFormatDisplay));
        RebuildMediaPoolItems();
        InvalidateProject();
        StartThumbnailGeneration();
    }

    private void StartThumbnailGeneration()
    {
        foreach (var track in Project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip is VideoClip &&
                    !string.IsNullOrWhiteSpace(clip.FilePath) &&
                    File.Exists(clip.FilePath))
                {
                    _thumbnails.GetThumbnails(clip, PixelsPerSecond);
                }
            }
        }
    }

    private bool ProjectHasClips()
    {
        return Project.Tracks.Any(track => track.Clips.Count > 0) || Project.MediaPoolPaths.Count > 0;
    }

    /// <summary>Removes the selected clip and its linked partner from the timeline.</summary>
    [RelayCommand]
    public void DeleteSelectedClip()
    {
        DeleteSelectedClipWithMode(false);
    }

    /// <summary>
    /// Removes the selected clip. Unless independent editing is requested (Alt held),
    /// a linked video/audio clip is removed as well.
    /// </summary>
    public void DeleteSelectedClipWithMode(bool independentEditing)
    {
        var clip = SelectedClip;
        if (clip is null)
        {
            return;
        }

        var linked = independentEditing ? null : FindLinkedClip(clip);
        Track? primaryTrack = null;
        Track? linkedTrack = null;

        foreach (var track in Project.Tracks)
        {
            if (primaryTrack is null && track.Clips.Remove(clip))
            {
                primaryTrack = track;
            }

            if (linked is { } linkedClip && linkedTrack is null && track.Clips.Remove(linkedClip.Clip))
            {
                linkedTrack = track;
            }
        }

        _thumbnails.RemoveClip(clip.Id);

        if (linked is { } removedLink)
        {
            _thumbnails.RemoveClip(removedLink.Clip.Id);
        }

        if (primaryTrack is not null)
        {
            RippleTrack(primaryTrack);
        }

        if (linkedTrack is not null && !ReferenceEquals(linkedTrack, primaryTrack))
        {
            RippleTrack(linkedTrack);
        }

        SelectedClip = null;
        InvalidateProject();

        if (IsPlaying)
        {
            ResyncPlayback(CurrentTime);
        }
    }

    /// <summary>Applies a preset colour to the selected text clip.</summary>
    [RelayCommand]
    private void SetTextColor(string? hex)
    {
        if (SelectedTextClip is not { } clip || string.IsNullOrWhiteSpace(hex))
        {
            return;
        }

        clip.TextColorHex = hex;
    }

    /// <summary>Applies a fade-in preset (seconds) to the selected clip and its linked audio.</summary>
    [RelayCommand]
    private void SetFadeInPreset(string? seconds)
    {
        ApplyFadePreset(seconds, fadeOut: false);
    }

    /// <summary>Applies a fade-out preset (seconds) to the selected clip and its linked audio.</summary>
    [RelayCommand]
    private void SetFadeOutPreset(string? seconds)
    {
        ApplyFadePreset(seconds, fadeOut: true);
    }

    /// <summary>
    /// One-click fade presets from the properties panel. The value is written to the
    /// selected clip and to its partner in the same <see cref="TimelineClip.LinkedGroupId"/>,
    /// then the preview/timeline are refreshed immediately.
    /// </summary>
    private void ApplyFadePreset(string? secondsText, bool fadeOut)
    {
        if (SelectedClip is not { } clip)
        {
            return;
        }

        string normalized = (secondsText ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            return;
        }

        ApplyFadeToClipAndLinked(clip, seconds, fadeOut);
        OnPropertyChanged(fadeOut ? nameof(SelectedFadeOutSeconds) : nameof(SelectedFadeInSeconds));

        // A manual value must survive automatic crossfade recalculation.
        InvalidateProject();
    }

    private void ApplyFadeToClipAndLinked(TimelineClip clip, double seconds, bool fadeOut)
    {
        seconds = Math.Clamp(seconds, 0.0, 10.0);
        ApplyFadeToClip(clip, seconds, fadeOut);

        if (clip.LinkedGroupId is { } groupId)
        {
            foreach (var track in Project.Tracks)
            {
                foreach (var linked in track.Clips)
                {
                    if (!ReferenceEquals(linked, clip) && linked.LinkedGroupId == groupId)
                    {
                        ApplyFadeToClip(linked, seconds, fadeOut);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Toggles the black-and-white filter on a visual clip. Used when the "Ч/Б фильтр"
    /// effect tile is dropped onto a clip on the timeline.
    /// </summary>
    public bool ToggleGrayscaleEffect(TimelineClip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);

        if (clip is not VideoClip visual)
        {
            ShowStatus("Ч/Б фильтр применяется к видео и изображениям");
            return false;
        }

        visual.IsGrayscale = !visual.IsGrayscale;

        if (!ReferenceEquals(SelectedClip, visual))
        {
            SelectedClip = visual;
        }

        OnPropertyChanged(nameof(SelectedGrayscale));
        ShowStatus(visual.IsGrayscale ? "Ч/Б фильтр включён" : "Ч/Б фильтр выключен");
        return true;
    }

    /// <summary>
    /// Applies (or resizes) a Cross-Dissolve transition between two adjacent visual clips:
    /// shifts the right clip (and following clips when the magnet is enabled, including
    /// linked audio clips) to create the overlap and sets matching manual fades on both
    /// sides and their linked partners.
    /// </summary>
    public bool ApplyCrossDissolveTransition(
        TimelineClip left,
        TimelineClip right,
        double durationSeconds = 1.0)
    {
        if (!TryResolveTransitionPair(left, right, out var track, out _) || track is null)
        {
            return false;
        }

        if (!UpdateTransitionDuration(track, left, right, durationSeconds))
        {
            return false;
        }

        if (SelectedClip is not null)
        {
            SelectedClip = null;
        }

        _transitionLeft = left;
        _transitionRight = right;
        _transitionTrack = track;
        NotifyTransitionStateChanged();

        double applied = SelectedTransitionDurationSeconds;
        ShowStatus($"Применён переход Cross-Dissolve ({applied.ToString("0.0", CultureInfo.InvariantCulture)} с)");
        return true;
    }

    /// <summary>Quick duration buttons (0.5, 1.0, 1.5, 2.0, 3.0 s) for the selected transition.</summary>
    [RelayCommand]
    private void SetTransitionDurationPreset(string? secondsText)
    {
        string normalized = (secondsText ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            return;
        }

        SelectedTransitionDurationSeconds = seconds;
    }

    /// <summary>
    /// Deletes the selected transition: pushes the right clip (and following clips when
    /// the magnet is enabled, plus linked audio) back so the clips meet edge to edge and
    /// clears the fade-out/fade-in pair on the joint.
    /// </summary>
    [RelayCommand]
    public void DeleteSelectedTransition()
    {
        if (!HasSelectedTransition ||
            _transitionLeft is null ||
            _transitionRight is null ||
            _transitionTrack is null)
        {
            return;
        }

        var left = _transitionLeft;
        var right = _transitionRight;
        var track = _transitionTrack;

        double overlap = Math.Max(0.0, (left.EndTime - right.StartTime).TotalSeconds);
        if (overlap > 0.0001)
        {
            ShiftClipsFrom(track, right, TimeSpan.FromSeconds(overlap));
        }

        ClearTransitionFades(left, right);
        ApplyCrossfadesAndSync(track);

        _transitionLeft = null;
        _transitionRight = null;
        _transitionTrack = null;
        NotifyTransitionStateChanged();
        InvalidateProject();
        ShowStatus("Переход удалён");
    }

    private bool TryResolveTransitionPair(
        TimelineClip left,
        TimelineClip right,
        out Track? track,
        out int leftIndex)
    {
        track = null;
        leftIndex = -1;

        if (left is not VideoClip || right is not VideoClip)
        {
            return false;
        }

        var found = FindTrack(left);
        if (found is null || !ReferenceEquals(FindTrack(right), found))
        {
            return false;
        }

        var ordered = found.Clips
            .OrderBy(c => c.StartTime)
            .ThenBy(c => c.Id)
            .ToList();
        int index = ordered.IndexOf(left);
        if (index < 0 || index + 1 >= ordered.Count || !ReferenceEquals(ordered[index + 1], right))
        {
            return false;
        }

        track = found;
        leftIndex = index;
        return true;
    }

    private static double GetMaxTransitionDuration(TimelineClip left, TimelineClip right)
    {
        double halfShorter = Math.Min(left.Duration.TotalSeconds, right.Duration.TotalSeconds) / 2.0;
        return Math.Clamp(halfShorter, 0.0, 10.0);
    }

    private bool UpdateTransitionDuration(Track track, TimelineClip left, TimelineClip right, double seconds)
    {
        double max = GetMaxTransitionDuration(left, right);
        if (max < 0.05)
        {
            return false;
        }

        double clamped = Math.Min(Math.Max(seconds, 0.05), max);
        var desiredRightStart = left.EndTime - TimeSpan.FromSeconds(clamped);
        if (desiredRightStart < TimeSpan.Zero)
        {
            desiredRightStart = TimeSpan.Zero;
        }

        var delta = desiredRightStart - right.StartTime;
        if (delta != TimeSpan.Zero)
        {
            ShiftClipsFrom(track, right, delta);
        }

        ApplyFadeToClipAndLinked(left, clamped, fadeOut: true);
        ApplyFadeToClipAndLinked(right, clamped, fadeOut: false);
        ApplyCrossfadesAndSync(track);
        InvalidateProject();
        return true;
    }

    /// <summary>
    /// Shifts the anchor clip and, when the magnet is enabled, every clip to its right on
    /// the same track. Linked clips (audio/video partners sharing LinkedGroupId) follow by
    /// the same delta even when they live on another track.
    /// </summary>
    private void ShiftClipsFrom(Track track, TimelineClip anchor, TimeSpan delta)
    {
        if (delta == TimeSpan.Zero)
        {
            return;
        }

        var ordered = track.Clips
            .OrderBy(c => c.StartTime)
            .ThenBy(c => c.Id)
            .ToList();
        int index = ordered.IndexOf(anchor);
        if (index < 0)
        {
            return;
        }

        var targets = new HashSet<TimelineClip>();
        if (IsAutoRippleEnabled)
        {
            for (int i = index; i < ordered.Count; i++)
            {
                targets.Add(ordered[i]);
            }
        }
        else
        {
            targets.Add(anchor);
        }

        var groupIds = targets
            .Where(c => c.LinkedGroupId.HasValue)
            .Select(c => c.LinkedGroupId!.Value)
            .ToHashSet();

        if (groupIds.Count > 0)
        {
            foreach (var projectTrack in Project.Tracks)
            {
                foreach (var candidate in projectTrack.Clips)
                {
                    if (candidate.LinkedGroupId is { } groupId && groupIds.Contains(groupId))
                    {
                        targets.Add(candidate);
                    }
                }
            }
        }

        foreach (var clip in targets)
        {
            var newStart = clip.StartTime + delta;
            clip.StartTime = newStart < TimeSpan.Zero ? TimeSpan.Zero : newStart;
        }
    }

    private void ClearTransitionFades(TimelineClip left, TimelineClip right)
    {
        ClearFadeOnClipAndLinked(left, fadeOut: true);
        ClearFadeOnClipAndLinked(right, fadeOut: false);
    }

    private void ClearFadeOnClipAndLinked(TimelineClip clip, bool fadeOut)
    {
        ClearFadeOnSingleClip(clip, fadeOut);

        if (clip.LinkedGroupId is not { } groupId)
        {
            return;
        }

        foreach (var track in Project.Tracks)
        {
            foreach (var linked in track.Clips)
            {
                if (!ReferenceEquals(linked, clip) && linked.LinkedGroupId == groupId)
                {
                    ClearFadeOnSingleClip(linked, fadeOut);
                }
            }
        }
    }

    private static void ClearFadeOnSingleClip(TimelineClip clip, bool fadeOut)
    {
        if (fadeOut)
        {
            clip.FadeOutDuration = TimeSpan.Zero;
            clip.FadeOutIsManual = false;
        }
        else
        {
            clip.FadeInDuration = TimeSpan.Zero;
            clip.FadeInIsManual = false;
        }
    }

    private static void ApplyFadeToClip(TimelineClip clip, double seconds, bool fadeOut)
    {
        double maximum = Math.Max(0.0, clip.Duration.TotalSeconds);
        double duration = Math.Clamp(seconds, 0.0, maximum);

        if (fadeOut)
        {
            clip.FadeOutIsManual = true;
            clip.FadeOutDuration = TimeSpan.FromSeconds(duration);
        }
        else
        {
            clip.FadeInIsManual = true;
            clip.FadeInDuration = TimeSpan.FromSeconds(duration);
        }
    }

    /// <summary>Links a video/audio pair or breaks the link of the current selection (Ctrl+L).</summary>
    [RelayCommand(CanExecute = nameof(CanToggleLink))]
    private void ToggleLink()
    {
        if (IsSelectionLinked)
        {
            UnlinkSelectedClips();
        }
        else
        {
            LinkSelectedClips();
        }
    }

    /// <summary>
    /// Finds a video/audio pair to link: the Shift-selected clips when several are
    /// selected, otherwise a partner that starts at exactly the same timeline position.
    /// </summary>
    private bool TryGetLinkPair(out TimelineClip visual, out AudioClip audio)
    {
        visual = null!;
        audio = null!;

        var candidates = SelectedClips.Count > 0
            ? SelectedClips.ToList()
            : SelectedClip is null
                ? new List<TimelineClip>()
                : new List<TimelineClip> { SelectedClip };

        if (candidates.Count == 0)
        {
            return false;
        }

        if (candidates.Count == 1)
        {
            var source = candidates[0];
            foreach (var track in Project.Tracks)
            {
                foreach (var candidate in track.Clips)
                {
                    if (ReferenceEquals(candidate, source) ||
                        Math.Abs((candidate.StartTime - source.StartTime).Ticks) > TimeSpan.TicksPerMillisecond)
                    {
                        continue;
                    }

                    bool oppositePair =
                        (source is AudioClip && candidate is VideoClip) ||
                        (source is VideoClip && candidate is AudioClip);

                    if (oppositePair)
                    {
                        candidates.Add(candidate);
                    }
                }
            }
        }

        visual = candidates.OfType<VideoClip>().FirstOrDefault()!;
        audio = candidates.OfType<AudioClip>().FirstOrDefault()!;
        return visual is not null && audio is not null && !ReferenceEquals(visual, audio);
    }

    private void LinkSelectedClips()
    {
        if (!TryGetLinkPair(out var visual, out var audio))
        {
            return;
        }

        var groupId = Guid.NewGuid();
        visual.LinkedGroupId = groupId;
        audio.LinkedGroupId = groupId;

        // A linked pair usually points at the same source file, so keep the audio
        // exactly under the picture before any later move/trim.
        if (string.Equals(visual.FilePath, audio.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            audio.StartTime = visual.StartTime;
            audio.Duration = visual.Duration;
            audio.SourceOffset = visual.SourceOffset;
        }

        // The linked audio clip takes over the sound; AudioPlaybackService mutes the
        // internal audio stream of the video clip while the pair stays linked.
        SyncLinkedAudioFades();
        InvalidateProject();
        NotifySelectionState();
    }

    private void UnlinkSelectedClips()
    {
        var groups = new HashSet<Guid>();

        IEnumerable<TimelineClip> selected = SelectedClips.Count > 0
            ? SelectedClips
            : SelectedClip is null
                ? Array.Empty<TimelineClip>()
                : new[] { SelectedClip };

        foreach (var clip in selected)
        {
            if (clip.LinkedGroupId is { } groupId)
            {
                groups.Add(groupId);
            }
        }

        if (groups.Count == 0)
        {
            return;
        }

        foreach (var track in Project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (clip.LinkedGroupId is { } groupId && groups.Contains(groupId))
                {
                    clip.LinkedGroupId = null;
                }
            }
        }

        InvalidateProject();
        NotifySelectionState();
    }

    /// <summary>
    /// Splits the clip under the playhead (or the selected clip when the playhead is
    /// inside it). Linked pairs are split together and the right halves receive a new
    /// shared group id, so both halves stay linked internally.
    /// </summary>
    [RelayCommand]
    public void SplitAtPlayhead()
    {
        var resolved = ResolveSplitTarget(CurrentTime);
        if (resolved is null)
        {
            return;
        }

        var (target, targetTrack) = resolved.Value;
        var members = new List<(TimelineClip Clip, Track Track)>();

        if (target.LinkedGroupId is { } groupId)
        {
            foreach (var track in Project.Tracks)
            {
                foreach (var clip in track.Clips)
                {
                    if (clip.LinkedGroupId == groupId)
                    {
                        members.Add((clip, track));
                    }
                }
            }
        }
        else
        {
            members.Add((target, targetTrack));
        }

        var splittable = members
            .Where(member => IsStrictlyInside(member.Clip, CurrentTime))
            .ToList();

        if (splittable.Count == 0)
        {
            return;
        }

        bool splitGroup = target.LinkedGroupId.HasValue && splittable.Count > 1;
        Guid? rightGroupId = splitGroup ? Guid.NewGuid() : null;
        var affectedTracks = new HashSet<Track>();

        foreach (var member in splittable)
        {
            SplitClip(member.Clip, member.Track, CurrentTime, rightGroupId);
            affectedTracks.Add(member.Track);
        }

        SetSingleSelection(target);

        foreach (var track in affectedTracks)
        {
            ApplyCrossfadesAndSync(track);
        }

        InvalidateProject();
        CommitTimelineEdit();
    }

    /// <summary>
    /// Picks the clip to split: the selected clip when the playhead is strictly inside
    /// it, otherwise the topmost video clip under the playhead.
    /// </summary>
    private (TimelineClip Clip, Track Track)? ResolveSplitTarget(TimeSpan time)
    {
        if (SelectedClip is { } selected &&
            FindTrack(selected) is { } selectedTrack &&
            IsStrictlyInside(selected, time))
        {
            return (selected, selectedTrack);
        }

        foreach (var track in Project.Tracks.OrderByDescending(t => t.LayerIndex))
        {
            if (track.Kind == TrackKind.Audio)
            {
                continue;
            }

            var candidate = track.Clips
                .Where(clip => clip is VideoClip && IsStrictlyInside(clip, time))
                .OrderBy(clip => clip.StartTime)
                .LastOrDefault();

            if (candidate is not null)
            {
                return (candidate, track);
            }
        }

        return null;
    }

    private Track? FindTrack(TimelineClip clip)
    {
        foreach (var track in Project.Tracks)
        {
            if (track.Clips.Contains(clip))
            {
                return track;
            }
        }

        return null;
    }

    private static bool IsStrictlyInside(TimelineClip clip, TimeSpan time)
    {
        return clip.Duration > TimeSpan.Zero &&
               time - clip.StartTime >= SplitMargin &&
               clip.EndTime - time >= SplitMargin;
    }

    private void SplitClip(TimelineClip clip, Track track, TimeSpan cut, Guid? rightGroupId)
    {
        var leftDuration = cut - clip.StartTime;
        var right = CloneClipContent(clip);

        right.StartTime = cut;
        right.Duration = clip.EndTime - cut;
        right.SourceOffset = clip.SourceOffset + leftDuration;
        right.LinkedGroupId = rightGroupId;

        // The cut edge must be clean: no fade-in on the right half and no fade-out
        // on the left half. Outer fades (left fade-in, right fade-out) are preserved.
        right.FadeInDuration = TimeSpan.Zero;
        right.FadeInIsManual = false;

        clip.Duration = leftDuration;
        clip.FadeOutDuration = TimeSpan.Zero;
        clip.FadeOutIsManual = false;

        track.Clips.Add(right);
    }

    private static TimelineClip CloneClipContent(TimelineClip source)
    {
        TimelineClip clone = source switch
        {
            TextClip text => new TextClip
            {
                Text = text.Text,
                FontSize = text.FontSize,
                TextColorHex = text.TextColorHex,
                PositionX = text.PositionX,
                PositionY = text.PositionY
            },
            AudioClip => new AudioClip(),
            ImageClip => new ImageClip(),
            _ => new VideoClip()
        };

        clone.Name = source.Name;
        clone.FilePath = source.FilePath;
        clone.Opacity = source.Opacity;
        clone.Volume = source.Volume;
        clone.FadeInDuration = source.FadeInDuration;
        clone.FadeOutDuration = source.FadeOutDuration;
        clone.FadeInIsManual = source.FadeInIsManual;
        clone.FadeOutIsManual = source.FadeOutIsManual;

        if (clone is VideoClip visual && source is VideoClip sourceVisual)
        {
            visual.ScaleX = sourceVisual.ScaleX;
            visual.ScaleY = sourceVisual.ScaleY;
            visual.OffsetX = sourceVisual.OffsetX;
            visual.OffsetY = sourceVisual.OffsetY;
            visual.IsGrayscale = sourceVisual.IsGrayscale;
        }

        return clone;
    }

    /// <summary>Adds a new video track above the existing video tracks.</summary>
    [RelayCommand]
    private void AddVideoTrack()
    {
        int count = Project.Tracks.Count(t => t.Kind == TrackKind.Video);
        var track = new Track(0, $"Видео {count + 1}", TrackKind.Video);

        int insertIndex = Project.Tracks.Count;
        for (int i = Project.Tracks.Count - 1; i >= 0; i--)
        {
            if (Project.Tracks[i].Kind == TrackKind.Video)
            {
                insertIndex = i + 1;
                break;
            }
        }

        Project.Tracks.Insert(insertIndex, track);
        RenumberTracks();
        InvalidateProject();
    }

    /// <summary>Adds a new audio track inside the audio block at the bottom.</summary>
    [RelayCommand]
    private void AddAudioTrack()
    {
        int count = Project.Tracks.Count(t => t.Kind == TrackKind.Audio);
        var track = new Track(0, $"Аудио {count + 1}", TrackKind.Audio);

        int insertIndex = 0;
        for (int i = 0; i < Project.Tracks.Count; i++)
        {
            if (Project.Tracks[i].Kind == TrackKind.Audio)
            {
                insertIndex = i + 1;
            }
        }

        Project.Tracks.Insert(insertIndex, track);
        RenumberTracks();
        InvalidateProject();
    }

    /// <summary>True when an empty track can be removed without losing the last video/audio lane.</summary>
    public bool CanRemoveTrack(Track track)
    {
        if (track.Clips.Count > 0)
        {
            return false;
        }

        return track.Kind switch
        {
            TrackKind.Audio => Project.Tracks.Count(t => t.Kind == TrackKind.Audio) > 1,
            TrackKind.Video => Project.Tracks.Count(t => t.Kind == TrackKind.Video) > 1,
            _ => Project.Tracks.Any(t => t.Kind == TrackKind.Video)
        };
    }

    /// <summary>Removes an empty track and keeps the layer indices contiguous.</summary>
    public bool RemoveEmptyTrack(Track track)
    {
        if (!CanRemoveTrack(track))
        {
            return false;
        }

        Project.Tracks.Remove(track);
        RenumberTracks();
        InvalidateProject();
        return true;
    }

    private void RenumberTracks()
    {
        for (int i = 0; i < Project.Tracks.Count; i++)
        {
            if (Project.Tracks[i].LayerIndex != i)
            {
                Project.Tracks[i].LayerIndex = i;
            }
        }
    }

    [RelayCommand]
    private void ZoomInTimeline()
    {
        PixelsPerSecond = Math.Clamp(PixelsPerSecond * 1.2, MinPixelsPerSecond, MaxPixelsPerSecond);
    }

    [RelayCommand]
    private void ZoomOutTimeline()
    {
        PixelsPerSecond = Math.Clamp(PixelsPerSecond / 1.2, MinPixelsPerSecond, MaxPixelsPerSecond);
    }

    private void NotifySelectionState()
    {
        OnPropertyChanged(nameof(LinkButtonText));
        OnPropertyChanged(nameof(CanToggleLink));
        ToggleLinkCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Renders the project into an MP4 file in the background, updating the toolbar
    /// progress. On success offers to open the folder with the finished video.
    /// </summary>
    public async Task StartExportAsync(ExportSettings settings, string outputPath)
    {
        if (IsExporting || _disposed)
        {
            return;
        }

        _exportCancellation = new CancellationTokenSource();
        var token = _exportCancellation.Token;
        IsExporting = true;
        ExportProgress = 0.0;
        ExportStatusText = "Подготовка...";

        var progress = new Progress<ExportProgress>(update =>
        {
            ExportProgress = update.Percent;
            ExportStatusText = update.Status;
        });

        try
        {
            await VideoExportService.ExportAsync(
                Project,
                settings,
                outputPath,
                _compositor,
                _audio,
                progress,
                token);

            ExportProgress = 100.0;
            ExportStatusText = "Экспорт завершён";

            if (!_disposed)
            {
                var answer = MessageBox.Show(
                    $"Видео сохранено:\n{outputPath}\n\nОткрыть папку с готовым видео?",
                    "Экспорт завершён",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (answer == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{outputPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            ExportStatusText = "Экспорт отменён";
        }
        catch (Exception ex)
        {
            ExportStatusText = "Ошибка экспорта";
            if (_disposed)
            {
                Debug.WriteLine($"VideoExportService failed during shutdown: {ex}");
            }
            else
            {
                MessageBox.Show(
                    $"Не удалось выполнить экспорт:\n{ex.Message}",
                    "Ошибка экспорта",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            IsExporting = false;
            _exportCancellation?.Dispose();
            _exportCancellation = null;
        }
    }

    /// <summary>Requests cancellation of the running export.</summary>
    [RelayCommand]
    private void CancelExport()
    {
        _exportCancellation?.Cancel();
    }

    /// <summary>Stops the audio while the user drags the playhead on the ruler.</summary>
    public void BeginScrub()
    {
        _isScrubbing = true;

        if (!IsPlaying)
        {
            return;
        }

        _resumeAfterScrub = true;
        _playbackTimer.Stop();
        _playbackClock.Stop();
        _audio.Stop();
    }

    /// <summary>Restores playback after a scrub when it was running before.</summary>
    public void EndScrub()
    {
        _isScrubbing = false;

        if (!_resumeAfterScrub)
        {
            return;
        }

        _resumeAfterScrub = false;

        if (!IsPlaying)
        {
            return;
        }

        _lastTickTime = TimeSpan.Zero;
        _playbackClock.Restart();
        _audio.Start(Project, CurrentTime);
        _playbackTimer.Start();
    }

    /// <summary>
    /// Re-synchronises the audio mix after an edit (move/trim/delete) made while playing.
    /// </summary>
    public void CommitTimelineEdit()
    {
        if (IsPlaying && !_isScrubbing)
        {
            ResyncPlayback(CurrentTime);
        }
    }

    private void StartPlaybackAt(TimeSpan position)
    {
        _lastTickTime = TimeSpan.Zero;
        _playbackClock.Restart();
        _audio.Start(Project, position);
        IsPlaying = true;
        _playbackTimer.Start();
    }

    private void ResyncPlayback(TimeSpan position)
    {
        _lastTickTime = TimeSpan.Zero;
        _playbackClock.Restart();
        _audio.Start(Project, position);
    }

    private void PausePlayback()
    {
        _playbackTimer.Stop();
        _playbackClock.Stop();
        _audio.Stop();
        IsPlaying = false;
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (!IsPlaying)
        {
            return;
        }

        var elapsed = _playbackClock.Elapsed;
        var delta = elapsed - _lastTickTime;
        _lastTickTime = elapsed;

        if (delta <= TimeSpan.Zero)
        {
            return;
        }

        var duration = Project.Duration;
        var nextTime = CurrentTime + delta;
        if (duration > TimeSpan.Zero && nextTime >= duration)
        {
            _updatingFromPlaybackTick = true;
            try
            {
                CurrentTime = duration;
            }
            finally
            {
                _updatingFromPlaybackTick = false;
            }

            PausePlayback();
            return;
        }

        _updatingFromPlaybackTick = true;
        try
        {
            CurrentTime = nextTime;
        }
        finally
        {
            _updatingFromPlaybackTick = false;
        }
    }

    private bool HasSourceLimits(TimelineClip clip)
    {
        return clip is not TextClip &&
               !string.IsNullOrWhiteSpace(clip.FilePath) &&
               !VideoDecoderService.IsImageFile(clip.FilePath);
    }

    private TimeSpan? GetMaxDuration(TimelineClip clip)
    {
        if (!HasSourceLimits(clip) || string.IsNullOrWhiteSpace(clip.FilePath))
        {
            return null;
        }

        var sourceDuration = _decoder.GetMediaDuration(clip.FilePath);
        if (!sourceDuration.HasValue)
        {
            return null;
        }

        var available = sourceDuration.Value - clip.SourceOffset;
        return available > TimeSpan.Zero ? available : null;
    }

    private void OnTracksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (Track track in e.OldItems)
            {
                UnsubscribeTrack(track);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (Track track in e.NewItems)
            {
                SubscribeTrack(track);
            }
        }

        InvalidateProject();
    }

    private void SubscribeTrack(Track track)
    {
        track.PropertyChanged += OnTrackPropertyChanged;
        track.Clips.CollectionChanged += OnClipsChanged;

        foreach (var clip in track.Clips)
        {
            clip.PropertyChanged += OnClipPropertyChanged;
        }
    }

    private void UnsubscribeTrack(Track track)
    {
        track.PropertyChanged -= OnTrackPropertyChanged;
        track.Clips.CollectionChanged -= OnClipsChanged;

        foreach (var clip in track.Clips)
        {
            clip.PropertyChanged -= OnClipPropertyChanged;
        }
    }

    private void OnTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        InvalidateProject();
    }

    private void OnClipsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (TimelineClip clip in e.OldItems)
            {
                clip.PropertyChanged -= OnClipPropertyChanged;

                // Moving a clip between tracks removes it from the old collection after it
                // has already been added to the new one; keep it selected in that case.
                if (Project.Tracks.Any(track => track.Clips.Contains(clip)))
                {
                    continue;
                }

                SelectedClips.Remove(clip);

                if (ReferenceEquals(SelectedClip, clip))
                {
                    _syncingSelection = true;
                    try
                    {
                        SelectedClip = null;
                    }
                    finally
                    {
                        _syncingSelection = false;
                    }
                }

                if (ReferenceEquals(_transitionLeft, clip) || ReferenceEquals(_transitionRight, clip))
                {
                    ClearTransitionSelection();
                }
            }
        }

        if (e.NewItems is not null)
        {
            foreach (TimelineClip clip in e.NewItems)
            {
                clip.PropertyChanged += OnClipPropertyChanged;
            }
        }

        InvalidateProject();
    }

    private void OnClipPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, SelectedClip))
        {
            RaiseSelectedClipDisplayProperties();
        }

        if (ReferenceEquals(sender, _transitionLeft) || ReferenceEquals(sender, _transitionRight))
        {
            NotifyTransitionStateChanged();
        }

        // Link state or timing changed: refresh the link button and its availability.
        NotifySelectionState();
        InvalidateProject();
    }

    private void RaiseSelectedClipDisplayProperties()
    {
        OnPropertyChanged(nameof(SelectedClipType));
        OnPropertyChanged(nameof(SelectedClipStartDisplay));
        OnPropertyChanged(nameof(SelectedClipDurationDisplay));
        OnPropertyChanged(nameof(SelectedClipEndDisplay));
        OnPropertyChanged(nameof(SelectedClipFadeInDisplay));
        OnPropertyChanged(nameof(SelectedClipFadeOutDisplay));
        OnPropertyChanged(nameof(SelectedOpacityPercent));
        OnPropertyChanged(nameof(SelectedVolumePercent));
        OnPropertyChanged(nameof(SelectedFadeInSeconds));
        OnPropertyChanged(nameof(SelectedFadeOutSeconds));
        OnPropertyChanged(nameof(SelectedClipDurationSeconds));
        OnPropertyChanged(nameof(SelectedFontSize));
        OnPropertyChanged(nameof(HasClipTransform));
        OnPropertyChanged(nameof(SelectedScalePercent));
        OnPropertyChanged(nameof(SelectedScaleXPercent));
        OnPropertyChanged(nameof(SelectedScaleYPercent));
        OnPropertyChanged(nameof(SelectedOffsetXPercent));
        OnPropertyChanged(nameof(SelectedOffsetYPercent));
        OnPropertyChanged(nameof(SelectedGrayscale));
        OnPropertyChanged(nameof(LinkButtonText));
        OnPropertyChanged(nameof(CanToggleLink));
    }

    private void InvalidateProject()
    {
        OnPropertyChanged(nameof(ProjectDurationDisplay));
        InvalidatePreview();
    }

    private void InvalidatePreview()
    {
        // Background services (thumbnails, waveforms) only refresh the timeline repaint:
        // never snapshot the project or touch a DispatcherObject from an off-UI thread.
        if (!_disposed && Environment.CurrentManagedThreadId == _uiThreadId)
        {
            RequestPreviewRender();
        }

        PreviewInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void OnVuMeterTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        LeftPeak = _audio.LeftPeak;
        RightPeak = _audio.RightPeak;
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan minimum, TimeSpan maximum)
    {
        if (value < minimum)
        {
            return minimum;
        }

        return value > maximum ? maximum : value;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b)
    {
        return a < b ? a : b;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b)
    {
        return a > b ? a : b;
    }

    /// <summary>Formats a time as 00:00:00.00 (hours:minutes:seconds.centiseconds).</summary>
    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _exportCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by the export completion path.
        }

        _exportCancellation?.Dispose();
        _exportCancellation = null;

        _playbackTimer.Stop();
        _playbackTimer.Tick -= OnPlaybackTick;

        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTimerTick;

        _vuTimer.Stop();
        _vuTimer.Tick -= OnVuMeterTick;

        Project.Tracks.CollectionChanged -= OnTracksChanged;
        foreach (var track in Project.Tracks)
        {
            UnsubscribeTrack(track);
        }

        _waveforms.WaveformsUpdated -= OnWaveformsUpdated;
        _waveforms.Dispose();
        _thumbnails.ThumbnailsUpdated -= OnThumbnailsUpdated;
        _thumbnails.Dispose();
        _audio.Dispose();

        // Join the preview worker before the shared compositor/decoder are disposed.
        _previewRenderer.Dispose();
        _compositor.Dispose();
        _decoder.Dispose();
    }
}
