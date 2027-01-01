using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SimplyVideoEditor.Models;
using SimplyVideoEditor.Services;
using SimplyVideoEditor.ViewModels;
using Track = SimplyVideoEditor.Models.Track;

namespace SimplyVideoEditor.Controls;

/// <summary>
/// Custom drawn multi-track timeline: ruler, clips, playhead, drag-and-drop and trimming.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(MainViewModel),
        typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.None, OnViewModelChanged));

    public static readonly DependencyProperty PixelsPerSecondProperty = DependencyProperty.Register(
        nameof(PixelsPerSecond),
        typeof(double),
        typeof(TimelineControl),
        new FrameworkPropertyMetadata(45.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Horizontal scroll offset in pixels (0 = timeline starts at the left edge).</summary>
    public static readonly DependencyProperty ScrollOffsetProperty = DependencyProperty.Register(
        nameof(ScrollOffset),
        typeof(double),
        typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double HeaderWidth = 128.0;
    private const double RulerHeight = 28.0;
    private const double TrackHeight = 54.0;
    private const double TrackGap = 4.0;
    private const double TrimHandleWidth = 7.0;
    private const double MinClipWidth = 3.0;
    private const double TransitionJointHitRadius = 25.0;

    // Cross-Dissolve tile dragged from the Transitions tab.
    // Payload: "cross-dissolve".
    public const string TransitionDragFormat = "SimplyVideoEditor.Transition.CrossDissolve";

    /// <summary>Drag-and-drop data format used to drop the "Обычный текст" tile.</summary>
    public const string TextDragFormat = "SimplyVideoEditor.Text";

    /// <summary>Drag-and-drop data format used to drop effect tiles from the Effects tab.</summary>
    public const string EffectDragFormat = "SimplyVideoEditor.Effect";

    private static readonly Brush BackgroundBrush = MakeBrush(0x14, 0x14, 0x14);
    private static readonly Brush RulerBackgroundBrush = MakeBrush(0x20, 0x20, 0x20);
    private static readonly Brush HeaderBackgroundBrush = MakeBrush(0x24, 0x24, 0x24);
    private static readonly Brush TrackBackgroundBrush = MakeBrush(0x19, 0x19, 0x19);
    private static readonly Brush AlternateTrackBackgroundBrush = MakeBrush(0x1C, 0x1C, 0x1C);
    private static readonly Brush PrimaryTextBrush = MakeBrush(0xE6, 0xE6, 0xE6);
    private static readonly Brush MutedTextBrush = MakeBrush(0x8A, 0x8A, 0x8A);
    private static readonly Brush ClipTextBrush = MakeBrush(0xFF, 0xFF, 0xFF);
    private static readonly Brush VideoClipBrush = MakeBrush(0x2F, 0x6F, 0xD0);
    private static readonly Brush AudioClipBrush = MakeBrush(0x2E, 0x8B, 0x57);
    private static readonly Brush TextClipBrush = MakeBrush(0xC4, 0x7A, 0x2C);
    private static readonly Brush ImageClipBrush = MakeBrush(0x1F, 0x8A, 0x8A);
    private static readonly Brush SelectedClipBrush = MakeBrush(0xFF, 0xD2, 0x4D);
    private static readonly Brush TrackAccentBrush = MakeBrush(0x3D, 0x8B, 0xFD);
    private static readonly Brush PlayheadFillBrush = MakeBrush(0xEB, 0x3B, 0x36);
    private static readonly Brush DropHighlightBrush = MakeBrush(0x2A, 0x55, 0x88);
    private static readonly Brush ClipLabelPlateBrush = MakeBrush(0xAA, 0x00, 0x00, 0x00);
    private static readonly Brush WaveformBrush = MakeBrush(0xD8, 0xE6, 0xFF, 0xEE);
    private static readonly Pen WaveformCenterPen =
        MakePen(Color.FromArgb(0x66, 0xE6, 0xFF, 0xEE), 1.0);
    private static readonly Brush FadeInOverlayBrush =
        MakeGradientBrush(Color.FromArgb(140, 0, 0, 0), Colors.Transparent);
    private static readonly Brush FadeOutOverlayBrush =
        MakeGradientBrush(Colors.Transparent, Color.FromArgb(140, 0, 0, 0));
    private static readonly Pen PlayheadPen = MakePen(Color.FromRgb(0xEB, 0x3B, 0x36), 2.0);
    private static readonly Pen SelectedClipPen = MakePen(Color.FromRgb(0xFF, 0xD2, 0x4D), 2.0);
    private static readonly Pen LinkPen = MakePen(Color.FromRgb(0xF0, 0xF0, 0xF0), 1.3);
    private static readonly Pen RemoveTrackPen = MakePen(Color.FromRgb(0xD0, 0x7A, 0x7A), 1.6);
    private static readonly Pen BorderPen = MakePen(Color.FromRgb(0x32, 0x32, 0x32), 1.0);
    private static readonly Pen TickPen = MakePen(Color.FromRgb(0x5A, 0x5A, 0x5A), 1.0);
    private static readonly Pen GridPen = MakePen(Color.FromArgb(24, 255, 255, 255), 1.0);
    private static readonly Brush TransitionZoneBrush = MakeBrush(0x2E, 0x4F, 0xE3, 0xFF);
    private static readonly Brush TransitionZoneSelectedBrush = MakeBrush(0x55, 0x4F, 0xE3, 0xFF);
    private static readonly Brush TransitionBadgeBrush = MakeBrush(0xE8, 0x1F, 0x6F, 0x9E);
    private static readonly Brush TransitionBadgeSelectedBrush = MakeBrush(0xF2, 0x2F, 0x8F, 0xD0);
    private static readonly Pen TransitionBadgePen = MakePen(Color.FromRgb(0xBF, 0xE9, 0xFF), 1.2);
    private static readonly Pen TransitionBadgeSelectedPen = MakePen(Color.FromRgb(0xFF, 0xD2, 0x4D), 2.0);
    private static readonly Brush TransitionDropFillBrush = MakeBrush(0x38, 0x4F, 0xE3, 0xFF);
    private static readonly Pen TransitionDropPen = MakePen(Color.FromRgb(0x4F, 0xE3, 0xFF), 2.5);
    private static readonly Brush TextDropHighlightBrush = MakeBrush(0x3A, 0xC4, 0x7A, 0x2C);
    private static readonly Pen TextDropPen = MakePen(Color.FromRgb(0xFF, 0xB7, 0x4D), 2.0);
    private static readonly Brush ClipDropFillBrush = MakeBrush(0x36, 0xFF, 0xD2, 0x4D);
    private static readonly Pen ClipDropPen = MakePen(Color.FromRgb(0xFF, 0xD2, 0x4D), 2.5);
    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface MonoTypeface = new("Consolas");

    private MainViewModel? _subscribedViewModel;

    /// <summary>Raised when a clip is double-clicked so the host can focus the properties panel.</summary>
    public event EventHandler<TimelineClip>? ClipActivated;

    private DragMode _dragMode;
    private TimelineClip? _dragClip;
    private Track? _dragTrack;
    private TimeSpan _dragPointerStartTime;
    private TimeSpan _dragClipStart;
    private TimeSpan _dragClipEnd;
    private Track? _dropTrack;
    private TimeSpan _dropTime;
    private Track? _transitionDropTrack;
    private TimelineClip? _transitionDropLeft;
    private TimelineClip? _transitionDropRight;
    private TimeSpan _transitionDropJointTime;
    private Track? _clipDropTrack;
    private TimelineClip? _clipDropClip;
    private bool _dropIsTextPreset;

    private enum DragMode
    {
        None,
        Scrub,
        Move,
        TrimStart,
        TrimEnd
    }

    public TimelineControl()
    {
        Focusable = true;
        AllowDrop = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public MainViewModel? ViewModel
    {
        get => (MainViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public double PixelsPerSecond
    {
        get => (double)GetValue(PixelsPerSecondProperty);
        set => SetValue(PixelsPerSecondProperty, value);
    }

    public double ScrollOffset
    {
        get => (double)GetValue(ScrollOffsetProperty);
        set => SetValue(ScrollOffsetProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((TimelineControl)d).AttachViewModel(e.NewValue as MainViewModel);
    }

    private void AttachViewModel(MainViewModel? viewModel)
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PreviewInvalidated -= OnPreviewInvalidated;
        }

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PreviewInvalidated += OnPreviewInvalidated;
        }

        InvalidateVisual();
    }

    private void OnPreviewInvalidated(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(InvalidateVisual));
            return;
        }

        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 800.0 : availableSize.Width;
        int rowCount = GetOrderedTracks().Count;
        double height = RulerHeight + Math.Max(1, rowCount) * (TrackHeight + TrackGap);
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0.0 || height <= 0.0)
        {
            return;
        }

        drawingContext.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, width, height));

        UpdateScrollExtent(width);

        var tracks = GetOrderedTracks();
        DrawRuler(drawingContext, width, tracks.Count);
        DrawTracks(drawingContext, width, tracks);
        DrawClips(drawingContext, tracks);
        DrawTransitionBadges(drawingContext, tracks);
        DrawTransitionDropHighlight(drawingContext, tracks);
        DrawClipDropHighlight(drawingContext, tracks);
        DrawDropHighlight(drawingContext, tracks);
        DrawPlayhead(drawingContext, height);
    }

    /// <summary>
    /// Keeps the horizontal scroll range in sync with the project length and zoom, and
    /// clamps the offset when the content becomes shorter than the viewport.
    /// </summary>
    private void UpdateScrollExtent(double width)
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        double viewport = Math.Max(0.0, width - HeaderWidth);
        double maximum = ComputeMaxScroll(PixelsPerSecond, viewport);

        if (Math.Abs(_subscribedViewModel.TimelineScrollMaximum - maximum) > 0.5)
        {
            _subscribedViewModel.TimelineScrollMaximum = maximum;
        }

        if (ScrollOffset > maximum + 0.5)
        {
            ScrollOffset = maximum;
        }
        else if (ScrollOffset < -0.5)
        {
            ScrollOffset = 0.0;
        }
    }

    private double ComputeMaxScroll(double pixelsPerSecond, double viewport)
    {
        if (_subscribedViewModel is null)
        {
            return 0.0;
        }

        double durationSeconds = Math.Max(0.0, _subscribedViewModel.Project.Duration.TotalSeconds);
        double visibleSeconds = viewport / Math.Max(1.0, pixelsPerSecond);
        double contentSeconds = Math.Max(durationSeconds, visibleSeconds) + 2.0;
        return Math.Max(0.0, contentSeconds * pixelsPerSecond - viewport);
    }

    private List<Track> GetOrderedTracks()
    {
        return _subscribedViewModel?.Project.Tracks
            .OrderByDescending(t => t.LayerIndex)
            .ToList() ?? new List<Track>();
    }

    private void DrawRuler(DrawingContext dc, double width, int trackCount)
    {
        dc.DrawRectangle(RulerBackgroundBrush, null, new Rect(0, 0, width, RulerHeight));
        dc.DrawLine(BorderPen, new Point(0, RulerHeight), new Point(width, RulerHeight));

        var headerText = CreateText("ДОРОЖКИ", 9.5, MutedTextBrush, UiTypeface);
        dc.DrawText(headerText, new Point(12, 8));

        double step = GetRulerStep();
        double pixelsPerSecond = Math.Max(1.0, PixelsPerSecond);
        double startSeconds = ScrollOffset / pixelsPerSecond;
        double firstSeconds = Math.Floor(startSeconds / step) * step;
        double endSeconds = startSeconds + (width - HeaderWidth) / pixelsPerSecond + step * 2.0;

        for (double seconds = firstSeconds; seconds <= endSeconds; seconds += step)
        {
            double x = TimeToX(TimeSpan.FromSeconds(seconds));
            if (x < HeaderWidth - 1.0)
            {
                continue;
            }

            if (x > width + 1.0)
            {
                break;
            }

            dc.DrawLine(TickPen, new Point(x, RulerHeight - 7), new Point(x, RulerHeight));

            var label = CreateText(FormatRulerLabel(seconds, step), 9.5, MutedTextBrush, MonoTypeface);
            dc.DrawText(label, new Point(x + 3, 7));
        }

        double contentHeight = RulerHeight + Math.Max(1, trackCount) * (TrackHeight + TrackGap);
        dc.DrawRectangle(null, BorderPen, new Rect(0, 0, HeaderWidth, Math.Max(contentHeight, ActualHeight)));
    }

    private void DrawTracks(DrawingContext dc, double width, List<Track> tracks)
    {
        double step = GetRulerStep();
        double pixelsPerSecond = Math.Max(1.0, PixelsPerSecond);
        double startSeconds = ScrollOffset / pixelsPerSecond;
        double firstSeconds = Math.Floor(startSeconds / step) * step;
        double endSeconds = startSeconds + (width - HeaderWidth) / pixelsPerSecond + step * 2.0;

        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var row = GetTrackRect(i, width);
            var background = i % 2 == 0 ? TrackBackgroundBrush : AlternateTrackBackgroundBrush;

            dc.DrawRectangle(background, null, row);
            dc.DrawLine(BorderPen, new Point(HeaderWidth, row.Bottom), new Point(width, row.Bottom));

            for (double seconds = firstSeconds; seconds <= endSeconds; seconds += step)
            {
                double x = TimeToX(TimeSpan.FromSeconds(seconds));
                if (x < HeaderWidth)
                {
                    continue;
                }

                if (x > width + 1.0)
                {
                    break;
                }

                dc.DrawLine(GridPen, new Point(x, row.Top), new Point(x, row.Bottom));
            }

            var header = new Rect(0, row.Top, HeaderWidth, row.Height);
            dc.DrawRectangle(HeaderBackgroundBrush, null, header);
            dc.DrawLine(BorderPen, new Point(HeaderWidth, row.Top), new Point(HeaderWidth, row.Bottom));

            var accent = new Rect(5, row.Top + 9, 3, row.Height - 18);
            dc.DrawRoundedRectangle(GetTrackAccentBrush(track), null, accent, 1.5, 1.5);

            var nameText = CreateText(track.Name, 12.0, PrimaryTextBrush, UiTypeface);
            nameText.MaxTextWidth = HeaderWidth - 36;
            nameText.MaxLineCount = 1;
            nameText.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(nameText, new Point(14, row.Top + (row.Height - nameText.Height) / 2.0));

            bool removable = track.Clips.Count == 0 && _subscribedViewModel?.CanRemoveTrack(track) == true;
            if (removable)
            {
                double crossX = HeaderWidth - 14.0;
                double crossY = row.Top + row.Height / 2.0;
                dc.DrawLine(RemoveTrackPen, new Point(crossX - 4, crossY - 4), new Point(crossX + 4, crossY + 4));
                dc.DrawLine(RemoveTrackPen, new Point(crossX + 4, crossY - 4), new Point(crossX - 4, crossY + 4));
            }
            else
            {
                var layerText = CreateText(track.LayerIndex.ToString(CultureInfo.InvariantCulture), 9.0, MutedTextBrush, MonoTypeface);
                dc.DrawText(layerText, new Point(HeaderWidth - 20, row.Top + (row.Height - layerText.Height) / 2.0));
            }
        }
    }

    private void DrawClips(DrawingContext dc, List<Track> tracks)
    {
        var viewModel = _subscribedViewModel;
        var selectedClip = viewModel?.SelectedClip;
        var contentClip = new RectangleGeometry(new Rect(
            HeaderWidth,
            RulerHeight,
            Math.Max(0.0, ActualWidth - HeaderWidth),
            Math.Max(0.0, ActualHeight - RulerHeight)));

        dc.PushClip(contentClip);

        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var row = GetTrackRect(i, ActualWidth);

            foreach (var clip in track.Clips.OrderBy(c => c.StartTime))
            {
                DrawClipBody(dc, row, clip);
            }
        }

        var outlined = viewModel?.SelectedClips is { Count: > 0 } multiSelection
            ? multiSelection.ToList()
            : selectedClip is null
                ? new List<TimelineClip>()
                : new List<TimelineClip> { selectedClip };

        foreach (var outlineClip in outlined.Distinct())
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                if (!tracks[i].Clips.Contains(outlineClip))
                {
                    continue;
                }

                var row = GetTrackRect(i, ActualWidth);
                var rect = GetClipRect(row, outlineClip);
                dc.DrawRoundedRectangle(null, SelectedClipPen, rect, 4.0, 4.0);

                if (ReferenceEquals(outlineClip, selectedClip) && rect.Width > 18.0)
                {
                    var leftHandle = new Rect(rect.Left + 2, rect.Top + 5, 3, Math.Max(1, rect.Height - 10));
                    var rightHandle = new Rect(rect.Right - 5, rect.Top + 5, 3, Math.Max(1, rect.Height - 10));
                    dc.DrawRectangle(SelectedClipBrush, null, leftHandle);
                    dc.DrawRectangle(SelectedClipBrush, null, rightHandle);
                }

                break;
            }
        }

        dc.Pop();
    }

    /// <summary>
    /// Draws a compact "⇄ 1.0s" badge and a tinted overlap zone for every pair of adjacent
    /// visual clips that currently overlap (a Cross-Dissolve transition).
    /// </summary>
    private void DrawTransitionBadges(DrawingContext dc, List<Track> tracks)
    {
        var viewModel = _subscribedViewModel;
        if (viewModel is null)
        {
            return;
        }

        var contentClip = new RectangleGeometry(new Rect(
            HeaderWidth,
            RulerHeight,
            Math.Max(0.0, ActualWidth - HeaderWidth),
            Math.Max(0.0, ActualHeight - RulerHeight)));
        dc.PushClip(contentClip);

        for (int i = 0; i < tracks.Count; i++)
        {
            var row = GetTrackRect(i, ActualWidth);
            var ordered = tracks[i].Clips
                .OrderBy(c => c.StartTime)
                .ThenBy(c => c.Id)
                .ToList();

            for (int j = 0; j + 1 < ordered.Count; j++)
            {
                var left = ordered[j];
                var right = ordered[j + 1];
                if (left is not VideoClip || right is not VideoClip)
                {
                    continue;
                }

                var overlap = left.EndTime - right.StartTime;
                if (overlap.TotalSeconds < 0.02)
                {
                    continue;
                }

                double x1 = TimeToX(right.StartTime);
                double x2 = TimeToX(left.EndTime);
                if (x2 < HeaderWidth || x1 > ActualWidth)
                {
                    continue;
                }

                bool selected = viewModel.IsSelectedTransition(left, right);
                var zoneRect = new Rect(
                    x1,
                    row.Top + 5.5,
                    Math.Max(2.0, x2 - x1),
                    Math.Max(4.4, row.Height - 11.0));
                dc.DrawRectangle(selected ? TransitionZoneSelectedBrush : TransitionZoneBrush, null, zoneRect);

                var badge = GetTransitionBadgeRect(row, left, right);
                dc.DrawRoundedRectangle(
                    selected ? TransitionBadgeSelectedBrush : TransitionBadgeBrush,
                    selected ? TransitionBadgeSelectedPen : TransitionBadgePen,
                    badge,
                    4.0,
                    4.0);

                var text = CreateText(FormatTransitionBadge(overlap), 10.5, ClipTextBrush, UiTypeface);
                dc.DrawText(
                    text,
                    new Point(
                        badge.Left + (badge.Width - text.Width) / 2.0,
                        badge.Top + (badge.Height - text.Height) / 2.0));
            }
        }

        dc.Pop();
    }

    private static string FormatTransitionBadge(TimeSpan overlap)
    {
        double seconds = Math.Max(0.0, overlap.TotalSeconds);
        return $"⇄ {seconds.ToString("0.0", CultureInfo.InvariantCulture)}s";
    }

    private Rect GetTransitionBadgeRect(Rect row, TimelineClip left, TimelineClip right)
    {
        double x1 = TimeToX(right.StartTime);
        double x2 = TimeToX(left.EndTime);
        double centerX = (x1 + x2) / 2.0;

        var sample = CreateText(
            FormatTransitionBadge(left.EndTime - right.StartTime),
            10.5,
            ClipTextBrush,
            UiTypeface);
        double width = Math.Max(48.0, sample.Width + 14.0);
        double height = 18.0;
        double minimumLeft = HeaderWidth + 2.0;
        double maximumLeft = Math.Max(minimumLeft, ActualWidth - width - 2.0);
        double badgeLeft = Math.Clamp(centerX - width / 2.0, minimumLeft, maximumLeft);
        return new Rect(badgeLeft, row.Top + (row.Height - height) / 2.0, width, height);
    }

    private void DrawTransitionDropHighlight(DrawingContext dc, List<Track> tracks)
    {
        if (_transitionDropTrack is null ||
            _transitionDropLeft is null ||
            _transitionDropRight is null)
        {
            return;
        }

        int index = tracks.IndexOf(_transitionDropTrack);
        if (index < 0)
        {
            return;
        }

        double x = TimeToX(_transitionDropJointTime);
        if (x < HeaderWidth || x > ActualWidth)
        {
            return;
        }

        var row = GetTrackRect(index, ActualWidth);
        double fillLeft = Math.Max(HeaderWidth, x - 30.0);
        double fillRight = Math.Min(ActualWidth, x + 30.0);
        if (fillRight > fillLeft)
        {
            dc.DrawRectangle(
                TransitionDropFillBrush,
                null,
                new Rect(fillLeft, row.Top, fillRight - fillLeft, row.Height));
        }

        var frame = new Rect(x - 12.0, row.Top + 2.0, 24.0, Math.Max(4.0, row.Height - 4.0));
        dc.DrawRoundedRectangle(null, TransitionDropPen, frame, 3.0, 3.0);
        dc.DrawLine(TransitionDropPen, new Point(x, row.Top - 2.0), new Point(x, row.Bottom + 2.0));
    }

    private bool HitTestTransitionBadge(Point point, out TimelineClip? left, out TimelineClip? right)
    {
        left = null;
        right = null;

        if (_subscribedViewModel is null || point.X < HeaderWidth || point.Y < RulerHeight)
        {
            return false;
        }

        var tracks = GetOrderedTracks();
        for (int i = 0; i < tracks.Count; i++)
        {
            var row = GetTrackRect(i, ActualWidth);
            if (point.Y < row.Top || point.Y > row.Bottom)
            {
                continue;
            }

            var ordered = tracks[i].Clips
                .OrderBy(c => c.StartTime)
                .ThenBy(c => c.Id)
                .ToList();

            for (int j = 0; j + 1 < ordered.Count; j++)
            {
                var candidateLeft = ordered[j];
                var candidateRight = ordered[j + 1];
                if (candidateLeft is not VideoClip || candidateRight is not VideoClip)
                {
                    continue;
                }

                if ((candidateLeft.EndTime - candidateRight.StartTime).TotalSeconds < 0.02)
                {
                    continue;
                }

                if (GetTransitionBadgeRect(row, candidateLeft, candidateRight).Contains(point))
                {
                    left = candidateLeft;
                    right = candidateRight;
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// Finds the nearest joint between two adjacent video/image clips on the track under
    /// the pointer when the pointer is within <see cref="TransitionJointHitRadius"/> pixels
    /// of that joint. Used while dragging a transition from the Transitions tab.
    /// </summary>
    private bool FindNearestVisualJoint(
        Point point,
        out Track? track,
        out TimelineClip? left,
        out TimelineClip? right,
        out TimeSpan jointTime)
    {
        track = null;
        left = null;
        right = null;
        jointTime = TimeSpan.Zero;

        var hoveredTrack = HitTestTrack(point, out _);
        if (hoveredTrack is null)
        {
            return false;
        }

        var ordered = hoveredTrack.Clips
            .OrderBy(c => c.StartTime)
            .ThenBy(c => c.Id)
            .ToList();
        double bestDistance = double.MaxValue;

        for (int i = 0; i + 1 < ordered.Count; i++)
        {
            var candidateLeft = ordered[i];
            var candidateRight = ordered[i + 1];
            if (candidateLeft is not VideoClip || candidateRight is not VideoClip)
            {
                continue;
            }

            var overlap = candidateLeft.EndTime - candidateRight.StartTime;
            double jointX;
            TimeSpan candidateTime;

            if (overlap > TimeSpan.Zero)
            {
                candidateTime = candidateRight.StartTime + TimeSpan.FromTicks(overlap.Ticks / 2);
                jointX = (TimeToX(candidateRight.StartTime) + TimeToX(candidateLeft.EndTime)) / 2.0;
            }
            else
            {
                double leftEndX = TimeToX(candidateLeft.EndTime);
                double rightStartX = TimeToX(candidateRight.StartTime);
                if (Math.Abs(point.X - leftEndX) <= Math.Abs(point.X - rightStartX))
                {
                    jointX = leftEndX;
                    candidateTime = candidateLeft.EndTime;
                }
                else
                {
                    jointX = rightStartX;
                    candidateTime = candidateRight.StartTime;
                }
            }

            double distance = Math.Abs(point.X - jointX);
            if (distance <= TransitionJointHitRadius && distance < bestDistance)
            {
                bestDistance = distance;
                track = hoveredTrack;
                left = candidateLeft;
                right = candidateRight;
                jointTime = candidateTime;
            }
        }

        return track is not null;
    }

    private void ClearTransitionDropState()
    {
        _transitionDropTrack = null;
        _transitionDropLeft = null;
        _transitionDropRight = null;
        _transitionDropJointTime = TimeSpan.Zero;
    }

    private void ClearClipDropState()
    {
        _clipDropTrack = null;
        _clipDropClip = null;
    }

    /// <summary>
    /// Finds the clip under the pointer together with its track. Used when a fade or an
    /// effect tile is dragged over the timeline.
    /// </summary>
    private bool FindClipUnderPoint(Point point, out Track? track, out TimelineClip? clip)
    {
        track = null;
        clip = null;

        var hoveredTrack = HitTestTrack(point, out int rowIndex);
        if (hoveredTrack is null)
        {
            return false;
        }

        var row = GetTrackRect(rowIndex, ActualWidth);
        var hit = HitTestClip(hoveredTrack, row, point);
        if (hit is null)
        {
            return false;
        }

        track = hoveredTrack;
        clip = hit;
        return true;
    }

    private void DrawClipBody(DrawingContext dc, Rect row, TimelineClip clip)
    {
        var rect = GetClipRect(row, clip);
        if (rect.Right < HeaderWidth || rect.Left > ActualWidth)
        {
            return;
        }

        dc.DrawRoundedRectangle(GetClipBrush(clip), null, rect, 4.0, 4.0);

        if (clip is VideoClip video && !string.IsNullOrWhiteSpace(video.FilePath))
        {
            DrawThumbnails(dc, rect, clip);
        }

        if (clip is AudioClip audioClip)
        {
            DrawWaveform(dc, rect, audioClip);
        }

        double fadeInWidth = Math.Min(rect.Width, clip.FadeInDuration.TotalSeconds * PixelsPerSecond);
        if (fadeInWidth > 0.5)
        {
            dc.DrawRectangle(FadeInOverlayBrush, null, new Rect(rect.Left, rect.Top, fadeInWidth, rect.Height));
        }

        double fadeOutWidth = Math.Min(rect.Width, clip.FadeOutDuration.TotalSeconds * PixelsPerSecond);
        if (fadeOutWidth > 0.5)
        {
            dc.DrawRectangle(FadeOutOverlayBrush, null, new Rect(rect.Right - fadeOutWidth, rect.Top, fadeOutWidth, rect.Height));
        }

        var label = clip is TextClip textClip ? textClip.Text : clip.Name;
        label = (label ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (label.Length == 0)
        {
            label = "(без названия)";
        }

        double labelLeft = rect.Left + 6.0;
        dc.PushClip(new RectangleGeometry(rect));
        double plateHeight = Math.Min(rect.Height, Math.Max(11.0 * 1.2 + 4.0, 18.0));
        dc.DrawRectangle(ClipLabelPlateBrush, null, new Rect(rect.Left, rect.Top, rect.Width, plateHeight));

        if (clip.IsLinked)
        {
            DrawLinkIcon(dc, rect.Left + 7.0, rect.Top + plateHeight / 2.0);
            labelLeft += 16.0;
        }

        var labelText = CreateText(label, 11.0, ClipTextBrush, UiTypeface);
        labelText.MaxTextWidth = Math.Max(0.0, rect.Right - labelLeft - 4.0);
        labelText.MaxLineCount = 1;
        labelText.Trimming = TextTrimming.CharacterEllipsis;

        dc.DrawText(labelText, new Point(labelLeft, rect.Top + (plateHeight - labelText.Height) / 2.0));
        dc.Pop();
    }

    /// <summary>Draws two interlocking rounded links so the user can see a linked clip.</summary>
    private static void DrawLinkIcon(DrawingContext dc, double left, double centerY)
    {
        dc.DrawRoundedRectangle(null, LinkPen, new Rect(left, centerY - 1.5, 7.0, 5.0), 2.5, 2.5);
        dc.DrawRoundedRectangle(null, LinkPen, new Rect(left + 4.0, centerY - 3.5, 7.0, 5.0), 2.5, 2.5);
    }

    /// <summary>
    /// Draws the cached thumbnail strip inside a clip. Extraction runs in the background;
    /// until the first strip is ready the clip keeps its plain colour.
    /// </summary>
    private void DrawThumbnails(DrawingContext dc, Rect rect, TimelineClip clip)
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        var frames = _subscribedViewModel.Thumbnails.GetThumbnails(clip, PixelsPerSecond);
        if (frames is null || frames.Count == 0)
        {
            return;
        }

        var clipGeometry = new RectangleGeometry(rect, 4.0, 4.0);
        clipGeometry.Freeze();
        dc.PushClip(clipGeometry);

        double clipSeconds = Math.Max(0.0, clip.Duration.TotalSeconds);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            double localStart = Math.Max(0.0, frame.LocalTime.TotalSeconds);
            double localEnd = i + 1 < frames.Count
                ? Math.Max(localStart, frames[i + 1].LocalTime.TotalSeconds)
                : clipSeconds;

            if (localStart > clipSeconds)
            {
                break;
            }

            double x = rect.Left + localStart * PixelsPerSecond;
            double width = Math.Max(1.0, (Math.Min(localEnd, clipSeconds) - localStart) * PixelsPerSecond);
            var destination = new Rect(x, rect.Top, width, rect.Height);

            if (destination.Right <= rect.Left || destination.Left >= rect.Right)
            {
                continue;
            }

            dc.DrawImage(frame.Image, destination);
        }

        dc.Pop();
    }

    /// <summary>
    /// Draws a mirrored waveform inside an audio clip, mapped through the clip's
    /// SourceOffset, trimmed duration, volume and fade-in/fade-out envelope.
    /// Peaks are cached asynchronously; until ready the clip keeps its plain colour.
    /// </summary>
    private void DrawWaveform(DrawingContext dc, Rect rect, AudioClip clip)
    {
        if (_subscribedViewModel is null || rect.Width <= 0.0 || rect.Height <= 0.0)
        {
            return;
        }

        var peaks = _subscribedViewModel.Waveforms.GetPeaks(clip.FilePath);
        if (peaks is null || peaks.Length == 0)
        {
            return;
        }

        double clipStartX = Math.Max(rect.Left, HeaderWidth);
        double clipEndX = Math.Min(rect.Right, ActualWidth);
        if (clipEndX - clipStartX < 1.0)
        {
            return;
        }

        double durationSeconds = Math.Max(0.0001, clip.Duration.TotalSeconds);
        double sourceOffsetSeconds = clip.SourceOffset.TotalSeconds;
        double fadeInSeconds = Math.Max(0.0, clip.FadeInDuration.TotalSeconds);
        double fadeOutSeconds = Math.Max(0.0, clip.FadeOutDuration.TotalSeconds);
        double volume = Math.Clamp(clip.Volume, 0.0, 1.0);
        double peaksPerSecond = AudioWaveformService.PeaksPerSecond;

        double startX = Math.Floor(clipStartX);
        double endX = Math.Ceiling(clipEndX);
        int columnCount = (int)Math.Max(0.0, endX - startX);
        if (columnCount <= 0)
        {
            return;
        }

        double centerY = rect.Top + rect.Height / 2.0;
        double maxHalfHeight = Math.Max(1.0, rect.Height / 2.0 - 3.0);
        var halves = new double[columnCount];

        for (int i = 0; i < columnCount; i++)
        {
            double localLeft = startX + i - rect.Left;
            double tStart = Math.Clamp(localLeft / rect.Width, 0.0, 1.0);
            double tEnd = Math.Clamp((localLeft + 1.0) / rect.Width, 0.0, 1.0);
            double sourceStart = sourceOffsetSeconds + tStart * durationSeconds;
            double sourceEnd = sourceOffsetSeconds + tEnd * durationSeconds;

            int firstPeak = (int)Math.Floor(sourceStart * peaksPerSecond);
            int lastPeak = (int)Math.Floor(sourceEnd * peaksPerSecond);
            if (lastPeak < firstPeak)
            {
                lastPeak = firstPeak;
            }

            if (firstPeak < 0)
            {
                firstPeak = 0;
            }

            if (lastPeak >= peaks.Length)
            {
                lastPeak = peaks.Length - 1;
            }

            float peak = 0f;
            if (firstPeak <= lastPeak && firstPeak < peaks.Length)
            {
                for (int p = firstPeak; p <= lastPeak; p++)
                {
                    float value = peaks[p];
                    if (value > peak)
                    {
                        peak = value;
                    }
                }
            }

            double localMid = Math.Clamp((tStart + tEnd) * 0.5, 0.0, 1.0) * durationSeconds;
            double gain = volume;
            if (fadeInSeconds > 0.0 && localMid < fadeInSeconds)
            {
                gain *= Math.Clamp(localMid / fadeInSeconds, 0.0, 1.0);
            }

            double timeToEnd = durationSeconds - localMid;
            if (fadeOutSeconds > 0.0 && timeToEnd < fadeOutSeconds)
            {
                gain *= Math.Clamp(timeToEnd / fadeOutSeconds, 0.0, 1.0);
            }

            halves[i] = Math.Clamp(peak * gain, 0.0, 1.0) * maxHalfHeight;
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(startX, centerY - halves[0]), true, true);
            for (int i = 1; i < columnCount; i++)
            {
                context.LineTo(new Point(startX + i, centerY - halves[i]), true, false);
            }

            for (int i = columnCount - 1; i >= 0; i--)
            {
                context.LineTo(new Point(startX + i, centerY + halves[i]), true, false);
            }
        }

        geometry.Freeze();

        var clipGeometry = new RectangleGeometry(rect, 4.0, 4.0);
        clipGeometry.Freeze();
        dc.PushClip(clipGeometry);
        dc.DrawLine(WaveformCenterPen, new Point(rect.Left, centerY), new Point(rect.Right, centerY));
        dc.DrawGeometry(WaveformBrush, null, geometry);
        dc.Pop();
    }

    private void DrawClipDropHighlight(DrawingContext dc, List<Track> tracks)
    {
        if (_clipDropTrack is null || _clipDropClip is null)
        {
            return;
        }

        int index = tracks.IndexOf(_clipDropTrack);
        if (index < 0)
        {
            return;
        }

        var row = GetTrackRect(index, ActualWidth);
        var rect = GetClipRect(row, _clipDropClip);
        rect.Inflate(2.0, 2.0);
        dc.DrawRoundedRectangle(ClipDropFillBrush, ClipDropPen, rect, 4.0, 4.0);
    }

    private void DrawDropHighlight(DrawingContext dc, List<Track> tracks)
    {
        if (_dropTrack is null)
        {
            return;
        }

        int index = tracks.IndexOf(_dropTrack);
        if (index < 0)
        {
            return;
        }

        var row = GetTrackRect(index, ActualWidth);
        dc.DrawRectangle(_dropIsTextPreset ? TextDropHighlightBrush : DropHighlightBrush, null, row);

        double x = TimeToX(_dropTime);
        if (x >= HeaderWidth && x <= ActualWidth)
        {
            dc.DrawLine(_dropIsTextPreset ? TextDropPen : SelectedClipPen,
                new Point(x, row.Top), new Point(x, row.Bottom));
        }
    }

    private void DrawPlayhead(DrawingContext dc, double height)
    {
        var time = _subscribedViewModel?.CurrentTime ?? TimeSpan.Zero;
        double x = TimeToX(time);
        if (x < HeaderWidth || x > ActualWidth + 1.0)
        {
            return;
        }

        dc.DrawLine(PlayheadPen, new Point(x, 0), new Point(x, height));

        var head = new StreamGeometry();
        using (var context = head.Open())
        {
            context.BeginFigure(new Point(x - 6, 0), true, true);
            context.LineTo(new Point(x + 6, 0), true, false);
            context.LineTo(new Point(x, 10), true, false);
        }

        head.Freeze();
        dc.DrawGeometry(PlayheadFillBrush, null, head);
    }

    private Rect GetTrackRect(int index, double width)
    {
        double top = RulerHeight + index * (TrackHeight + TrackGap);
        return new Rect(HeaderWidth, top, Math.Max(0.0, width - HeaderWidth), TrackHeight);
    }

    private Rect GetClipRect(Rect row, TimelineClip clip)
    {
        double left = TimeToX(clip.StartTime);
        double width = Math.Max(MinClipWidth, clip.Duration.TotalSeconds * PixelsPerSecond);
        return new Rect(left, row.Top + 5, width, Math.Max(4.0, row.Height - 10));
    }

    private double TimeToX(TimeSpan time)
    {
        return HeaderWidth + Math.Max(0.0, time.TotalSeconds) * PixelsPerSecond - ScrollOffset;
    }

    private TimeSpan XToTime(double x)
    {
        double seconds = Math.Max(0.0, x - HeaderWidth + ScrollOffset) / Math.Max(1.0, PixelsPerSecond);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Picks a "nice" ruler interval so labels stay roughly 64 px apart at any zoom.
    /// </summary>
    private double GetRulerStep()
    {
        double[] steps =
        {
            0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200
        };

        const double minimumSpacing = 64.0;
        foreach (var step in steps)
        {
            if (step * Math.Max(1.0, PixelsPerSecond) >= minimumSpacing)
            {
                return step;
            }
        }

        return steps[^1];
    }

    private static string FormatRulerLabel(double totalSeconds, double step)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0.0, totalSeconds));

        if (step < 1.0)
        {
            return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds / 100}";
        }

        return time.TotalHours >= 1.0
            ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private static Brush GetClipBrush(TimelineClip clip)
    {
        return clip switch
        {
            TextClip => TextClipBrush,
            AudioClip => AudioClipBrush,
            VideoClip video when !string.IsNullOrWhiteSpace(video.FilePath) && VideoDecoderService.IsImageFile(video.FilePath)
                => ImageClipBrush,
            _ => VideoClipBrush
        };
    }

    private static Brush GetTrackAccentBrush(Track track)
    {
        return track.Kind switch
        {
            TrackKind.Audio => AudioClipBrush,
            TrackKind.Image => ImageClipBrush,
            TrackKind.Text => TextClipBrush,
            _ => TrackAccentBrush
        };
    }

    private FormattedText CreateText(string text, double size, Brush brush, Typeface typeface)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private Track? HitTestTrack(Point point, out int rowIndex)
    {
        rowIndex = -1;
        var tracks = GetOrderedTracks();

        for (int i = 0; i < tracks.Count; i++)
        {
            var row = GetTrackRect(i, ActualWidth);
            if (row.Contains(point))
            {
                rowIndex = i;
                return tracks[i];
            }
        }

        return null;
    }

    /// <summary>Hit test for the fixed track-header column on the left.</summary>
    private Track? HitTestTrackHeader(Point point, out int rowIndex)
    {
        rowIndex = -1;

        if (point.X < 0.0 || point.X > HeaderWidth)
        {
            return null;
        }

        var tracks = GetOrderedTracks();
        for (int i = 0; i < tracks.Count; i++)
        {
            double top = RulerHeight + i * (TrackHeight + TrackGap);
            if (point.Y >= top && point.Y <= top + TrackHeight)
            {
                rowIndex = i;
                return tracks[i];
            }
        }

        return null;
    }

    private TimelineClip? HitTestClip(Track track, Rect row, Point point)
    {
        TimelineClip? result = null;

        foreach (var clip in track.Clips.OrderBy(c => c.StartTime))
        {
            var rect = GetClipRect(row, clip);
            if (point.X >= rect.Left - 1.0 && point.X <= rect.Right + 1.0 &&
                point.Y >= rect.Top - 1.0 && point.Y <= rect.Bottom + 1.0)
            {
                result = clip;
            }
        }

        return result;
    }

    /// <summary>
    /// Starts a playhead scrub at the given position. Used by the ruler and by clicks
    /// on empty track space (click-to-seek); dragging continues in OnMouseMove.
    /// </summary>
    private void BeginScrubAt(Point point)
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        _dragMode = DragMode.Scrub;
        _subscribedViewModel.BeginScrub();
        _subscribedViewModel.CurrentTime = XToTime(point.X);
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (_subscribedViewModel is null)
        {
            return;
        }

        Focus();
        var point = e.GetPosition(this);

        if (point.X >= HeaderWidth && point.Y < RulerHeight)
        {
            BeginScrubAt(point);
            e.Handled = true;
            return;
        }

        if (point.X < HeaderWidth)
        {
            if (point.Y >= RulerHeight)
            {
                var headerTrack = HitTestTrackHeader(point, out int headerRow);
                if (headerTrack is not null && headerRow >= 0)
                {
                    var headerRect = GetTrackRect(headerRow, ActualWidth);
                    double crossX = HeaderWidth - 14.0;
                    double crossY = headerRect.Top + headerRect.Height / 2.0;

                    if (Math.Abs(point.X - crossX) <= 10.0 &&
                        Math.Abs(point.Y - crossY) <= 10.0 &&
                        _subscribedViewModel.CanRemoveTrack(headerTrack))
                    {
                        _subscribedViewModel.RemoveEmptyTrack(headerTrack);
                        InvalidateVisual();
                        e.Handled = true;
                    }
                }
            }

            return;
        }

        if (HitTestTransitionBadge(point, out var badgeLeft, out var badgeRight) &&
            badgeLeft is not null && badgeRight is not null)
        {
            _subscribedViewModel.SelectTransition(badgeLeft, badgeRight);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var track = HitTestTrack(point, out int rowIndex);
        if (track is null)
        {
            _subscribedViewModel.SelectClip(null);

            // Empty space below/around the tracks is still a valid playhead position.
            BeginScrubAt(point);
            e.Handled = true;
            return;
        }

        var row = GetTrackRect(rowIndex, ActualWidth);
        var clip = HitTestClip(track, row, point);

        if (clip is null)
        {
            // Click-to-seek: an empty spot on any track moves the playhead and starts
            // scrubbing, so dragging continues to seek until the button is released.
            _subscribedViewModel.SelectClip(null);
            BeginScrubAt(point);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        bool additiveSelection = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        _subscribedViewModel.SelectClip(clip, additiveSelection);

        if (additiveSelection)
        {
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2)
        {
            ClipActivated?.Invoke(this, clip);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        _dragClip = clip;
        _dragTrack = track;
        _dragPointerStartTime = XToTime(point.X);
        _dragClipStart = clip.StartTime;
        _dragClipEnd = clip.EndTime;

        var clipRect = GetClipRect(row, clip);
        if (point.X <= clipRect.Left + TrimHandleWidth)
        {
            _dragMode = DragMode.TrimStart;
        }
        else if (point.X >= clipRect.Right - TrimHandleWidth)
        {
            _dragMode = DragMode.TrimEnd;
        }
        else
        {
            _dragMode = DragMode.Move;
        }

        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        var point = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            UpdateCursor(point);
            return;
        }

        if (_subscribedViewModel is null)
        {
            return;
        }

        var pointerTime = XToTime(point.X);
        var delta = pointerTime - _dragPointerStartTime;
        bool independentEditing = IsAltPressed();

        switch (_dragMode)
        {
            case DragMode.Scrub:
                _subscribedViewModel.CurrentTime = pointerTime;
                break;

            case DragMode.Move when _dragClip is not null && _dragTrack is not null:
                // Vertical movement switches the clip to a compatible track under the
                // pointer; leaving the track rows keeps the current lane.
                var targetTrack = HitTestTrack(point, out _) ?? _dragTrack;
                if (!MainViewModel.CanMoveClipToTrack(_dragClip, targetTrack))
                {
                    targetTrack = _dragTrack;
                }

                _subscribedViewModel.MoveClip(
                    _dragClip,
                    _dragTrack,
                    targetTrack,
                    _dragClipStart + delta,
                    independentEditing);
                _dragTrack = targetTrack;
                break;

            case DragMode.TrimStart when _dragClip is not null && _dragTrack is not null:
                _subscribedViewModel.TrimClipStart(_dragClip, _dragTrack, _dragClipStart + delta, independentEditing);
                break;

            case DragMode.TrimEnd when _dragClip is not null && _dragTrack is not null:
                _subscribedViewModel.TrimClipEnd(_dragClip, _dragTrack, _dragClipEnd + delta, independentEditing);
                break;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Ctrl + wheel zooms the timeline around the mouse position; Shift + wheel scrolls
    /// horizontally. A plain wheel is left to the surrounding ScrollViewer (vertical).
    /// </summary>
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);

        if (_subscribedViewModel is null || e.Delta == 0)
        {
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var point = e.GetPosition(this);

        if (ctrl)
        {
            double factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
            ZoomTimelineAt(point.X, factor);
            e.Handled = true;
        }
        else if (shift)
        {
            ScrollBy(-Math.Sign(e.Delta) * 140.0);
            e.Handled = true;
        }
    }

    private void ZoomTimelineAt(double mouseX, double factor)
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        double oldPixelsPerSecond = Math.Max(1.0, PixelsPerSecond);
        double newPixelsPerSecond = Math.Clamp(
            oldPixelsPerSecond * factor,
            MainViewModel.MinPixelsPerSecond,
            MainViewModel.MaxPixelsPerSecond);

        if (Math.Abs(newPixelsPerSecond - oldPixelsPerSecond) < 0.001)
        {
            return;
        }

        double contentX = Math.Max(0.0, mouseX - HeaderWidth);
        double timeUnderMouse = (contentX + ScrollOffset) / oldPixelsPerSecond;

        PixelsPerSecond = newPixelsPerSecond;

        double maximum = ComputeMaxScroll(newPixelsPerSecond, Math.Max(0.0, ActualWidth - HeaderWidth));
        _subscribedViewModel.TimelineScrollMaximum = maximum;

        double newOffset = timeUnderMouse * newPixelsPerSecond - contentX;
        ScrollOffset = Math.Clamp(newOffset, 0.0, maximum);
        InvalidateVisual();
    }

    private void ScrollBy(double delta)
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        double maximum = Math.Max(0.0, _subscribedViewModel.TimelineScrollMaximum);
        ScrollOffset = Math.Clamp(ScrollOffset + delta, 0.0, maximum);
    }

    /// <summary>
    /// Right-click selects the clip under the pointer (or the track header) and opens
    /// the timeline context menu with link, split and delete actions.
    /// </summary>
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);

        if (_subscribedViewModel is null)
        {
            return;
        }

        Focus();
        var point = e.GetPosition(this);

        if (point.Y < RulerHeight)
        {
            return;
        }

        if (point.X < HeaderWidth)
        {
            var headerTrack = HitTestTrackHeader(point, out _);
            if (headerTrack is not null)
            {
                ShowTrackContextMenu(headerTrack);
                e.Handled = true;
            }

            return;
        }

        var track = HitTestTrack(point, out int rowIndex);
        if (track is null)
        {
            return;
        }

        var row = GetTrackRect(rowIndex, ActualWidth);
        var clip = HitTestClip(track, row, point);
        if (clip is null)
        {
            return;
        }

        if (!_subscribedViewModel.SelectedClips.Contains(clip))
        {
            _subscribedViewModel.SelectClip(clip);
        }

        ShowClipContextMenu(clip);
        e.Handled = true;
    }

    private void ShowClipContextMenu(TimelineClip clip)
    {
        if (_subscribedViewModel is not { } viewModel)
        {
            return;
        }

        var menu = CreateContextMenu();

        bool linked = clip.IsLinked || viewModel.SelectedClips.Any(c => c.IsLinked);
        var linkItem = new MenuItem
        {
            Header = linked ? "Разъединить (Ctrl+L)" : "Связать (Ctrl+L)",
            IsEnabled = viewModel.CanToggleLink
        };
        linkItem.Click += (_, _) => viewModel.ToggleLinkCommand.Execute(null);

        var splitItem = new MenuItem { Header = "Разрезать по курсору (B)" };
        splitItem.Click += (_, _) => viewModel.SplitAtPlayhead();

        var deleteItem = new MenuItem { Header = "Удалить клип" };
        deleteItem.Click += (_, _) =>
        {
            viewModel.SelectClip(clip);
            viewModel.DeleteSelectedClipWithMode(false);
        };

        menu.Items.Add(linkItem);
        menu.Items.Add(splitItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(deleteItem);
        menu.IsOpen = true;
    }

    private void ShowTrackContextMenu(Track track)
    {
        if (_subscribedViewModel is not { } viewModel)
        {
            return;
        }

        var menu = CreateContextMenu();
        var removeItem = new MenuItem
        {
            Header = "Удалить пустую дорожку",
            IsEnabled = viewModel.CanRemoveTrack(track)
        };
        removeItem.Click += (_, _) => viewModel.RemoveEmptyTrack(track);

        menu.Items.Add(removeItem);
        menu.IsOpen = true;
    }

    private ContextMenu CreateContextMenu()
    {
        return new ContextMenu
        {
            PlacementTarget = this,
            Placement = PlacementMode.MousePoint,
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x1B)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)),
            BorderThickness = new Thickness(1)
        };
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_dragMode == DragMode.None)
        {
            return;
        }

        var finishedMode = _dragMode;
        ResetDrag();

        if (finishedMode == DragMode.Scrub)
        {
            _subscribedViewModel?.EndScrub();
        }
        else
        {
            _subscribedViewModel?.CommitTimelineEdit();
        }

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);

        var finishedMode = _dragMode;
        ResetDrag();

        if (finishedMode == DragMode.Scrub)
        {
            _subscribedViewModel?.EndScrub();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key != Key.Delete || _subscribedViewModel is null)
        {
            return;
        }

        if (_subscribedViewModel.HasSelectedTransition)
        {
            _subscribedViewModel.DeleteSelectedTransition();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_subscribedViewModel.SelectedClip is null)
        {
            return;
        }

        _subscribedViewModel.DeleteSelectedClipWithMode(IsAltPressed());
        InvalidateVisual();
        e.Handled = true;
    }

    private static bool IsAltPressed()
    {
        return (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
    }

    private void ResetDrag()
    {
        _dragMode = DragMode.None;
        _dragClip = null;
        _dragTrack = null;
        _dragPointerStartTime = TimeSpan.Zero;
        _dragClipStart = TimeSpan.Zero;
        _dragClipEnd = TimeSpan.Zero;

        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();
    }

    private void UpdateCursor(Point point)
    {
        if (_subscribedViewModel is null || point.X < HeaderWidth)
        {
            Cursor = Cursors.Arrow;
            return;
        }

        if (point.Y < RulerHeight)
        {
            Cursor = Cursors.Hand;
            return;
        }

        if (HitTestTransitionBadge(point, out _, out _))
        {
            Cursor = Cursors.Hand;
            return;
        }

        var track = HitTestTrack(point, out int rowIndex);
        if (track is null)
        {
            Cursor = Cursors.IBeam;
            return;
        }

        var row = GetTrackRect(rowIndex, ActualWidth);
        var clip = HitTestClip(track, row, point);
        if (clip is null)
        {
            // Empty track space seeks on click, so show the scrubbing caret.
            Cursor = Cursors.IBeam;
            return;
        }

        var rect = GetClipRect(row, clip);
        Cursor = point.X <= rect.Left + TrimHandleWidth || point.X >= rect.Right - TrimHandleWidth
            ? Cursors.SizeWE
            : Cursors.Hand;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);

        if (_subscribedViewModel is null)
        {
            ClearDropState();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        var point = e.GetPosition(this);

        if (e.Data.GetDataPresent(TransitionDragFormat))
        {
            _dropTrack = null;
            _dropIsTextPreset = false;
            ClearClipDropState();

            if (FindNearestVisualJoint(point, out var jointTrack, out var jointLeft, out var jointRight, out var jointTime) &&
                jointTrack is not null && jointLeft is not null && jointRight is not null)
            {
                _transitionDropTrack = jointTrack;
                _transitionDropLeft = jointLeft;
                _transitionDropRight = jointRight;
                _transitionDropJointTime = jointTime;
                e.Effects = DragDropEffects.Copy;
            }
            else
            {
                ClearTransitionDropState();
                e.Effects = DragDropEffects.None;
            }

            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (e.Data.GetDataPresent(TextDragFormat))
        {
            ClearTransitionDropState();
            ClearClipDropState();
            var textTrack = _subscribedViewModel.GetTextTrack();
            _dropTrack = textTrack;
            _dropTime = XToTime(point.X);
            _dropIsTextPreset = true;
            e.Effects = textTrack is null ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (e.Data.GetDataPresent(EffectDragFormat))
        {
            _dropTrack = null;
            _dropIsTextPreset = false;
            ClearTransitionDropState();
            ClearClipDropState();

            if (FindClipUnderPoint(point, out var targetTrack, out var targetClip) &&
                targetTrack is not null && targetClip is VideoClip)
            {
                _clipDropTrack = targetTrack;
                _clipDropClip = targetClip;
                e.Effects = DragDropEffects.Copy;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }

            e.Handled = true;
            InvalidateVisual();
            return;
        }

        ClearTransitionDropState();
        ClearClipDropState();
        _dropIsTextPreset = false;

        string[]? files = GetDroppedFiles(e.Data);
        if (files is null)
        {
            _dropTrack = null;
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        var hoveredTrack = HitTestTrack(point, out _);
        var track = _subscribedViewModel.ResolveDropTrack(files[0], hoveredTrack);

        _dropTrack = track;
        _dropTime = XToTime(point.X);
        e.Effects = track is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        ClearDropState();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);

        if (_subscribedViewModel is null)
        {
            ClearDropState();
            return;
        }

        var point = e.GetPosition(this);

        if (e.Data.GetDataPresent(TextDragFormat))
        {
            var created = _subscribedViewModel.AddTextAt(XToTime(point.X));
            ClearDropState();
            InvalidateVisual();
            e.Handled = true;

            _subscribedViewModel.StatusMessage = created is not null
                ? "Текст добавлен на дорожку в позицию курсора"
                : "Нет текстовой дорожки для добавления текста";
            return;
        }

        if (e.Data.GetDataPresent(EffectDragFormat))
        {
            string effect = e.Data.GetData(EffectDragFormat) as string ?? "grayscale";
            bool applied = false;
            if (FindClipUnderPoint(point, out _, out var effectClip) && effectClip is not null &&
                string.Equals(effect, "grayscale", StringComparison.OrdinalIgnoreCase))
            {
                applied = _subscribedViewModel.ToggleGrayscaleEffect(effectClip);
            }

            ClearDropState();
            InvalidateVisual();
            e.Handled = true;

            if (!applied)
            {
                _subscribedViewModel.StatusMessage = "Отпустите эффект на видео или изображении на таймлайне";
            }

            return;
        }

        if (e.Data.GetDataPresent(TransitionDragFormat))
        {
            bool applied = false;
            if (FindNearestVisualJoint(
                    point,
                    out _,
                    out var jointLeft,
                    out var jointRight,
                    out _) &&
                jointLeft is not null &&
                jointRight is not null)
            {
                applied = _subscribedViewModel.ApplyCrossDissolveTransition(jointLeft, jointRight, 1.0);
            }

            ClearDropState();
            InvalidateVisual();
            e.Handled = true;

            if (!applied)
            {
                _subscribedViewModel.StatusMessage =
                    "Отпустите переход на стыке двух видео или изображений (в пределах 25 px)";
            }

            return;
        }

        string[]? files = GetDroppedFiles(e.Data);
        if (files is null)
        {
            ClearDropState();
            InvalidateVisual();
            return;
        }

        var hoveredTrack = HitTestTrack(point, out _);
        var insertTime = XToTime(point.X);
        Track? currentTrack = hoveredTrack;

        foreach (var file in files)
        {
            var track = _subscribedViewModel.ResolveDropTrack(file, currentTrack);
            if (track is null)
            {
                continue;
            }

            currentTrack = track;
            var clip = _subscribedViewModel.AddClip(file, track, insertTime);
            if (clip is not null)
            {
                insertTime = clip.StartTime + clip.Duration;
            }
        }

        ClearDropState();
        InvalidateVisual();
        e.Handled = true;
    }

    private void ClearDropState()
    {
        _dropTrack = null;
        _dropTime = TimeSpan.Zero;
        _dropIsTextPreset = false;
        ClearTransitionDropState();
        ClearClipDropState();
    }

    private static string[]? GetDroppedFiles(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop) &&
            data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            return files;
        }

        return null;
    }

    private static SolidColorBrush MakeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush MakeBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush MakeGradientBrush(Color start, Color end)
    {
        var brush = new LinearGradientBrush(start, end, 0.0);
        brush.Freeze();
        return brush;
    }

    private static Pen MakePen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
