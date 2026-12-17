using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace GTA.App.Teams;

/// <summary>
/// Pop-up cards for new notifications.
/// - Teams window visible and active: a card slides in at the bottom-right INSIDE the window.
/// - Otherwise (minimized, behind other windows): a small borderless always-on-top window at the bottom-right of the screen.
/// Nothing here may throw: a toast problem must never crash the app.
/// </summary>
internal sealed class ToastHost
{
    private const int MaxInWindow = 3;
    
    private readonly Window _owner;
    private readonly TeamsHub _hub;
    private readonly Panel _overlay;

    private readonly List<Border> _inWindow = new();
    private readonly List<Action> _closers = new();
    private bool _closed;

    public ToastHost(Window owner, TeamsHub hub, Panel overlay)
    {
        _owner = owner;
        _hub = hub;
        _overlay = overlay;
    }

    /// <summary>Shows one toast. onClick runs when the user clicks the card (the toast closes first).</summary>
    public void Show(string title, string text, Action? onClick)
    {
        if (_closed) return;
        try
        {
            bool visibleAndActive = _owner.IsVisible && _owner.WindowState != WindowState.Minimized && _hub.IsWindowActive;
            if (visibleAndActive) ShowInWindow(title, text, onClick);
            else ShowOnDesktop(title, text, onClick);
        }
        catch
        {
            // ignore: a toast is only a hint
        }
    }

    /// <summary>Closes every open toast (call when the Teams window closes).</summary>
    public void CloseAll()
    {
        _closed = true;
        foreach (Action close in _closers.ToList())
        {
            try { close(); } catch { }
        }
        _closers.Clear();
    }

    private int DurationSeconds => Math.Clamp(_hub.Store.State.Settings.ToastSeconds, 2, 60);

    // ── In-window card ───────────────────────────────────────────────────────

    private void ShowInWindow(string title, string text, Action? onClick)
    {
        while (_inWindow.Count >= MaxInWindow)
        {
            Border oldest = _inWindow[0];
            _inWindow.RemoveAt(0);
            _overlay.Children.Remove(oldest);
        }

        Border? card = null;
        DispatcherTimer? timer = null;
        Action? closer = null;
        bool done = false;

        void Dismiss()
        {
            if (done) return;
            done = true;
            timer?.Stop();
            if (closer != null) _closers.Remove(closer);
            if (card == null) return;
            Border c = card;
            c.Opacity = 0; // fade out (see Transitions below), then remove
            var remove = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            remove.Tick += (_, _) =>
            {
                remove.Stop();
                _inWindow.Remove(c);
                _overlay.Children.Remove(c);
            };
            remove.Start();
        }

        void Click()
        {
            Dismiss();
            try { onClick?.Invoke(); } catch { }
        }

        card = BuildCard(title, text, Dismiss, Click);
        card.Opacity = 0;
        card.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(220) },
        };

        _inWindow.Add(card);
        _overlay.Children.Add(card);
        Dispatcher.UIThread.Post(() => { if (!done) card.Opacity = 1; }, DispatcherPriority.Background);

        closer = () => { done = true; timer?.Stop(); _inWindow.Remove(card); _overlay.Children.Remove(card); };
        _closers.Add(closer);

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(DurationSeconds) };
        timer.Tick += (_, _) => Dismiss();
        timer.Start();

        // Mouse over the card: keep it open. Mouse leaves: the normal time starts again.
        card.PointerEntered += (_, _) => timer.Stop();
        card.PointerExited += (_, _) => { if (!done) { timer.Stop(); timer.Start(); } };
    }

    // ── Desktop toast window ─────────────────────────────────────────────────
    // Uses the ONE toast stack of the app (DesktopToastStack), so Teams toasts and LLM chat toasts never cover each other.

    private void ShowOnDesktop(string title, string text, Action? onClick)
    {
        Action? closer = null;
        bool done = false;

        void Cleanup()
        {
            done = true;
            if (closer != null) _closers.Remove(closer);
        }

        closer = DesktopToastStack.Show("Teams", title, text, ToastKind.Message, ToastCard.InitialOf(title), DurationSeconds, () =>
        {
            Cleanup();
            try { onClick?.Invoke(); } catch { }
        });

        // Closing from CloseAll()
        Action inner = closer;
        Action wrapped = () => { if (done) return; Cleanup(); inner(); };
        closer = wrapped;
        if (_closers.Count > 40) _closers.RemoveRange(0, _closers.Count - 40); // toasts closed by timer / X leave a harmless stale entry
        _closers.Add(wrapped);
    }

    // ── Card ─────────────────────────────────────────────────────────────────

    private static Border BuildCard(string title, string text, Action close, Action click)
        => ToastCard.Build("Teams", title, text, ToastKind.Message, ToastCard.InitialOf(title), close, click);
}
