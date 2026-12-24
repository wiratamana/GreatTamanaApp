using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace GTA.Gemini.ImageGen;

/// <summary>
/// Gemini Image Generation window:
///   - Unchangeable Model: nano banana 3 (gemini-nano-banana-3)
///   - Unchangeable Aspect Ratio: 1x1 (1:1)
///   - Multi-file Reference Images (each auto-converted in memory to WebP q80 on add)
///   - Prompt text field
///   - Generate button -> in-memory WebP q90 -> opens ImagePreviewWindow
/// </summary>
public sealed class ImageGenWindow : Window
{
    private sealed class ReferenceEntry : IDisposable
    {
        public required ReferenceImagePayload Payload { get; init; }
        public required Bitmap                Thumb   { get; init; }

        public void Dispose() => Thumb.Dispose();
    }

    private readonly List<ReferenceEntry> _references = new();

    private readonly WrapPanel _refCardsPanel;
    private readonly TextBlock _refEmptyHint;
    private readonly TextBlock _refSummaryLabel;
    private readonly Button    _addRefBtn;
    private readonly Button    _clearRefBtn;
    private readonly TextBox   _promptBox;
    private readonly TextBlock _statusLabel;
    private readonly Button    _generateBtn;

    private CancellationTokenSource? _genCts;
    private DispatcherTimer?         _elapsedTimer;
    private Stopwatch?               _genStopwatch;
    private bool                     _isBusy;

    public ImageGenWindow()
    {
        Title                 = "🎨  Generate Image";
        Width                 = 660;
        Height                = 700;
        MinWidth              = 500;
        MinHeight             = 540;
        Background            = ImageGenTheme.BgMain;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        CanResize             = true;

        // ── Header ─────────────────────────────────────────────────────────────
        var titleBlock = new TextBlock
        {
            Text       = "Generate Image",
            FontSize   = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ImageGenTheme.ColText,
        };
        var subtitleBlock = new TextBlock
        {
            Text       = "Generates an image in memory (no disk write), converts to WebP q90, and opens Preview.",
            FontSize   = 11,
            Foreground = ImageGenTheme.ColMuted,
            Margin     = new Thickness(0, 4, 0, 0),
        };
        var header = new StackPanel { Margin = new Thickness(20, 18, 20, 12) };
        header.Children.Add(titleBlock);
        header.Children.Add(subtitleBlock);
        DockPanel.SetDock(header, Dock.Top);

        // ── Fixed Settings Row (Model + Aspect Ratio, both unchangeable) ───────
        var settingsGrid = new Grid { Margin = new Thickness(20, 0, 20, 14) };
        settingsGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        settingsGrid.ColumnDefinitions.Add(new ColumnDefinition(14, GridUnitType.Pixel));
        settingsGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var modelCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize            = 13,
        };
        modelCombo.Items.Add($"🔒  {GeminiImageClient.ModelDisplayName}");
        modelCombo.SelectedIndex = 0;
        ImageGenTheme.StyleLockedComboBox(modelCombo);
        ToolTip.SetTip(modelCombo, $"Fixed model: {GeminiImageClient.ModelId} (cannot be changed)");

        var modelBox = new StackPanel { Spacing = 5 };
        modelBox.Children.Add(MakeSectionLabel("MODEL (LOCKED)"));
        modelBox.Children.Add(modelCombo);
        Grid.SetColumn(modelBox, 0);
        settingsGrid.Children.Add(modelBox);

