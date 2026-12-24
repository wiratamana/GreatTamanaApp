using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SkiaSharp;

namespace GTA.Gemini.ImageGen;

/// <summary>
/// Interactive preview window for an in-memory WebP q90 generated image.
/// Features:
///   - Mouse wheel zoom (anchored at cursor position)
///   - Left-click drag to pan camera
///   - Save button (defaults to .webp writing the exact in-memory WebP q90 bytes; also offers PNG/JPEG)
///   - Ctrl+C (and Copy button) to place the image onto the Windows clipboard
/// </summary>
public sealed class ImagePreviewWindow : Window
{
    private const double MinZoom    = 0.05;
    private const double MaxZoom    = 20.0;
    private const double ZoomFactor = 1.15;

    private readonly EncodedWebpImage _webp;
    private readonly string           _prompt;
    private readonly Bitmap           _bitmap;

    private readonly Border             _viewport;
    private readonly Image              _imageControl;
    private readonly ScaleTransform     _scaleTransform;
    private readonly TranslateTransform _translateTransform;
    private readonly TextBlock          _zoomLabel;
    private readonly TextBlock          _feedbackLabel;

    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool   _initialFitDone;

    private bool  _isDragging;
    private Point _dragStartPointer;
    private double _dragStartPanX;
    private double _dragStartPanY;

    private DispatcherTimer? _feedbackClearTimer;

