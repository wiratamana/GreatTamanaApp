using Avalonia;
using Avalonia.Controls;

namespace GTA.App.Teams;

/// <summary>
/// Panel with a fixed height whose children are placed by "top + height" (time of day) and by a column slot
/// (events that overlap are placed side by side). The width follows the available width, so the grid adapts to the window.
/// </summary>
internal sealed class DayColumnPanel : Panel
{
    private enum SlotMode { Packed, Full, Fixed }

    private readonly record struct Slot(SlotMode Mode, double Top, double Height, int Col, int Cols, double Left, double Width);

    private readonly Dictionary<Control, Slot> _slots = new();

    public double TotalHeight { get; set; }

    /// <summary>Child takes column <paramref name="col"/> of <paramref name="cols"/> equal columns.</summary>
    public void AddPacked(Control child, double top, double height, int col, int cols)
        => Add(child, new Slot(SlotMode.Packed, top, height, col, Math.Max(1, cols), 0, 0));

    /// <summary>Child spans the whole width.</summary>
    public void AddFull(Control child, double top, double height)
        => Add(child, new Slot(SlotMode.Full, top, height, 0, 1, 0, 0));

    /// <summary>Child has its own left and width (for example the dot of the "now" line).</summary>
    public void AddFixed(Control child, double top, double height, double left, double width)
        => Add(child, new Slot(SlotMode.Fixed, top, height, 0, 1, left, width));

    public void Move(Control child, double top)
    {
        if (!_slots.TryGetValue(child, out Slot s)) return;
        _slots[child] = s with { Top = top };
        InvalidateArrange();
    }

    private void Add(Control child, Slot slot)
    {
        _slots[child] = slot;
        Children.Add(child);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width;
        foreach (Control c in Children)
        {
            if (!_slots.TryGetValue(c, out Slot s)) continue;
            c.Measure(new Size(WidthOf(s, w), s.Height));
        }
        return new Size(w, TotalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double w = finalSize.Width;
        foreach (Control c in Children)
        {
            if (!_slots.TryGetValue(c, out Slot s)) continue;
            double left = s.Mode switch
            {
                SlotMode.Packed => s.Col * (w / s.Cols) + 1,
                SlotMode.Fixed => s.Left,
                _ => 0,
            };
            c.Arrange(new Rect(left, s.Top, WidthOf(s, w), s.Height));
        }
        return finalSize;
    }

    private static double WidthOf(Slot s, double w) => s.Mode switch
    {
        SlotMode.Packed => Math.Max(1, w / s.Cols - 3),
        SlotMode.Fixed => s.Width,
        _ => w,
    };
}
