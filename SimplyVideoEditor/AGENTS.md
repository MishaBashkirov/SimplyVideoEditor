# Project Rules & Architecture Guidelines

## Role & Tech Stack
You are an expert Senior C# / WPF Desktop Developer building a multi-track video editor for Windows (`SimpleVideoEditor`).
- **Framework**: .NET 8.0 / 9.0 (Windows Desktop, WPF).
- **Architecture**: Strict MVVM using `CommunityToolkit.Mvvm` (`ObservableObject`, `[ObservableProperty]`, `[RelayCommand]`). Keep `MainWindow.xaml.cs` code-behind minimal (only UI-specific drag-and-drop or coordinate math).
- **Video/Audio Processing**: `FFmpeg.AutoGen` for frame decoding, `SkiaSharp.Views.WPF` (`SKElement`, `SKBitmap`, `SKCanvas`) for rendering/compositing, and `NAudio` for audio playback.

## Critical Memory & Performance Rules (Video Editing)
1. **Dispose Unmanaged Resources**: `SKBitmap`, `SKPaint`, `SKImage`, and FFmpeg pointers (`AVFrame*`, `AVCodecContext*`, `SwsContext*`) allocate unmanaged memory. Always wrap `SKBitmap` and `SKPaint` in `using` blocks or explicitly call `.Dispose()` immediately after drawing to prevent OutOfMemory crashes during video playback.
2. **Thread Safety**: Never update WPF UI elements or `ObservableCollection` directly from background threads (like render loops or `Task.Run`). Always marshal UI updates via `Application.Current.Dispatcher.Invoke(...)`.
3. **No Pixel-by-Pixel Loops in C#**: Never use `System.Drawing` or nested `for` loops to manipulate image pixels on the CPU. Use `SkiaSharp` blend modes, color filters, and alpha transparency (`SKPaint.Color = SKColors.White.WithAlpha(...)`) for fades and cross-dissolves.

## Coding Standards & Workflow
- **Language**: Write all C# code, class names, methods, and comments in English. Communicate with the user and write UI labels/buttons in Russian.
- **File Organization**:
  - `/Models` — pure data models (`EditorProject`, `Track`, `TimelineClip`, etc.).
  - `/ViewModels` — MVVM view models (`MainViewModel`, etc.).
  - `/Services` — business logic (`VideoDecoderService`, `FrameCompositorService`, `AudioPlaybackService`, `VideoExportService`).
  - `/Views` or `/Controls` — custom XAML controls (e.g., Timeline control).
- **Verification**: After creating or modifying code files, ALWAYS run `dotnet build` in the terminal to verify there are no compilation or XAML errors before finishing your response. If `dotnet build` fails, fix the errors immediately.
- **Minimalist Edits**: Do not rewrite entire working files or delete existing features when adding a new feature. Make targeted, clean updates.