    public ImagePreviewWindow(EncodedWebpImage webpImage, string prompt, double elapsedSeconds = 0)
    {
        _webp   = webpImage;
        _prompt = prompt;
        _bitmap = WebpImageConverter.CreateAvaloniaBitmap(webpImage.WebpBytes);

        Title                 = $"🖼  Image Preview — {webpImage.Width}×{webpImage.Height} WebP q{webpImage.Quality}";
        Width                 = 960;
        Height                = 820;
        MinWidth              = 540;
        MinHeight             = 460;
        Background            = ImageGenTheme.BgMain;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        CanResize             = true;

        // ── Top Toolbar ────────────────────────────────────────────────────────
        var toolbar = new Border
        {
            Background      = ImageGenTheme.BgSurface,
            BorderBrush     = ImageGenTheme.ColDivider,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding         = new Thickness(12, 8, 12, 8),
        };

        var toolbarGrid = new Grid();
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var zoomOutBtn = MakeToolButton("−", "Zoom out (-)");
        zoomOutBtn.Click += (_, _) => ZoomAroundViewportCenter(1.0 / ZoomFactor);

        _zoomLabel = new TextBlock
        {
            Text                = "100%",
            FontSize            = 12,
            FontWeight          = FontWeight.SemiBold,
            Foreground          = ImageGenTheme.ColText,
            MinWidth            = 52,
            TextAlignment       = TextAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };

        var zoomInBtn = MakeToolButton("+", "Zoom in (+)");
        zoomInBtn.Click += (_, _) => ZoomAroundViewportCenter(ZoomFactor);

        var fitBtn = MakeToolButton("Fit", "Fit image to window (0)");
        fitBtn.Click += (_, _) => FitToViewport();

        var actualBtn = MakeToolButton("100%", "Actual 1:1 pixel size (1)");
        actualBtn.Click += (_, _) => SetZoomCentered(1.0);

        var leftControls = new StackPanel
        {
            Orientation       = Orientation.Horizontal,
            Spacing           = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        leftControls.Children.Add(zoomOutBtn);
        leftControls.Children.Add(_zoomLabel);
        leftControls.Children.Add(zoomInBtn);
        leftControls.Children.Add(fitBtn);
        leftControls.Children.Add(actualBtn);
        Grid.SetColumn(leftControls, 0);
        toolbarGrid.Children.Add(leftControls);

        var copyBtn = new Button
        {
            Content = "📋  Copy (Ctrl+C)",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(12, 6, 12, 6),
        };
        ImageGenTheme.StyleButton(copyBtn, ImageGenTheme.BgCard, ImageGenTheme.ColText,
            hoverBackground: ImageGenTheme.BgHoverItem, pressedBackground: ImageGenTheme.BgActiveItem,
            borderBrush: ImageGenTheme.ColDivider);
        copyBtn.Click += (_, _) => CopyToClipboard();

        var saveBtn = new Button
        {
            Content    = "💾  Save...",
            FontSize   = 12,
            FontWeight = FontWeight.SemiBold,
            Padding    = new Thickness(14, 6, 14, 6),
        };
        ImageGenTheme.StyleButton(saveBtn, ImageGenTheme.ColAccent, Brushes.White);
        ToolTip.SetTip(saveBtn, "Save image to disk (Ctrl+S)");
        saveBtn.Click += async (_, _) => await SaveToFileAsync();

        var rightControls = new StackPanel
        {
            Orientation       = Orientation.Horizontal,
            Spacing           = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightControls.Children.Add(copyBtn);
        rightControls.Children.Add(saveBtn);
        Grid.SetColumn(rightControls, 2);
        toolbarGrid.Children.Add(rightControls);

        toolbar.Child = toolbarGrid;
        DockPanel.SetDock(toolbar, Dock.Top);

        // ── Bottom Status Bar ──────────────────────────────────────────────────
        var statusBar = new Border
        {
            Background      = ImageGenTheme.BgSurface,
            BorderBrush     = ImageGenTheme.ColDivider,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding         = new Thickness(14, 7, 14, 7),
        };

        var statusGrid = new Grid();
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        string timingPart = elapsedSeconds > 0 ? $"  •  {elapsedSeconds:F1}s" : "";
        var infoLabel = new TextBlock
        {
            Text = $"{webpImage.Width}×{webpImage.Height} px  •  WebP q{webpImage.Quality}  •  " +
                   $"{webpImage.WebpBytes.Length / 1024.0:F1} KB (raw {webpImage.OriginalBytesLength / 1024.0:F1} KB)" +
                   $"{timingPart}  •  Scroll: Zoom  •  Left-drag: Pan  •  Ctrl+C: Copy",
            FontSize          = 11,
            Foreground        = ImageGenTheme.ColMuted,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming      = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(infoLabel, 0);
        statusGrid.Children.Add(infoLabel);

        _feedbackLabel = new TextBlock
        {
            Text              = "",
            FontSize          = 11,
            FontWeight        = FontWeight.SemiBold,
            Foreground        = ImageGenTheme.ColSuccess,
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(12, 0, 0, 0),
        };
        Grid.SetColumn(_feedbackLabel, 1);
        statusGrid.Children.Add(_feedbackLabel);

        statusBar.Child = statusGrid;
        DockPanel.SetDock(statusBar, Dock.Bottom);

        // ── Interactive Pan / Zoom Viewport ────────────────────────────────────
        _scaleTransform     = new ScaleTransform(1.0, 1.0);
        _translateTransform = new TranslateTransform(0.0, 0.0);

        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(_scaleTransform);
        transformGroup.Children.Add(_translateTransform);

        _imageControl = new Image
        {
            Source                = _bitmap,
            Width                 = webpImage.Width,
            Height                = webpImage.Height,
            Stretch               = Stretch.Fill,
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute),
            RenderTransform       = transformGroup,
            IsHitTestVisible      = false,
        };
        RenderOptions.SetBitmapInterpolationMode(_imageControl, BitmapInterpolationMode.HighQuality);

        var canvas = new Canvas
        {
            Background       = Brushes.Transparent,
            IsHitTestVisible = false,
        };
        canvas.Children.Add(_imageControl);

        _viewport = new Border
        {
            Background   = ImageGenTheme.BgCanvas,
            ClipToBounds = true,
            Focusable    = true,
            Cursor       = new Cursor(StandardCursorType.Hand),
            Child        = canvas,
        };

        // Right-click menu on viewport for convenience
        var ctxCopy = new MenuItem { Header = "📋  Copy Image (Ctrl+C)" };
        ctxCopy.Click += (_, _) => CopyToClipboard();
        var ctxSave = new MenuItem { Header = "💾  Save Image... (Ctrl+S)" };
        ctxSave.Click += async (_, _) => await SaveToFileAsync();
        var ctxFit = new MenuItem { Header = "🔍  Fit to Window" };
        ctxFit.Click += (_, _) => FitToViewport();
        var ctx100 = new MenuItem { Header = "1:1  Actual Size (100%)" };
        ctx100.Click += (_, _) => SetZoomCentered(1.0);

        var ctxMenu = new ContextMenu();
        ctxMenu.Items.Add(ctxCopy);
        ctxMenu.Items.Add(ctxSave);
        ctxMenu.Items.Add(new Separator());
        ctxMenu.Items.Add(ctxFit);
        ctxMenu.Items.Add(ctx100);
        _viewport.ContextMenu = ctxMenu;

        _viewport.PointerWheelChanged += OnViewportPointerWheel;
        _viewport.PointerPressed      += OnViewportPointerPressed;
        _viewport.PointerMoved        += OnViewportPointerMoved;
        _viewport.PointerReleased     += OnViewportPointerReleased;
        _viewport.PointerCaptureLost  += OnViewportPointerCaptureLost;
        _viewport.DoubleTapped        += (_, _) => FitToViewport();
        _viewport.PropertyChanged     += OnViewportPropertyChanged;

        // Tunnel key handler so Ctrl+C / Ctrl+S work regardless of which control has focus.
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        var root = new DockPanel { LastChildFill = true };
        root.Children.Add(toolbar);
        root.Children.Add(statusBar);
        root.Children.Add(_viewport);
        Content = root;

        Opened += (_, _) =>
        {
            _viewport.Focus();
            Dispatcher.UIThread.Post(() =>
            {
                if (!_initialFitDone && _viewport.Bounds.Width > 1 && _viewport.Bounds.Height > 1)
                {
                    _initialFitDone = true;
                    FitToViewport();
                }
            }, DispatcherPriority.Loaded);
        };

        Closed += (_, _) =>
        {
            _feedbackClearTimer?.Stop();
            _imageControl.Source = null;
            _bitmap.Dispose();
        };
    }

    // ── Viewport Pan & Zoom ────────────────────────────────────────────────────

    private void OnViewportPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty && !_initialFitDone &&
            _viewport.Bounds.Width > 1 && _viewport.Bounds.Height > 1)
        {
            _initialFitDone = true;
            FitToViewport();
        }
    }

