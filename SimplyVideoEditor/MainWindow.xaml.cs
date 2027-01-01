using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SkiaSharp;
using SimplyVideoEditor.Controls;
using SimplyVideoEditor.Models;
using SimplyVideoEditor.Services;
using SimplyVideoEditor.ViewModels;
using Track = SimplyVideoEditor.Models.Track;

namespace SimplyVideoEditor
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainViewModel ViewModel { get; }

        private TextClip? _draggingTextClip;
        private Vector _textDragOffset;

        private VideoClip? _draggingVisualClip;
        private Vector _visualDragOffset;
        private readonly Dictionary<string, Size> _visualSizeCache = new(StringComparer.OrdinalIgnoreCase);

        private VideoClip? _resizingVisualClip;
        private PreviewHandle _resizeHandle;
        private Rect _resizeStartRect;
        private double _resizeStartScaleX = 1.0;
        private double _resizeStartScaleY = 1.0;
        private double _resizeFitWidth = 1.0;
        private double _resizeFitHeight = 1.0;
        private Point _resizeAnchor;
        private int _resizeSignX;
        private int _resizeSignY;

        private Point _mediaPoolDragStartPoint;
        private MediaPoolItem? _mediaPoolDragCandidate;
        private bool _mediaPoolPointerPressed;

        private Point _libraryTileDragStartPoint;
        private FrameworkElement? _libraryTileDragCandidate;
        private bool _isWindowClosed;
        private int _previewFrameInvalidationQueued;

        /// <summary>Interactive handle of the picture-in-picture bounding box.</summary>
        private enum PreviewHandle
        {
            None,
            Northwest,
            North,
            Northeast,
            East,
            Southeast,
            South,
            Southwest,
            West
        }

        public MainWindow()
        {
            InitializeComponent();

            ViewModel = new MainViewModel();
            DataContext = ViewModel;

            PreviewElement.PaintSurface += (_, args) => PaintPreview(args.Surface.Canvas, args.Info);
            PreviewElement.MouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            PreviewElement.MouseMove += OnPreviewMouseMove;
            PreviewElement.MouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
            PreviewElement.MouseLeave += OnPreviewMouseLeave;
            PreviewElement.LostMouseCapture += OnPreviewLostMouseCapture;
            PreviewElement.MouseWheel += OnPreviewMouseWheel;

            ViewModel.PreviewInvalidated += OnPreviewInvalidated;
            ViewModel.PreviewRenderer.FrameReady += OnPreviewFrameReady;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            Timeline.ClipActivated += OnTimelineClipActivated;
            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            ViewModel.RequestPreviewRender();
            PreviewElement.InvalidateVisual();
        }

        /// <summary>
        /// Repaints the preview overlay when the safe transform mode is toggled and cancels
        /// an in-flight visual drag/resize when the mode is switched off.
        /// </summary>
        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MainViewModel.IsTransformModeEnabled))
            {
                return;
            }

            if (!ViewModel.IsTransformModeEnabled)
            {
                bool wasVisualInteraction = _draggingVisualClip is not null || _resizingVisualClip is not null;
                _draggingVisualClip = null;
                _resizingVisualClip = null;
                _resizeHandle = PreviewHandle.None;

                if (wasVisualInteraction && PreviewElement.IsMouseCaptured)
                {
                    PreviewElement.ReleaseMouseCapture();
                }
            }

            PreviewElement.InvalidateVisual();
        }

        private void OnPreviewInvalidated(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => PreviewElement.InvalidateVisual()));
                return;
            }

            PreviewElement.InvalidateVisual();
        }

        /// <summary>
        /// Raised from the preview worker after a new frame is published. Coalesces
        /// repaint requests so the UI thread only does a cheap bitmap blit per frame.
        /// </summary>
        private void OnPreviewFrameReady(object? sender, EventArgs e)
        {
            if (_isWindowClosed)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                PreviewElement.InvalidateVisual();
                return;
            }

            if (System.Threading.Interlocked.Exchange(ref _previewFrameInvalidationQueued, 1) == 1)
            {
                return;
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _previewFrameInvalidationQueued, 0);

                    if (!_isWindowClosed)
                    {
                        PreviewElement.InvalidateVisual();
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                // The dispatcher is shutting down; nothing left to repaint.
                System.Threading.Interlocked.Exchange(ref _previewFrameInvalidationQueued, 0);
            }
        }

        /// <summary>
        /// Opens the compact export settings dialog and starts background rendering
        /// when the user confirms the output file.
        /// </summary>
        private async void OnExportClick(object sender, RoutedEventArgs e)
        {
            if (ViewModel.IsExporting)
            {
                return;
            }

            var dialog = new ExportSettingsDialog(ViewModel.Project.Duration)
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (dialog.SelectedSettings is { } settings &&
                !string.IsNullOrWhiteSpace(dialog.SelectedFilePath))
            {
                await ViewModel.StartExportAsync(settings, dialog.SelectedFilePath);
            }
        }

        /// <summary>
        /// Double-clicking a timeline clip selects it and brings the inspector into view,
        /// focusing the clip name field.
        /// </summary>
        private void OnTimelineClipActivated(object? sender, TimelineClip clip)
        {
            PropertiesScroll.ScrollToTop();
            PropertiesPanel.Focus();

            PropertiesNameBox.Focus();
            Keyboard.Focus(PropertiesNameBox);
            PropertiesNameBox.SelectAll();
        }

        /// <summary>
        /// Remembers the card under the pointer in the Media Pool so a drag can start once
        /// the mouse moves beyond the system drag threshold.
        /// </summary>
        private void OnMediaPoolPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _mediaPoolDragCandidate = null;
            _mediaPoolPointerPressed = false;

            if (e.ChangedButton != MouseButton.Left ||
                FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null)
            {
                return;
            }

            if (FindMediaPoolItem(e.OriginalSource as DependencyObject) is { } item)
            {
                _mediaPoolDragCandidate = item;
                _mediaPoolPointerPressed = true;
                _mediaPoolDragStartPoint = e.GetPosition(MediaPoolList);
            }
        }

        private void OnMediaPoolPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_mediaPoolPointerPressed || _mediaPoolDragCandidate is not { } item)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _mediaPoolPointerPressed = false;
                _mediaPoolDragCandidate = null;
                return;
            }

            var position = e.GetPosition(MediaPoolList);
            if (Math.Abs(position.X - _mediaPoolDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _mediaPoolDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _mediaPoolPointerPressed = false;
            _mediaPoolDragCandidate = null;

            if (!File.Exists(item.FilePath))
            {
                ViewModel.StatusMessage = $"Файл не найден: {item.Name}";
                return;
            }

            // Drop as a regular file list so the timeline and the rest of the window keep
            // using their existing FileDrop pipeline.
            var data = new DataObject(DataFormats.FileDrop, new[] { item.FilePath });
            DragDrop.DoDragDrop(MediaPoolList, data, DragDropEffects.Copy);
        }

        private void OnMediaPoolPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _mediaPoolPointerPressed = false;
            _mediaPoolDragCandidate = null;
        }

        /// <summary>
        /// Marks the clicked library tile as selected (bright frame) and remembers it as a
        /// drag candidate. A single click never adds anything to the timeline; the tile is
        /// only applied when dragged onto the timeline and dropped.
        /// </summary>
        private void OnLibraryTilePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _libraryTileDragCandidate = null;

            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            if (FindAncestor<RadioButton>(e.OriginalSource as DependencyObject) is not { } tile ||
                tile.Tag is not string tag ||
                string.IsNullOrWhiteSpace(tag))
            {
                return;
            }

            tile.IsChecked = true;
            _libraryTileDragCandidate = tile;
            _libraryTileDragStartPoint = e.GetPosition(this);
        }

        private void OnLibraryTilePreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_libraryTileDragCandidate is not { } tile || tile.Tag is not string tag)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _libraryTileDragCandidate = null;
                return;
            }

            var position = e.GetPosition(this);
            if (Math.Abs(position.X - _libraryTileDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _libraryTileDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _libraryTileDragCandidate = null;

            var data = CreateLibraryDragData(tag);
            if (data is null)
            {
                return;
            }

            DragDrop.DoDragDrop(tile, data, DragDropEffects.Copy);
        }

        private void OnLibraryTilePreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _libraryTileDragCandidate = null;
        }

        /// <summary>
        /// Converts a tile Tag ("text:plain", "transition:cross-dissolve", "effect:grayscale")
        /// into the drag data expected by the timeline.
        /// </summary>
        private static DataObject? CreateLibraryDragData(string tag)
        {
            int separator = tag.IndexOf(':');
            if (separator <= 0 || separator + 1 >= tag.Length)
            {
                return null;
            }

            string kind = tag[..separator];
            string payload = tag[(separator + 1)..];

            return kind switch
            {
                "text" => new DataObject(TimelineControl.TextDragFormat, payload),
                "transition" => new DataObject(TimelineControl.TransitionDragFormat, payload),
                "effect" => new DataObject(TimelineControl.EffectDragFormat, payload),
                _ => null
            };
        }

        /// <summary>Double-clicking a Media Pool card inserts the source at the playhead.</summary>
        private void OnMediaPoolMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null)
            {
                return;
            }

            if (FindMediaPoolItem(e.OriginalSource as DependencyObject) is { } item)
            {
                ViewModel.AddMediaPoolItemToTimelineCommand.Execute(item);
                e.Handled = true;
            }
        }

        private static MediaPoolItem? FindMediaPoolItem(DependencyObject? source)
        {
            DependencyObject? current = source;
            while (current is not null)
            {
                if (current is FrameworkElement element && element.DataContext is MediaPoolItem item)
                {
                    return item;
                }

                current = GetParentElement(current);
            }

            return null;
        }

        private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
        {
            DependencyObject? current = element;
            while (current is not null)
            {
                if (current is T match)
                {
                    return match;
                }

                current = GetParentElement(current);
            }

            return null;
        }

        private static DependencyObject? GetParentElement(DependencyObject element)
        {
            return element switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                FrameworkContentElement content => content.Parent,
                _ => LogicalTreeHelper.GetParent(element)
            };
        }

        private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            var point = e.GetPosition(PreviewElement);
            var textClip = FindTextClipAt(point);
            if (textClip is not null)
            {
                if (!TryGetProjectPoint(point, false, out var textProjectPoint))
                {
                    return;
                }

                double textProjectWidth = Math.Max(1, ViewModel.Project.Width);
                double textProjectHeight = Math.Max(1, ViewModel.Project.Height);

                ViewModel.SelectedClip = textClip;
                _draggingTextClip = textClip;
                _textDragOffset = new Vector(
                    textProjectPoint.X / textProjectWidth - textClip.PositionX,
                    textProjectPoint.Y / textProjectHeight - textClip.PositionY);

                PreviewElement.CaptureMouse();
                PreviewElement.Cursor = Cursors.SizeAll;
                e.Handled = true;
                return;
            }

            // Safe preview mode: the transform frame, clip dragging and wheel scaling are
            // active only while the transform mode toggle (or the T key) is switched on.
            if (!ViewModel.IsTransformModeEnabled)
            {
                return;
            }

            var handle = HitTestResizeHandle(point);
            if (handle != PreviewHandle.None && ViewModel.SelectedClip is VideoClip selectedVisual)
            {
                BeginVisualResize(selectedVisual, handle);
                e.Handled = true;
                return;
            }

            // A different visual clip under the pointer takes priority over the currently
            // selected one, so a full-frame clip does not steal clicks from an overlay.
            var visualHit = FindVisualClipAt(point);
            if (visualHit is { } visual &&
                !ReferenceEquals(visual.Clip, ViewModel.SelectedClip) &&
                TryGetProjectPoint(point, false, out var visualProjectPoint))
            {
                ViewModel.SelectedClip = visual.Clip;
                BeginVisualDrag(visual.Clip, visualProjectPoint);
                e.Handled = true;
                return;
            }

            // Dragging inside the selected bounding box always moves the clip, even when
            // it fills the whole frame.
            if (ViewModel.SelectedClip is VideoClip activeVisual &&
                IsVisualClipActive(activeVisual) &&
                TryGetProjectPoint(point, false, out var selectedProjectPoint) &&
                GetVisualClipRect(activeVisual).Contains(selectedProjectPoint))
            {
                BeginVisualDrag(activeVisual, selectedProjectPoint);
                e.Handled = true;
            }
        }

        private void BeginVisualDrag(VideoClip clip, Point projectPoint)
        {
            _draggingVisualClip = clip;

            var rect = GetVisualClipRect(clip);
            var center = new Point(rect.Left + rect.Width / 2.0, rect.Top + rect.Height / 2.0);
            _visualDragOffset = new Vector(projectPoint.X - center.X, projectPoint.Y - center.Y);

            PreviewElement.CaptureMouse();
            PreviewElement.Cursor = Cursors.SizeAll;
        }

        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            var point = e.GetPosition(PreviewElement);

            if (_draggingTextClip is { } textClip)
            {
                if (!TryGetProjectPoint(point, true, out var textProjectPoint))
                {
                    return;
                }

                double textProjectWidth = Math.Max(1, ViewModel.Project.Width);
                double textProjectHeight = Math.Max(1, ViewModel.Project.Height);

                textClip.PositionX = Math.Clamp(textProjectPoint.X / textProjectWidth - _textDragOffset.X, 0.0, 1.0);
                textClip.PositionY = Math.Clamp(textProjectPoint.Y / textProjectHeight - _textDragOffset.Y, 0.0, 1.0);

                PreviewElement.Cursor = Cursors.SizeAll;
                PreviewElement.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (!ViewModel.IsTransformModeEnabled)
            {
                UpdatePreviewCursor(point);
                return;
            }

            if (_resizingVisualClip is not null)
            {
                UpdateVisualResize(point);
                PreviewElement.Cursor = GetHandleCursor(_resizeHandle);
                PreviewElement.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_draggingVisualClip is { } visualClip)
            {
                if (!TryGetProjectPoint(point, true, out var visualProjectPoint))
                {
                    return;
                }

                double projectWidth = Math.Max(1, ViewModel.Project.Width);
                double projectHeight = Math.Max(1, ViewModel.Project.Height);

                // OffsetX/OffsetY are normalized to the frame size (1.0 = one full frame
                // width/height); the drag keeps the grabbed point under the pointer.
                visualClip.OffsetX = Math.Clamp(
                    (visualProjectPoint.X - _visualDragOffset.X) / projectWidth - 0.5,
                    -1.0,
                    1.0);
                visualClip.OffsetY = Math.Clamp(
                    (visualProjectPoint.Y - _visualDragOffset.Y) / projectHeight - 0.5,
                    -1.0,
                    1.0);

                PreviewElement.Cursor = Cursors.SizeAll;
                PreviewElement.InvalidateVisual();
                e.Handled = true;
                return;
            }

            var handle = HitTestResizeHandle(point);
            if (handle != PreviewHandle.None)
            {
                PreviewElement.Cursor = GetHandleCursor(handle);
                return;
            }

            UpdatePreviewCursor(point);
        }

        private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_draggingTextClip is null && _draggingVisualClip is null && _resizingVisualClip is null)
            {
                return;
            }

            _draggingTextClip = null;
            _draggingVisualClip = null;
            _resizingVisualClip = null;
            _resizeHandle = PreviewHandle.None;

            if (PreviewElement.IsMouseCaptured)
            {
                PreviewElement.ReleaseMouseCapture();
            }

            UpdatePreviewCursor(e.GetPosition(PreviewElement));
            e.Handled = true;
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0 || !ViewModel.IsTransformModeEnabled)
            {
                return;
            }

            var hit = FindVisualClipAt(e.GetPosition(PreviewElement));
            if (hit is not { } visual)
            {
                return;
            }

            var clip = visual.Clip;
            double factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
            clip.ScaleX = Math.Clamp(clip.ScaleX * factor, VideoClip.MinScale, VideoClip.MaxScale);
            clip.ScaleY = Math.Clamp(clip.ScaleY * factor, VideoClip.MinScale, VideoClip.MaxScale);

            if (!ReferenceEquals(ViewModel.SelectedClip, clip))
            {
                ViewModel.SelectedClip = clip;
            }

            PreviewElement.InvalidateVisual();
            e.Handled = true;
        }

        private void OnPreviewMouseLeave(object sender, MouseEventArgs e)
        {
            if (_draggingTextClip is null && _draggingVisualClip is null && _resizingVisualClip is null)
            {
                PreviewElement.Cursor = Cursors.Arrow;
            }
        }

        private void OnPreviewLostMouseCapture(object sender, MouseEventArgs e)
        {
            _draggingTextClip = null;
            _draggingVisualClip = null;
            _resizingVisualClip = null;
            _resizeHandle = PreviewHandle.None;
        }

        private void UpdatePreviewCursor(Point point)
        {
            if (ViewModel.IsTransformModeEnabled)
            {
                var handle = HitTestResizeHandle(point);
                if (handle != PreviewHandle.None)
                {
                    PreviewElement.Cursor = GetHandleCursor(handle);
                    return;
                }
            }

            bool overMovable = FindTextClipAt(point) is not null ||
                               (ViewModel.IsTransformModeEnabled && FindVisualClipAt(point) is not null);
            PreviewElement.Cursor = overMovable
                ? Cursors.SizeAll
                : Cursors.Arrow;
        }

        /// <summary>
        /// Converts a mouse position inside the preview element to project pixel coordinates,
        /// taking the letterboxing of the 1920x1080 project frame into account.
        /// </summary>
        private bool TryGetProjectPoint(Point mousePoint, bool clampToFrame, out Point projectPoint)
        {
            projectPoint = default;

            double elementWidth = PreviewElement.ActualWidth;
            double elementHeight = PreviewElement.ActualHeight;
            if (elementWidth <= 0.0 || elementHeight <= 0.0)
            {
                return false;
            }

            double projectWidth = Math.Max(1, ViewModel.Project.Width);
            double projectHeight = Math.Max(1, ViewModel.Project.Height);
            double scale = Math.Min(elementWidth / projectWidth, elementHeight / projectHeight);
            if (scale <= 0.0)
            {
                return false;
            }

            double drawWidth = projectWidth * scale;
            double drawHeight = projectHeight * scale;
            double offsetX = (elementWidth - drawWidth) / 2.0;
            double offsetY = (elementHeight - drawHeight) / 2.0;

            double x = (mousePoint.X - offsetX) / scale;
            double y = (mousePoint.Y - offsetY) / scale;

            if (!clampToFrame && (x < 0.0 || x > projectWidth || y < 0.0 || y > projectHeight))
            {
                return false;
            }

            projectPoint = new Point(
                Math.Clamp(x, 0.0, projectWidth),
                Math.Clamp(y, 0.0, projectHeight));
            return true;
        }

        private TextClip? FindTextClipAt(Point mousePoint)
        {
            if (!TryGetProjectPoint(mousePoint, false, out var projectPoint))
            {
                return null;
            }

            double projectWidth = Math.Max(1, ViewModel.Project.Width);
            double projectHeight = Math.Max(1, ViewModel.Project.Height);
            TextClip? hit = null;

            // Iterate in render order so the topmost text clip wins the hit test.
            foreach (var track in ViewModel.Project.Tracks.OrderBy(t => t.LayerIndex))
            {
                foreach (var clip in track.Clips.OfType<TextClip>().OrderBy(c => c.StartTime))
                {
                    if (clip.Duration <= TimeSpan.Zero ||
                        ViewModel.CurrentTime < clip.StartTime ||
                        ViewModel.CurrentTime >= clip.EndTime)
                    {
                        continue;
                    }

                    if (GetTextBlockRect(clip, projectWidth, projectHeight).Contains(projectPoint))
                    {
                        hit = clip;
                    }
                }
            }

            return hit;
        }

        private static Rect GetTextBlockRect(TextClip clip, double projectWidth, double projectHeight)
        {
            var lines = (clip.Text ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n');

            float fontSize = (float)Math.Max(1.0, clip.FontSize);
            using var font = new SKFont(SKTypeface.Default, fontSize)
            {
                Edging = SKFontEdging.Antialias
            };

            float maxWidth = 0.0f;
            foreach (var line in lines)
            {
                maxWidth = Math.Max(maxWidth, font.MeasureText(line));
            }

            float lineHeight = fontSize * 1.2f;
            float textHeight = Math.Max(lineHeight, lines.Length * lineHeight);
            double padding = Math.Max(8.0, fontSize * 0.25);
            double width = Math.Max(maxWidth, fontSize * 0.5);

            double centerX = clip.PositionX * projectWidth;
            double centerY = clip.PositionY * projectHeight;

            return new Rect(
                centerX - width / 2.0 - padding,
                centerY - textHeight / 2.0 - padding,
                width + padding * 2.0,
                textHeight + padding * 2.0);
        }

        /// <summary>
        /// Finds the topmost visible video/image under the pointer that can be transformed
        /// in the preview: clips on the top visual track or clips already resized/moved.
        /// </summary>
        private (VideoClip Clip, Track Track)? FindVisualClipAt(Point mousePoint)
        {
            if (!TryGetProjectPoint(mousePoint, false, out var projectPoint))
            {
                return null;
            }

            int topVisualLayer = -1;
            foreach (var track in ViewModel.Project.Tracks)
            {
                if ((track.Kind == TrackKind.Video || track.Kind == TrackKind.Image) &&
                    track.LayerIndex > topVisualLayer)
                {
                    topVisualLayer = track.LayerIndex;
                }
            }

            if (topVisualLayer < 0)
            {
                return null;
            }

            (VideoClip Clip, Track Track)? hit = null;

            // Iterate in render order so the topmost picture-in-picture clip wins.
            foreach (var track in ViewModel.Project.Tracks.OrderBy(t => t.LayerIndex))
            {
                foreach (var clip in track.Clips.OrderBy(c => c.StartTime))
                {
                    if (clip is not VideoClip visual ||
                        !IsVisualClipActive(visual) ||
                        (!visual.IsTransformed && track.LayerIndex != topVisualLayer))
                    {
                        continue;
                    }

                    if (GetVisualClipRect(visual).Contains(projectPoint))
                    {
                        hit = (visual, track);
                    }
                }
            }

            return hit;
        }

        private bool IsVisualClipActive(TimelineClip clip)
        {
            return clip.Duration > TimeSpan.Zero &&
                   ViewModel.CurrentTime >= clip.StartTime &&
                   ViewModel.CurrentTime < clip.EndTime;
        }

        private Rect GetVisualClipRect(VideoClip clip)
        {
            int projectWidth = Math.Max(1, ViewModel.Project.Width);
            int projectHeight = Math.Max(1, ViewModel.Project.Height);

            TryGetVisualClipSize(clip, out int sourceWidth, out int sourceHeight);

            var rect = FrameCompositorService.CalculateTransformRect(
                sourceWidth,
                sourceHeight,
                projectWidth,
                projectHeight,
                clip.ScaleX,
                clip.ScaleY,
                clip.OffsetX,
                clip.OffsetY);

            return new Rect(rect.Left, rect.Top, rect.Width, rect.Height);
        }

        private bool TryGetVisualClipSize(VideoClip clip, out int width, out int height)
        {
            if (!string.IsNullOrWhiteSpace(clip.FilePath) &&
                _visualSizeCache.TryGetValue(clip.FilePath, out var cached))
            {
                width = Math.Max(1, (int)Math.Round(cached.Width));
                height = Math.Max(1, (int)Math.Round(cached.Height));
                return true;
            }

            if (ViewModel.TryGetVisualClipSize(clip, out width, out height))
            {
                if (!string.IsNullOrWhiteSpace(clip.FilePath))
                {
                    _visualSizeCache[clip.FilePath] = new Size(width, height);
                }

                return true;
            }

            return false;
        }

        private void BeginVisualResize(VideoClip clip, PreviewHandle handle)
        {
            var rect = GetVisualClipRect(clip);

            _resizingVisualClip = clip;
            _resizeHandle = handle;
            _resizeStartRect = rect;
            _resizeStartScaleX = clip.ScaleX;
            _resizeStartScaleY = clip.ScaleY;
            _resizeFitWidth = Math.Max(1.0, rect.Width / Math.Max(VideoClip.MinScale, clip.ScaleX));
            _resizeFitHeight = Math.Max(1.0, rect.Height / Math.Max(VideoClip.MinScale, clip.ScaleY));

            _resizeAnchor = handle switch
            {
                PreviewHandle.Northwest => new Point(rect.Right, rect.Bottom),
                PreviewHandle.North => new Point(rect.Left + rect.Width / 2.0, rect.Bottom),
                PreviewHandle.Northeast => new Point(rect.Left, rect.Bottom),
                PreviewHandle.East => new Point(rect.Left, rect.Top + rect.Height / 2.0),
                PreviewHandle.Southeast => new Point(rect.Left, rect.Top),
                PreviewHandle.South => new Point(rect.Left + rect.Width / 2.0, rect.Top),
                PreviewHandle.Southwest => new Point(rect.Right, rect.Top),
                PreviewHandle.West => new Point(rect.Right, rect.Top + rect.Height / 2.0),
                _ => new Point(rect.Left + rect.Width / 2.0, rect.Top + rect.Height / 2.0)
            };

            (_resizeSignX, _resizeSignY) = handle switch
            {
                PreviewHandle.Northwest => (-1, -1),
                PreviewHandle.North => (0, -1),
                PreviewHandle.Northeast => (1, -1),
                PreviewHandle.East => (1, 0),
                PreviewHandle.Southeast => (1, 1),
                PreviewHandle.South => (0, 1),
                PreviewHandle.Southwest => (-1, 1),
                PreviewHandle.West => (-1, 0),
                _ => (0, 0)
            };

            PreviewElement.CaptureMouse();
            PreviewElement.Cursor = GetHandleCursor(handle);
        }

        /// <summary>
        /// Resizes the clip from the grabbed handle. Corners keep the opposite corner fixed
        /// and scale both axes proportionally; side handles change only one axis.
        /// </summary>
        private void UpdateVisualResize(Point mousePoint)
        {
            if (_resizingVisualClip is not { } clip ||
                !TryGetProjectPoint(mousePoint, true, out var pointer))
            {
                return;
            }

            double projectWidth = Math.Max(1, ViewModel.Project.Width);
            double projectHeight = Math.Max(1, ViewModel.Project.Height);

            double newScaleX = _resizeStartScaleX;
            double newScaleY = _resizeStartScaleY;
            bool corner = _resizeSignX != 0 && _resizeSignY != 0;

            if (corner)
            {
                double startWidth = Math.Max(1.0, _resizeStartRect.Width);
                double startHeight = Math.Max(1.0, _resizeStartRect.Height);
                double dx = _resizeSignX * (pointer.X - _resizeAnchor.X);
                double dy = _resizeSignY * (pointer.Y - _resizeAnchor.Y);
                double diagonal = startWidth * startWidth + startHeight * startHeight;
                double factor = diagonal > 0.0
                    ? (dx * startWidth + dy * startHeight) / diagonal
                    : 1.0;

                // Clamp the shared factor so both axes stay inside the allowed range and
                // the aspect ratio is preserved exactly.
                double minimumFactor = Math.Max(
                    VideoClip.MinScale / _resizeStartScaleX,
                    VideoClip.MinScale / _resizeStartScaleY);
                double maximumFactor = Math.Min(
                    VideoClip.MaxScale / _resizeStartScaleX,
                    VideoClip.MaxScale / _resizeStartScaleY);

                factor = Math.Clamp(factor, minimumFactor, maximumFactor);
                newScaleX = _resizeStartScaleX * factor;
                newScaleY = _resizeStartScaleY * factor;
            }
            else if (_resizeSignX != 0)
            {
                double width = Math.Max(1.0, _resizeSignX * (pointer.X - _resizeAnchor.X));
                newScaleX = Math.Clamp(width / _resizeFitWidth, VideoClip.MinScale, VideoClip.MaxScale);
            }
            else if (_resizeSignY != 0)
            {
                double height = Math.Max(1.0, _resizeSignY * (pointer.Y - _resizeAnchor.Y));
                newScaleY = Math.Clamp(height / _resizeFitHeight, VideoClip.MinScale, VideoClip.MaxScale);
            }

            clip.ScaleX = newScaleX;
            clip.ScaleY = newScaleY;

            double drawWidth = _resizeFitWidth * clip.ScaleX;
            double drawHeight = _resizeFitHeight * clip.ScaleY;

            double centerX = _resizeStartRect.Left + _resizeStartRect.Width / 2.0;
            double centerY = _resizeStartRect.Top + _resizeStartRect.Height / 2.0;

            if (_resizeSignX != 0)
            {
                centerX = _resizeAnchor.X + _resizeSignX * drawWidth / 2.0;
            }

            if (_resizeSignY != 0)
            {
                centerY = _resizeAnchor.Y + _resizeSignY * drawHeight / 2.0;
            }

            clip.OffsetX = Math.Clamp(centerX / projectWidth - 0.5, -1.0, 1.0);
            clip.OffsetY = Math.Clamp(centerY / projectHeight - 0.5, -1.0, 1.0);
        }

        private PreviewHandle HitTestResizeHandle(Point mousePoint)
        {
            if (ViewModel.SelectedClip is not VideoClip clip ||
                !IsVisualClipActive(clip) ||
                !TryGetPreviewRect(clip, out var rect))
            {
                return PreviewHandle.None;
            }

            const double tolerance = 9.0;
            double nearestDistance = tolerance * tolerance;
            var nearest = PreviewHandle.None;

            foreach (var (handle, position) in GetHandlePositions(rect))
            {
                double dx = position.X - mousePoint.X;
                double dy = position.Y - mousePoint.Y;
                double distance = dx * dx + dy * dy;

                if (distance <= nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = handle;
                }
            }

            return nearest;
        }

        /// <summary>Maps the project-space clip rectangle into preview element coordinates.</summary>
        private bool TryGetPreviewRect(VideoClip clip, out Rect rect)
        {
            rect = Rect.Empty;

            double elementWidth = PreviewElement.ActualWidth;
            double elementHeight = PreviewElement.ActualHeight;
            if (elementWidth <= 0.0 || elementHeight <= 0.0)
            {
                return false;
            }

            int projectWidth = Math.Max(1, ViewModel.Project.Width);
            int projectHeight = Math.Max(1, ViewModel.Project.Height);
            double scale = Math.Min(elementWidth / projectWidth, elementHeight / projectHeight);
            if (scale <= 0.0)
            {
                return false;
            }

            double offsetX = (elementWidth - projectWidth * scale) / 2.0;
            double offsetY = (elementHeight - projectHeight * scale) / 2.0;
            var projectRect = GetVisualClipRect(clip);

            rect = new Rect(
                offsetX + projectRect.Left * scale,
                offsetY + projectRect.Top * scale,
                projectRect.Width * scale,
                projectRect.Height * scale);
            return true;
        }

        private static (PreviewHandle Handle, Point Position)[] GetHandlePositions(Rect rect)
        {
            double left = rect.Left;
            double right = rect.Right;
            double top = rect.Top;
            double bottom = rect.Bottom;
            double centerX = left + rect.Width / 2.0;
            double centerY = top + rect.Height / 2.0;

            return new[]
            {
                (PreviewHandle.Northwest, new Point(left, top)),
                (PreviewHandle.North, new Point(centerX, top)),
                (PreviewHandle.Northeast, new Point(right, top)),
                (PreviewHandle.East, new Point(right, centerY)),
                (PreviewHandle.Southeast, new Point(right, bottom)),
                (PreviewHandle.South, new Point(centerX, bottom)),
                (PreviewHandle.Southwest, new Point(left, bottom)),
                (PreviewHandle.West, new Point(left, centerY))
            };
        }

        private static Cursor GetHandleCursor(PreviewHandle handle)
        {
            return handle switch
            {
                PreviewHandle.Northwest or PreviewHandle.Southeast => Cursors.SizeNWSE,
                PreviewHandle.Northeast or PreviewHandle.Southwest => Cursors.SizeNESW,
                PreviewHandle.North or PreviewHandle.South => Cursors.SizeNS,
                PreviewHandle.East or PreviewHandle.West => Cursors.SizeWE,
                _ => Cursors.Arrow
            };
        }

        /// <summary>
        /// Draws the interactive bounding box and its eight handles in the preview only.
        /// Export uses the compositor directly, so the frame never contains this overlay.
        /// </summary>
        private void DrawTransformOverlay(SKCanvas canvas, float previewScale)
        {
            if (!ViewModel.IsTransformModeEnabled ||
                ViewModel.SelectedClip is not VideoClip clip ||
                !IsVisualClipActive(clip))
            {
                return;
            }

            var rect = GetVisualClipRect(clip);
            if (rect.Width < 1.0 || rect.Height < 1.0)
            {
                return;
            }

            float safeScale = Math.Max(0.0001f, previewScale);
            float handleHalfSize = 4.0f / safeScale;

            using var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f / safeScale,
                Color = new SKColor(0x4F, 0xC3, 0xF7)
            };

            canvas.DrawRect(
                new SKRect((float)rect.Left, (float)rect.Top, (float)rect.Right, (float)rect.Bottom),
                borderPaint);

            using var handleFillPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = SKColors.White
            };

            using var handleBorderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f / safeScale,
                Color = new SKColor(0x20, 0x20, 0x20)
            };

            foreach (var (_, position) in GetHandlePositions(rect))
            {
                var handleRect = new SKRect(
                    (float)position.X - handleHalfSize,
                    (float)position.Y - handleHalfSize,
                    (float)position.X + handleHalfSize,
                    (float)position.Y + handleHalfSize);

                canvas.DrawRect(handleRect, handleFillPaint);
                canvas.DrawRect(handleRect, handleBorderPaint);
            }
        }

        private void PaintPreview(SKCanvas canvas, SKImageInfo info)
        {
            canvas.Clear(new SKColor(0x0A, 0x0A, 0x0A));

            if (info.Width <= 0 || info.Height <= 0)
            {
                return;
            }

            var project = ViewModel.Project;
            int projectWidth = Math.Max(1, project.Width);
            int projectHeight = Math.Max(1, project.Height);

            float scale = Math.Min(info.Width / (float)projectWidth, info.Height / (float)projectHeight);
            float drawWidth = projectWidth * scale;
            float drawHeight = projectHeight * scale;
            float offsetX = (info.Width - drawWidth) / 2f;
            float offsetY = (info.Height - drawHeight) / 2f;

            // The SKElement canvas is in physical device pixels, so the letterbox fit
            // above is DPI-independent. Only the already-rendered frame is blitted here;
            // decoding and compositing happen on the PreviewRenderService worker thread.
            try
            {
                ViewModel.PreviewRenderer.DrawReadyFrame(
                    canvas,
                    new SKRect(offsetX, offsetY, offsetX + drawWidth, offsetY + drawHeight));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Preview blit failed: {ex}");
            }

            canvas.Save();
            canvas.Translate(offsetX, offsetY);
            canvas.Scale(scale);

            try
            {
                DrawTransformOverlay(canvas, scale);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Transform overlay rendering failed: {ex}");
            }

            canvas.Restore();
        }

        /// <summary>
        /// Global shortcuts: Ctrl+N/O/S/Shift+S for project files, B splits the clip under
        /// the playhead and Ctrl+L links/unlinks the selection. Editing shortcuts are ignored
        /// while a text field is focused; project shortcuts work everywhere.
        /// </summary>
        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

            if (ctrl && !alt && e.Key == Key.N)
            {
                ViewModel.NewProjectCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (ctrl && !alt && e.Key == Key.O)
            {
                ViewModel.OpenProjectCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (ctrl && !alt && e.Key == Key.S)
            {
                if (shift)
                {
                    ViewModel.SaveProjectAsCommand.Execute(null);
                }
                else
                {
                    ViewModel.SaveProjectCommand.Execute(null);
                }

                e.Handled = true;
                return;
            }

            if (IsTextInputFocused())
            {
                return;
            }

            // Delete removes the selected transition before falling back to the timeline's
            // normal selected-clip deletion.
            if (!ctrl && !alt && e.Key == Key.Delete && ViewModel.HasSelectedTransition)
            {
                ViewModel.DeleteSelectedTransition();
                e.Handled = true;
                return;
            }

            // Space toggles playback. Handling it here also stops the space key from
            // activating whatever button currently has keyboard focus.
            if (!ctrl && !alt && e.Key == Key.Space)
            {
                ViewModel.TogglePlaybackCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (ctrl && !alt && e.Key == Key.L)
            {
                if (ViewModel.CanToggleLink)
                {
                    ViewModel.ToggleLinkCommand.Execute(null);
                }

                e.Handled = true;
                return;
            }

            if (!ctrl && !alt && e.Key == Key.B)
            {
                ViewModel.SplitAtPlayhead();
                e.Handled = true;
                return;
            }

            // T toggles the safe preview transform mode (bounding box, drag, wheel scale).
            if (!ctrl && !alt && e.Key == Key.T)
            {
                ViewModel.IsTransformModeEnabled = !ViewModel.IsTransformModeEnabled;
                e.Handled = true;
            }
        }

        private static bool IsTextInputFocused()
        {
            DependencyObject? element = Keyboard.FocusedElement as DependencyObject;

            while (element is not null)
            {
                if (element is TextBoxBase or PasswordBox)
                {
                    return true;
                }

                element = element is Visual visual
                    ? VisualTreeHelper.GetParent(visual)
                    : LogicalTreeHelper.GetParent(element);
            }

            return false;
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _isWindowClosed = true;
            System.Threading.Interlocked.Exchange(ref _previewFrameInvalidationQueued, 0);

            PreviewElement.MouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            PreviewElement.MouseMove -= OnPreviewMouseMove;
            PreviewElement.MouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
            PreviewElement.MouseLeave -= OnPreviewMouseLeave;
            PreviewElement.LostMouseCapture -= OnPreviewLostMouseCapture;
            PreviewElement.MouseWheel -= OnPreviewMouseWheel;

            Timeline.ClipActivated -= OnTimelineClipActivated;
            ViewModel.PreviewInvalidated -= OnPreviewInvalidated;
            ViewModel.PreviewRenderer.FrameReady -= OnPreviewFrameReady;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            Loaded -= OnWindowLoaded;
            ViewModel.Dispose();
        }
    }
}
