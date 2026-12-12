using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SkiaSharp;
using SimplyVideoEditor.Models;
using SimplyVideoEditor.ViewModels;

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

            ViewModel.PreviewInvalidated += OnPreviewInvalidated;
            Timeline.ClipActivated += OnTimelineClipActivated;
            Closed += OnWindowClosed;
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

        private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            var point = e.GetPosition(PreviewElement);
            var clip = FindTextClipAt(point);
            if (clip is null || !TryGetProjectPoint(point, false, out var projectPoint))
            {
                return;
            }

            double projectWidth = Math.Max(1, ViewModel.Project.Width);
            double projectHeight = Math.Max(1, ViewModel.Project.Height);

            ViewModel.SelectedClip = clip;
            _draggingTextClip = clip;
            _textDragOffset = new Vector(
                projectPoint.X / projectWidth - clip.PositionX,
                projectPoint.Y / projectHeight - clip.PositionY);

            PreviewElement.CaptureMouse();
            PreviewElement.Cursor = Cursors.SizeAll;
            e.Handled = true;
        }

        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            var point = e.GetPosition(PreviewElement);

            if (_draggingTextClip is not { } clip)
            {
                UpdatePreviewCursor(point);
                return;
            }

            if (!TryGetProjectPoint(point, true, out var projectPoint))
            {
                return;
            }

            double projectWidth = Math.Max(1, ViewModel.Project.Width);
            double projectHeight = Math.Max(1, ViewModel.Project.Height);

            clip.PositionX = Math.Clamp(projectPoint.X / projectWidth - _textDragOffset.X, 0.0, 1.0);
            clip.PositionY = Math.Clamp(projectPoint.Y / projectHeight - _textDragOffset.Y, 0.0, 1.0);

            PreviewElement.Cursor = Cursors.SizeAll;
            PreviewElement.InvalidateVisual();
            e.Handled = true;
        }

        private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_draggingTextClip is null)
            {
                return;
            }

            _draggingTextClip = null;

            if (PreviewElement.IsMouseCaptured)
            {
                PreviewElement.ReleaseMouseCapture();
            }

            UpdatePreviewCursor(e.GetPosition(PreviewElement));
            e.Handled = true;
        }

        private void OnPreviewMouseLeave(object sender, MouseEventArgs e)
        {
            if (_draggingTextClip is null)
            {
                PreviewElement.Cursor = Cursors.Arrow;
            }
        }

        private void OnPreviewLostMouseCapture(object sender, MouseEventArgs e)
        {
            _draggingTextClip = null;
        }

        private void UpdatePreviewCursor(Point point)
        {
            PreviewElement.Cursor = FindTextClipAt(point) is not null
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
            // above is DPI-independent. This transform is preview-only: compositing and
            // export render into their own project/export-sized bitmaps.
            canvas.Save();
            canvas.Translate(offsetX, offsetY);
            canvas.Scale(scale);

            try
            {
                ViewModel.RenderPreview(canvas);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Preview rendering failed: {ex}");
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
            PreviewElement.MouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            PreviewElement.MouseMove -= OnPreviewMouseMove;
            PreviewElement.MouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
            PreviewElement.MouseLeave -= OnPreviewMouseLeave;
            PreviewElement.LostMouseCapture -= OnPreviewLostMouseCapture;

            Timeline.ClipActivated -= OnTimelineClipActivated;
            ViewModel.PreviewInvalidated -= OnPreviewInvalidated;
            ViewModel.Dispose();
        }
    }
}