    private void OnViewportPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < 1e-6) return;

        Point anchor = e.GetPosition(_viewport);
        double factor = Math.Pow(ZoomFactor, e.Delta.Y);
        ZoomAroundPoint(anchor, factor);
        e.Handled = true;
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewport.Focus();
        PointerPoint pt = e.GetCurrentPoint(_viewport);
        if (pt.Properties.IsLeftButtonPressed)
        {
            _isDragging       = true;
            _dragStartPointer = pt.Position;
            _dragStartPanX    = _panX;
            _dragStartPanY    = _panY;
            _viewport.Cursor  = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(_viewport);
            e.Handled = true;
        }
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDragging) return;

        Point pos = e.GetPosition(_viewport);
        _panX = _dragStartPanX + (pos.X - _dragStartPointer.X);
        _panY = _dragStartPanY + (pos.Y - _dragStartPointer.Y);
        ApplyTransform();
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragging) return;
        EndDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging      = false;
        _viewport.Cursor = new Cursor(StandardCursorType.Hand);
    }

    private void EndDrag(IPointer pointer)
    {
        _isDragging      = false;
        _viewport.Cursor = new Cursor(StandardCursorType.Hand);
        if (pointer.Captured == _viewport)
            pointer.Capture(null);
    }

    private void ZoomAroundViewportCenter(double factor)
    {
        var center = new Point(_viewport.Bounds.Width * 0.5, _viewport.Bounds.Height * 0.5);
        ZoomAroundPoint(center, factor);
    }

    private void ZoomAroundPoint(Point anchor, double factor)
    {
        double oldZoom = _zoom;
        double newZoom = Math.Clamp(oldZoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - oldZoom) < 1e-9) return;

        // Keep the image pixel currently under 'anchor' fixed on screen.
        double imgX = (anchor.X - _panX) / oldZoom;
        double imgY = (anchor.Y - _panY) / oldZoom;

        _zoom = newZoom;
        _panX = anchor.X - imgX * newZoom;
        _panY = anchor.Y - imgY * newZoom;
        ApplyTransform();
    }

    private void FitToViewport()
    {
        double vw = _viewport.Bounds.Width;
        double vh = _viewport.Bounds.Height;
        if (vw <= 1 || vh <= 1 || _webp.Width <= 0 || _webp.Height <= 0) return;

        const double margin = 24.0;
        double availW = Math.Max(32, vw - margin * 2);
        double availH = Math.Max(32, vh - margin * 2);

        double fitZoom = Math.Min(availW / _webp.Width, availH / _webp.Height);
        fitZoom = Math.Clamp(fitZoom, MinZoom, 1.0); // don't upscale tiny images past 100% by default
        SetZoomCentered(fitZoom);
    }

    private void SetZoomCentered(double zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        double vw = _viewport.Bounds.Width;
        double vh = _viewport.Bounds.Height;
        _panX = (vw - _webp.Width  * _zoom) * 0.5;
        _panY = (vh - _webp.Height * _zoom) * 0.5;
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        _scaleTransform.ScaleX = _zoom;
        _scaleTransform.ScaleY = _zoom;
        _translateTransform.X  = _panX;
        _translateTransform.Y  = _panY;
        _zoomLabel.Text        = $"{Math.Round(_zoom * 100)}%";
    }

    // ── Keyboard Shortcuts ─────────────────────────────────────────────────────

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && e.Key == Key.C)
        {
            CopyToClipboard();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.S)
        {
            _ = SaveToFileAsync();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.D0 or Key.NumPad0)
        {
            FitToViewport();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.D1 or Key.NumPad1)
        {
            SetZoomCentered(1.0);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.OemPlus or Key.Add)
        {
            ZoomAroundViewportCenter(ZoomFactor);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.OemMinus or Key.Subtract)
        {
            ZoomAroundViewportCenter(1.0 / ZoomFactor);
            e.Handled = true;
        }
    }

    // ── Copy & Save ────────────────────────────────────────────────────────────

    private void CopyToClipboard()
    {
        try
        {
            IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            bool ok = WinClipboardImage.CopyImageToClipboard(_webp.WebpBytes, hwnd);
            ShowFeedback(ok ? "✅ Copied to clipboard!" : "⚠ Clipboard busy — try again.", !ok);
        }
        catch (Exception ex)
        {
            ShowFeedback($"⚠ Copy failed: {ex.Message}", isError: true);
        }
    }

    private async Task SaveToFileAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null) return;

        IStorageFile? file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title             = "Save Generated Image",
            SuggestedFileName = BuildSuggestedFileName(_prompt),
            DefaultExtension  = "webp",
            ShowOverwritePrompt = true,
            FileTypeChoices   = new[]
            {
                new FilePickerFileType("WebP Image (q90)")
                {
                    Patterns = new[] { "*.webp" },
                },
                new FilePickerFileType("PNG Image")
                {
                    Patterns = new[] { "*.png" },
                },
                new FilePickerFileType("JPEG Image")
                {
                    Patterns = new[] { "*.jpg", "*.jpeg" },
                },
            },
        });

        if (file == null) return;

        try
        {
            string ext = Path.GetExtension(file.Name).ToLowerInvariant();
            byte[] bytesToWrite = ext switch
            {
                ".png"            => WebpImageConverter.EncodeAs(_webp.WebpBytes, SKEncodedImageFormat.Png,  100),
                ".jpg" or ".jpeg" => WebpImageConverter.EncodeAs(_webp.WebpBytes, SKEncodedImageFormat.Jpeg, 92),
                _                 => _webp.WebpBytes, // exact in-memory WebP q90 bytes
            };

            await using Stream stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(bytesToWrite);
            await stream.FlushAsync();

            ShowFeedback($"💾 Saved: {file.Name} ({bytesToWrite.Length / 1024.0:F1} KB)");
        }
        catch (Exception ex)
        {
            ShowFeedback($"⚠ Save failed: {ex.Message}", isError: true);
        }
    }

    private void ShowFeedback(string message, bool isError = false)
    {
        _feedbackLabel.Text       = message;
        _feedbackLabel.Foreground = isError ? ImageGenTheme.ColErrorText : ImageGenTheme.ColSuccess;

        _feedbackClearTimer?.Stop();
        _feedbackClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _feedbackClearTimer.Tick += (_, _) =>
        {
            _feedbackClearTimer.Stop();
            _feedbackLabel.Text = "";
        };
        _feedbackClearTimer.Start();
    }

    private static string BuildSuggestedFileName(string prompt)
    {
        string slug = Regex.Replace(prompt.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        if (slug.Length > 36) slug = slug[..36].TrimEnd('_');
        if (string.IsNullOrEmpty(slug)) slug = "generated_image";
        return $"{slug}_{DateTime.Now:yyyyMMdd_HHmmss}.webp";
    }

    private static Button MakeToolButton(string text, string tooltip)
    {
        var btn = new Button
        {
            Content    = text,
            FontSize   = 12,
            FontWeight = FontWeight.SemiBold,
            Padding    = new Thickness(10, 5, 10, 5),
            MinWidth   = 32,
        };
        ImageGenTheme.StyleButton(btn, ImageGenTheme.BgCard, ImageGenTheme.ColText,
            hoverBackground: ImageGenTheme.BgHoverItem, pressedBackground: ImageGenTheme.BgActiveItem,
            borderBrush: ImageGenTheme.ColDivider);
        ToolTip.SetTip(btn, tooltip);
        return btn;
    }
}
