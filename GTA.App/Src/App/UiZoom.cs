using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Win32;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// Global "Ctrl + mouse wheel" zoom of the whole UI (text, buttons, spacing), 50% - 300% of the original size.
/// Works in EVERY window of the app (main window, dialogs, plug-in windows) and in both builds.
///
/// How it works:
///  * <see cref="Install"/> is called once at startup. When a Window is loaded, its Content is wrapped:
///        Grid { LayoutTransformControl(original content), zoom overlay }
///    The scale is a LayoutTransform (not a render transform), so the layout is recalculated at the new size:
///    text wraps again and scroll bars appear when needed, like browser zoom.
///  * Ctrl + wheel is caught as a Windows message (WM_MOUSEWHEEL), before any ScrollViewer / TextBox can use the wheel.
///  * While you zoom, a small panel (slider, - / + / Reset) shows the percent. It hides by itself after
///    <see cref="HideAfter"/> without input (it stays while the mouse is over it).
///  * One zoom value for all windows. It is saved to Credentials\ui_zoom.txt (kept when the app is updated), so it survives a restart.
///
/// Limits (honest): pop-ups (drop-down lists, context menus, tool tips) live in their own native window and are NOT scaled.
/// The title bar is drawn by Windows and is not scaled. The Teams meeting window (native WebView) is left out on purpose.
/// </summary>
internal static class UiZoom
{
    public const int MinPercent     = 50;
    public const int MaxPercent     = 300;
    public const int DefaultPercent = 100;

    /// <summary>Percent change per wheel notch (and per click on - / +).</summary>
    private const int Step = 10;

    /// <summary>The panel disappears after this long without wheel / mouse input on it.</summary>
    private static readonly TimeSpan HideAfter = TimeSpan.FromSeconds(2.5);

    private const string FileName = "ui_zoom.txt";

    private static readonly ConditionalWeakTable<Window, ZoomHost> Hosts = new();
    private static bool   _installed;
    private static int    _percent = DefaultPercent;
    private static double _exact   = DefaultPercent;   // keeps small touch-pad wheel steps that are less than 1%
    private static DispatcherTimer? _saveTimer;

    private static string FilePath => Path.Combine(CredentialManager.CredentialsFolder, FileName);

    public static int Percent => _percent;

    /// <summary>Call once, after the Avalonia application exists and before the first window is shown.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;

        LoadSaved();

