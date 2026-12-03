using System.Windows;
using System.Windows.Controls;

namespace Plicbox.App;

/// <summary>
/// Two children on one row: the first on the left, the second pushed to the right end (the reading pane's notice chips and
/// the attachments). When the two don't fit side by side, the second moves to a line of its own, still on the right.
/// </summary>
public sealed class ChipRow : Panel
{
    private bool _stacked;

    protected override Size MeasureOverride(Size available)
    {
        var (left, right) = Pair();
        left?.Measure(available);
        right?.Measure(new Size(available.Width, double.PositiveInfinity));
        var l = left?.DesiredSize ?? default;
        var r = right?.DesiredSize ?? default;
        // Nothing on one side: no reason to stack.
        _stacked = l.Width > 0 && r.Width > 0 && l.Width + r.Width > available.Width;
        return _stacked
            ? new Size(Math.Max(l.Width, r.Width), l.Height + r.Height)
            : new Size(l.Width + r.Width, Math.Max(l.Height, r.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (left, right) = Pair();
        var l = left?.DesiredSize ?? default;
        var r = right?.DesiredSize ?? default;
        left?.Arrange(new Rect(0, 0, l.Width, _stacked ? l.Height : final.Height));
        right?.Arrange(_stacked
            ? new Rect(Math.Max(0, final.Width - r.Width), l.Height, r.Width, r.Height)
            : new Rect(Math.Max(0, final.Width - r.Width), 0, r.Width, final.Height));
        return final;
    }

    private (UIElement? Left, UIElement? Right) Pair() =>
        (InternalChildren.Count > 0 ? InternalChildren[0] : null, InternalChildren.Count > 1 ? InternalChildren[1] : null);
}