        var aspectCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize            = 13,
        };
        aspectCombo.Items.Add($"🔒  {GeminiImageClient.AspectRatioDisplay}");
        aspectCombo.SelectedIndex = 0;
        ImageGenTheme.StyleLockedComboBox(aspectCombo);
        ToolTip.SetTip(aspectCombo, $"Fixed aspect ratio: {GeminiImageClient.AspectRatioApi} ({GeminiImageClient.ImageSize}, cannot be changed)");

        var aspectBox = new StackPanel { Spacing = 5 };
        aspectBox.Children.Add(MakeSectionLabel("ASPECT RATIO (LOCKED)"));
        aspectBox.Children.Add(aspectCombo);
        Grid.SetColumn(aspectBox, 2);
        settingsGrid.Children.Add(aspectBox);

        DockPanel.SetDock(settingsGrid, Dock.Top);

        // ── Reference Images Section (Multi-file, auto WebP q80) ───────────────
        var refHeaderGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        refHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        refHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var refLabelStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        refLabelStack.Children.Add(MakeSectionLabel("REFERENCE IMAGES"));
        _refSummaryLabel = new TextBlock
        {
            Text              = "Auto-converted to WebP q80",
            FontSize          = 10,
            Foreground        = ImageGenTheme.ColMuted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        refLabelStack.Children.Add(_refSummaryLabel);
        Grid.SetColumn(refLabelStack, 0);
        refHeaderGrid.Children.Add(refLabelStack);

        _addRefBtn = new Button
        {
            Content    = "+  Add Reference Images...",
            FontSize   = 11,
            FontWeight = FontWeight.SemiBold,
            Padding    = new Thickness(10, 5, 10, 5),
        };
        ImageGenTheme.StyleButton(_addRefBtn, ImageGenTheme.ColTeal, Brushes.White);
        ToolTip.SetTip(_addRefBtn, "Pick one or more reference images (converted to WebP q80 in memory)");
        _addRefBtn.Click += async (_, _) => await PickReferenceImagesAsync();

        _clearRefBtn = new Button
        {
            Content    = "Clear",
            FontSize   = 11,
            FontWeight = FontWeight.SemiBold,
            Padding    = new Thickness(10, 5, 10, 5),
            IsVisible  = false,
        };
        ImageGenTheme.StyleButton(_clearRefBtn, ImageGenTheme.BgCard, ImageGenTheme.ColText,
            hoverBackground: ImageGenTheme.BgHoverItem, pressedBackground: ImageGenTheme.BgActiveItem,
            borderBrush: ImageGenTheme.ColDivider);
        _clearRefBtn.Click += (_, _) => ClearAllReferences();

        var refBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        refBtns.Children.Add(_addRefBtn);
        refBtns.Children.Add(_clearRefBtn);
        Grid.SetColumn(refBtns, 1);
        refHeaderGrid.Children.Add(refBtns);

        _refCardsPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
        };

        _refEmptyHint = new TextBlock
        {
            Text              = "No reference images added (optional). Click '+ Add Reference Images...' or drop image files here.",
            FontSize          = 11,
            Foreground        = ImageGenTheme.ColMuted,
            TextWrapping      = TextWrapping.Wrap,
            Margin            = new Thickness(4, 10, 4, 10),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var refContentStack = new StackPanel();
        refContentStack.Children.Add(_refEmptyHint);
        refContentStack.Children.Add(_refCardsPanel);

        var refScroll = new ScrollViewer
        {
            Content                       = refContentStack,
            MaxHeight                     = 160,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
        };

        var refBorder = new Border
        {
            Background      = ImageGenTheme.BgInput,
            BorderBrush     = ImageGenTheme.ColDivider,
            BorderThickness = new Thickness(1),
            CornerRadius    = new CornerRadius(8),
            Padding         = new Thickness(8, 6, 8, 6),
            MinHeight       = 64,
            Child           = refScroll,
        };

        // Allow drag-and-drop of image files into the reference image box too.
        DragDrop.SetAllowDrop(refBorder, true);
        refBorder.AddHandler(DragDrop.DragOverEvent, OnRefDragOver);
        refBorder.AddHandler(DragDrop.DropEvent, OnRefDrop);

        var refSection = new StackPanel { Margin = new Thickness(20, 0, 20, 14) };
        refSection.Children.Add(refHeaderGrid);
        refSection.Children.Add(refBorder);
        DockPanel.SetDock(refSection, Dock.Top);

        // ── Footer (Status + Generate Button) ──────────────────────────────────
        var footer = new Border
        {
            Background      = ImageGenTheme.BgSurface,
            BorderBrush     = ImageGenTheme.ColDivider,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding         = new Thickness(20, 12, 20, 12),
        };

        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        _statusLabel = new TextBlock
        {
            Text              = "Ready.",
            FontSize          = 12,
            Foreground        = ImageGenTheme.ColMuted,
            TextWrapping      = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(0, 0, 12, 0),
        };
        Grid.SetColumn(_statusLabel, 0);
        footerGrid.Children.Add(_statusLabel);

        _generateBtn = new Button
        {
            Content                    = "🎨  Generate Image",
            FontSize                   = 13,
            FontWeight                 = FontWeight.SemiBold,
            Padding                    = new Thickness(18, 9, 18, 9),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            MinWidth                   = 160,
        };
        ImageGenTheme.StyleButton(_generateBtn, ImageGenTheme.ColAccent, Brushes.White);
        _generateBtn.Click += async (_, _) => await OnGenerateOrCancelClickedAsync();
        Grid.SetColumn(_generateBtn, 1);
        footerGrid.Children.Add(_generateBtn);

        footer.Child = footerGrid;
        DockPanel.SetDock(footer, Dock.Bottom);

        // ── Prompt Section (fills remaining center area) ───────────────────────
        var promptHeader = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        promptHeader.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        promptHeader.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var promptLabel = MakeSectionLabel("PROMPT");
        Grid.SetColumn(promptLabel, 0);
        promptHeader.Children.Add(promptLabel);

        var shortcutHint = new TextBlock
        {
            Text       = "Ctrl+Enter to generate",
            FontSize   = 10,
            Foreground = ImageGenTheme.ColMuted,
        };
        Grid.SetColumn(shortcutHint, 1);
        promptHeader.Children.Add(shortcutHint);

        _promptBox = new TextBox
        {
            AcceptsReturn               = true,
            TextWrapping                = TextWrapping.Wrap,
            Watermark                   = "Describe the image you want to generate...",
            FontSize                    = 13,
            Padding                     = new Thickness(12, 10, 12, 10),
            VerticalContentAlignment    = VerticalAlignment.Top,
            HorizontalAlignment         = HorizontalAlignment.Stretch,
            VerticalAlignment           = VerticalAlignment.Stretch,
        };
        ImageGenTheme.StyleTextBox(_promptBox);
        _promptBox.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);

        var promptDock = new DockPanel
        {
            LastChildFill = true,
            Margin        = new Thickness(20, 0, 20, 16),
        };
        DockPanel.SetDock(promptHeader, Dock.Top);
        promptDock.Children.Add(promptHeader);
        promptDock.Children.Add(_promptBox);

        // ── Root Layout ────────────────────────────────────────────────────────
        var root = new DockPanel { LastChildFill = true };
        root.Children.Add(header);
        root.Children.Add(settingsGrid);
        root.Children.Add(refSection);
        root.Children.Add(footer);
        root.Children.Add(promptDock);
        Content = root;

        Opened += (_, _) => _promptBox.Focus();
        Closed += (_, _) =>
        {
            _genCts?.Cancel();
            _genCts?.Dispose();
            _elapsedTimer?.Stop();
            ClearAllReferences();
        };
    }

    // ── Reference Image Handling (Always convert to WebP q80 in memory) ────────

    private async Task PickReferenceImagesAsync()
    {
        if (_isBusy) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null) return;

        IReadOnlyList<IStorageFile> picked = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Add Reference Images (converted to WebP q80)",
            AllowMultiple  = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Images")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif" },
                },
                new FilePickerFileType("All files")
                {
                    Patterns = new[] { "*.*" },
                },
            },
        });

        if (picked.Count == 0) return;

        var paths = new List<string>(picked.Count);
        foreach (IStorageFile f in picked)
        {
            string? local = f.TryGetLocalPath();
            if (!string.IsNullOrEmpty(local) && File.Exists(local))
                paths.Add(local);
        }

        await AddReferenceFilesAsync(paths);
    }

    private void OnRefDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = (!_isBusy && e.DataTransfer.Contains(DataFormat.File))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnRefDrop(object? sender, DragEventArgs e)
    {
        if (_isBusy) return;
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        if (items == null) return;

        var paths = new List<string>();
        foreach (IStorageItem item in items)
        {
            string? local = item.TryGetLocalPath();
            if (!string.IsNullOrEmpty(local) && File.Exists(local))
                paths.Add(local);
        }

        if (paths.Count > 0)
            await AddReferenceFilesAsync(paths);
    }

    private async Task AddReferenceFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;

        SetStatus($"Converting {filePaths.Count} reference image(s) to WebP q{GeminiImageClient.ReferenceWebpQuality}…", isError: false);
        _addRefBtn.IsEnabled = false;

        int added = 0;
        var failures = new List<string>();

        try
        {
            var converted = await Task.Run(() =>
            {
                var okList = new List<ReferenceImagePayload>();
                foreach (string path in filePaths)
                {
                    try
                    {
                        EncodedWebpImage enc = WebpImageConverter.ConvertFileToWebp(path, GeminiImageClient.ReferenceWebpQuality);
                        okList.Add(new ReferenceImagePayload(
                            FileName:            Path.GetFileName(path),
                            WebpBytes:           enc.WebpBytes,
                            Width:               enc.Width,
                            Height:              enc.Height,
                            OriginalBytesLength: enc.OriginalBytesLength));
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                    }
                }
                return okList;
            });

            foreach (ReferenceImagePayload payload in converted)
            {
                Bitmap thumb = WebpImageConverter.CreateAvaloniaBitmap(payload.WebpBytes);
                _references.Add(new ReferenceEntry { Payload = payload, Thumb = thumb });
                added++;
            }

            RefreshReferenceCards();

            if (failures.Count > 0)
            {
                SetStatus($"Added {added} ref(s) as WebP q{GeminiImageClient.ReferenceWebpQuality}. Failed: {string.Join("; ", failures)}", isError: true);
            }
            else
            {
                SetStatus($"Added {added} reference image(s) converted to WebP q{GeminiImageClient.ReferenceWebpQuality}.", isError: false);
            }
        }
        finally
        {
            _addRefBtn.IsEnabled = !_isBusy;
        }
    }

    private void RemoveReference(ReferenceEntry entry)
    {
        if (_references.Remove(entry))
        {
            entry.Dispose();
            RefreshReferenceCards();
        }
    }

    private void ClearAllReferences()
    {
        foreach (ReferenceEntry entry in _references)
            entry.Dispose();
        _references.Clear();
        RefreshReferenceCards();
    }

    private void RefreshReferenceCards()
    {
        _refCardsPanel.Children.Clear();

        foreach (ReferenceEntry entry in _references)
        {
            ReferenceEntry captured = entry;
            ReferenceImagePayload p = entry.Payload;

            var thumbImg = new Image
            {
                Source            = entry.Thumb,
                Width             = 44,
                Height            = 44,
                Stretch           = Stretch.UniformToFill,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var thumbClip = new Border
            {
                Width           = 44,
                Height          = 44,
                CornerRadius    = new CornerRadius(5),
                ClipToBounds    = true,
                Background      = ImageGenTheme.BgCanvas,
                Child           = thumbImg,
            };

            var nameText = new TextBlock
            {
                Text         = p.FileName,
                FontSize     = 11,
                FontWeight   = FontWeight.SemiBold,
                Foreground   = ImageGenTheme.ColText,
                MaxWidth     = 155,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var sizeText = new TextBlock
            {
                Text       = $"{p.OriginalBytesLength / 1024.0:F0} KB → {p.WebpBytes.Length / 1024.0:F0} KB WebP q80 ({p.Width}×{p.Height})",
                FontSize   = 10,
                Foreground = ImageGenTheme.ColMuted,
            };

            var infoStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing           = 2,
                Margin            = new Thickness(8, 0, 6, 0),
            };
            infoStack.Children.Add(nameText);
            infoStack.Children.Add(sizeText);

            var removeBtn = new Button
            {
                Content           = "✕",
                FontSize          = 10,
                Padding           = new Thickness(5, 2, 5, 2),
                VerticalAlignment = VerticalAlignment.Top,
                IsEnabled         = !_isBusy,
            };
            ImageGenTheme.StyleButton(removeBtn, Brushes.Transparent, ImageGenTheme.ColMuted,
                hoverBackground: ImageGenTheme.BgHoverItem, pressedBackground: ImageGenTheme.BgActiveItem);
            ToolTip.SetTip(removeBtn, "Remove reference image");
            removeBtn.Click += (_, _) => RemoveReference(captured);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(thumbClip);
            row.Children.Add(infoStack);
            row.Children.Add(removeBtn);

            var card = new Border
            {
                Background      = ImageGenTheme.BgCard,
                BorderBrush     = ImageGenTheme.ColDivider,
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(6),
                Padding         = new Thickness(6, 5, 6, 5),
                Margin          = new Thickness(0, 3, 6, 3),
                Child           = row,
            };

            _refCardsPanel.Children.Add(card);
        }

        bool hasRefs = _references.Count > 0;
        _refEmptyHint.IsVisible = !hasRefs;
        _clearRefBtn.IsVisible  = hasRefs;

        if (hasRefs)
        {
            long totalOrig = 0;
            long totalWebp = 0;
            foreach (ReferenceEntry e in _references)
            {
                totalOrig += e.Payload.OriginalBytesLength;
                totalWebp += e.Payload.WebpBytes.Length;
            }
            _refSummaryLabel.Text = $"{_references.Count} file(s) • {totalOrig / 1024.0:F0} KB → {totalWebp / 1024.0:F0} KB WebP q80";
        }
        else
        {
            _refSummaryLabel.Text = "Auto-converted to WebP q80";
        }
    }

    // ── Generate / Cancel Flow ─────────────────────────────────────────────────

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            if (!_isBusy)
                _ = OnGenerateOrCancelClickedAsync();
        }
    }

    private async Task OnGenerateOrCancelClickedAsync()
    {
        if (_isBusy)
        {
            _genCts?.Cancel();
            return;
        }

        string prompt = (_promptBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            SetStatus("Please enter a prompt first.", isError: true);
            _promptBox.Focus();
            return;
        }

        List<ReferenceImagePayload> refSnapshot = _references.Select(r => r.Payload).ToList();

        SetBusy(true);
        _genCts       = new CancellationTokenSource();
        _genStopwatch = Stopwatch.StartNew();

        _elapsedTimer?.Stop();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_genStopwatch != null)
            {
                string refInfo = refSnapshot.Count > 0 ? $" + {refSnapshot.Count} WebP q80 ref(s)" : "";
                SetStatus($"⏳ Generating with {GeminiImageClient.ModelDisplayName}{refInfo}… {_genStopwatch.Elapsed.TotalSeconds:F1}s", isError: false);
            }
        };
        _elapsedTimer.Start();

        try
        {
            ImageGenResult result = await GeminiImageClient.GenerateAsync(prompt, refSnapshot, _genCts.Token);

            _elapsedTimer.Stop();
            _genStopwatch.Stop();

            if (!result.Success || result.WebpImage == null)
            {
                SetStatus($"❌ {result.Error ?? "Unknown generation error."}", isError: true);
                return;
            }

            EncodedWebpImage webp = result.WebpImage;
            SetStatus(
                $"✅ Generated {webp.Width}×{webp.Height} WebP q{webp.Quality} " +
                $"({webp.WebpBytes.Length / 1024.0:F1} KB, raw {webp.OriginalBytesLength / 1024.0:F1} KB) in {result.ElapsedSeconds:F1}s",
                isError: false,
                isSuccess: true);

            // Open a new Preview window displaying the in-memory WebP q90 image (never written to disk).
            var preview = new ImagePreviewWindow(webp, prompt, result.ElapsedSeconds);
            preview.Show();
        }
        catch (Exception ex)
        {
            _elapsedTimer?.Stop();
            SetStatus($"❌ Unexpected error: {ex.Message}", isError: true);
        }
        finally
        {
            _genCts?.Dispose();
            _genCts = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy                = busy;
        _addRefBtn.IsEnabled   = !busy;
        _clearRefBtn.IsEnabled = !busy;
        _promptBox.IsEnabled   = !busy;

        if (busy)
        {
            _generateBtn.Content = "⏹  Cancel";
            ImageGenTheme.StyleButton(_generateBtn, ImageGenTheme.ColDanger, Brushes.White);
        }
        else
        {
            _generateBtn.Content = "🎨  Generate Image";
            ImageGenTheme.StyleButton(_generateBtn, ImageGenTheme.ColAccent, Brushes.White);
        }

        RefreshReferenceCards();
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _statusLabel.Text       = text;
        _statusLabel.Foreground = isError
            ? ImageGenTheme.ColErrorText
            : (isSuccess ? ImageGenTheme.ColSuccess : ImageGenTheme.ColMuted);
    }

    private static TextBlock MakeSectionLabel(string text) => new()
    {
        Text       = text,
        FontSize   = 10,
        FontWeight = FontWeight.SemiBold,
        Foreground = ImageGenTheme.ColMuted,
    };
}