        // Wrap the content of every window as soon as it is loaded.
        Control.LoadedEvent.AddClassHandler<Window>((w, _) => Attach(w));
    }

    // ── Wheel ────────────────────────────────────────────────────────────────

    private const uint WM_MOUSEWHEEL = 0x020A;
    private const int  MK_CONTROL    = 0x0008;

    /// <summary>
    /// Window-message hook (Windows only, which is the only platform of this app). It sees WM_MOUSEWHEEL BEFORE Avalonia turns it
    /// into a pointer event, so a ScrollViewer / TextBox can never use the wheel while Ctrl is down.
    /// </summary>
    private static IntPtr WndProcHook(Window window, IntPtr wParam, ref bool handled)
    {
        try
        {
            long w = wParam.ToInt64();
            if ((w & MK_CONTROL) == 0) return IntPtr.Zero;
            if (!Hosts.TryGetValue(window, out ZoomHost? host)) return IntPtr.Zero;

            short delta = unchecked((short)((w >> 16) & 0xFFFF));   // 120 = one notch up
            if (delta == 0) return IntPtr.Zero;

            handled = true;   // the wheel is ours now: nothing scrolls while Ctrl is down
            _exact = Math.Clamp(_exact + (delta / 120.0) * Step, MinPercent, MaxPercent);
            SetPercent((int)Math.Round(_exact), keepExact: true);
            host.ShowPanel();
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("UiZoom wheel", ex);
        }
        return IntPtr.Zero;
    }

    // ── Zoom value ───────────────────────────────────────────────────────────

    private static void SetPercent(int percent, bool keepExact = false)
    {
        percent = Math.Clamp(percent, MinPercent, MaxPercent);
        if (!keepExact) _exact = percent;
        if (percent == _percent) return;

        _percent = percent;
        foreach (var kv in Hosts)
            kv.Value.Apply(percent);
        ScheduleSave();
    }

    private static void LoadSaved()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            string text = File.ReadAllText(FilePath).Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
            {
                _percent = Math.Clamp(p, MinPercent, MaxPercent);
                _exact   = _percent;
            }
        }
        catch { /* a bad file must never break the app: 100% is used */ }
    }

    private static void ScheduleSave()
    {
        _saveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _saveTimer!.Stop();
            try
            {
                if (_percent == DefaultPercent)
                {
                    if (File.Exists(FilePath)) File.Delete(FilePath);
                }
                else
                {
                    Directory.CreateDirectory(CredentialManager.CredentialsFolder);
                    File.WriteAllText(FilePath, _percent.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch { /* not saving the zoom is harmless */ }
        });
        _saveTimer.Stop();
        _saveTimer.Start();   // restart: only the last value is written
    }

    // ── Window wrapping ──────────────────────────────────────────────────────

    private static bool IsExcluded(Window w)
    {
        string name = w.GetType().Name;
        // Native child windows (WebView of a Teams meeting) are not part of the Avalonia layout, and toasts are tiny pop-ups.
        return name.Contains("Meeting", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Toast", StringComparison.OrdinalIgnoreCase);
    }

    private static void Attach(Window w)
    {
        try
        {
            if (Hosts.TryGetValue(w, out _) || IsExcluded(w)) return;
            if (w.Content is not Control inner) return;

            var host = new ZoomHost();
            Hosts.Add(w, host);

            w.Content = null;                 // free the content first: a control can have only one parent
            host.Scaler.Child = inner;
            w.Content = host.Root;
            host.Apply(_percent);

            Win32Properties.AddWndProcHookCallback(w, (IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                msg == WM_MOUSEWHEEL ? WndProcHook(w, wParam, ref handled) : IntPtr.Zero);
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("UiZoom attach", ex);
        }
    }

    // ── Per-window parts ─────────────────────────────────────────────────────

    private sealed class ZoomHost
    {
        public readonly Grid Root = new();
        public readonly LayoutTransformControl Scaler = new();

        private readonly Border _panel;
        private readonly TextBlock _percentText;
        private readonly Slider _slider;
        private readonly DispatcherTimer _hideTimer;
        private bool _updating;
        private bool _pointerOver;

        public ZoomHost()
        {
            _percentText = new TextBlock
            {
                Width               = 52,
                TextAlignment       = TextAlignment.Right,
                VerticalAlignment   = VerticalAlignment.Center,
                FontSize            = 14,
                FontWeight          = FontWeight.SemiBold,
                Foreground          = Brushes.White,
            };

            _slider = new Slider
            {
                Minimum           = MinPercent,
                Maximum           = MaxPercent,
                Value             = DefaultPercent,
                Width             = 220,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _slider.ValueChanged += (_, e) =>
            {
                if (_updating) return;
                SetPercent((int)Math.Round(e.NewValue));
                Poke();
            };

            var minus = MakeButton("−", 32, "Smaller (Ctrl + wheel down)");
            minus.Click += (_, _) => { SetPercent(_percent - Step); Poke(); };
            var plus = MakeButton("+", 32, "Bigger (Ctrl + wheel up)");
            plus.Click += (_, _) => { SetPercent(_percent + Step); Poke(); };
            var reset = MakeButton("Reset", 0, "Back to 100%");
            reset.Click += (_, _) => { SetPercent(DefaultPercent); Poke(); };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(new TextBlock
            {
                Text              = "🔍 Font size",
                FontSize          = 13,
                Foreground        = new SolidColorBrush(Color.FromRgb(212, 216, 234)),
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(minus);
            row.Children.Add(_slider);
            row.Children.Add(plus);
            row.Children.Add(_percentText);
            row.Children.Add(reset);

            _panel = new Border
            {
                Background          = new SolidColorBrush(Color.FromArgb(0xEE, 28, 28, 38)),
                BorderBrush         = LlmChatWindow.ColDivider,
                BorderThickness     = new Thickness(1),
                CornerRadius        = new CornerRadius(10),
                Padding             = new Thickness(14, 8, 14, 8),
                Margin              = new Thickness(0, 14, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment   = VerticalAlignment.Top,
                IsVisible           = false,
                Child               = row,
            };
            _panel.PointerEntered += (_, _) => { _pointerOver = true;  _hideTimer!.Stop(); };
            _panel.PointerExited  += (_, _) => { _pointerOver = false; Poke(); };

            _hideTimer = new DispatcherTimer(HideAfter, DispatcherPriority.Background, (_, _) =>
            {
                _hideTimer!.Stop();
                if (!_pointerOver) _panel.IsVisible = false;
            });

            Root.Children.Add(Scaler);
            Root.Children.Add(_panel);
        }

        private static Button MakeButton(string text, double width, string tip)
        {
            var b = new Button
            {
                Content                  = text,
                FontSize                 = 13,
                Padding                  = new Thickness(10, 4, 10, 4),
                CornerRadius             = new CornerRadius(6),
                VerticalAlignment        = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Focusable                = false,
            };
            if (width > 0) b.Width = width;
            UiTheme.StyleButton(b, LlmChatWindow.BgAiBubble, Brushes.White,
                hoverBackground: LlmChatWindow.BgHoverItem, pressedBackground: LlmChatWindow.BgActiveItem,
                borderBrush: LlmChatWindow.ColDivider);
            ToolTip.SetTip(b, tip);
            return b;
        }

        /// <summary>Applies the zoom to this window (no panel).</summary>
        public void Apply(int percent)
        {
            double f = percent / 100.0;
            Scaler.LayoutTransform = Math.Abs(f - 1.0) < 0.001 ? null : new ScaleTransform(f, f);

            _updating = true;
            try
            {
                _slider.Value = percent;
                _percentText.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
            }
            finally { _updating = false; }
        }

        /// <summary>Shows the panel and (re)starts the "no input" countdown.</summary>
        public void ShowPanel()
        {
            _panel.IsVisible = true;
            Poke();
        }

        private void Poke()
        {
            _hideTimer.Stop();
            if (!_pointerOver) _hideTimer.Start();
        }
    }
}
