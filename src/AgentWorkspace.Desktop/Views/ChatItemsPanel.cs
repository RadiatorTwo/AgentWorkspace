using System.Collections.Specialized;
using AgentWorkspace.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace AgentWorkspace.Desktop.Views;

/// <summary>
/// Virtualising vertical panel for chat rows. VirtualizingStackPanel derives the total height from the average of the rows that
/// happen to be on screen; between one-line tool calls and answers several screens high that estimate changes by a factor of ten
/// from one step to the next, and the scroll bar jumps with it. This panel remembers every measured height and estimates the
/// others from their text, so the total height is stable and only gets more exact while scrolling.
/// </summary>
public sealed class ChatItemsPanel : VirtualizingPanel
{
    /// <summary>Raised when the end was reached by a jump (scroll bar, End) and not row by row.</summary>
    public static readonly RoutedEvent<RoutedEventArgs> JumpedToEndEvent = RoutedEvent.Register<ChatItemsPanel, RoutedEventArgs>("JumpedToEnd", RoutingStrategies.Bubble);

    /// <summary>One entry per item: the last measured height, the estimate, or NaN before the first layout.</summary>
    private readonly List<double> _heights = [];
    private Dictionary<int, Control> _realized = [];
    private Rect _viewport;
    private IScrollAnchorProvider? _anchors;

    public ChatItemsPanel() => EffectiveViewportChanged += OnEffectiveViewportChanged;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _anchors = this.FindAncestorOfType<IScrollAnchorProvider>();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _anchors = null;
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (e.EffectiveViewport.Height <= 0 || e.EffectiveViewport == _viewport) return;
        _viewport = e.EffectiveViewport;
        InvalidateMeasure();
    }

    // ---------------------------------------------------------------- layout

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = Items;
        if (items.Count == 0) return default;
        var total = 0.0;
        for (var i = 0; i < _heights.Count; i++)
        {
            if (double.IsNaN(_heights[i])) _heights[i] = EstimateHeight(items[i], availableSize.Width);
            total += _heights[i];
        }

        var top = Math.Max(0, _viewport.Top);
        var bottom = Math.Max(top, _viewport.Bottom);
        var width = 0.0;
        var (anchor, anchorTop) = FindAnchor(top, bottom, total);
        var anchorHeight = MeasureRow(anchor);
        // At the very end the last row is placed from below: its real height is only known now.
        if (double.IsNaN(anchorTop)) { anchorTop = bottom - anchorHeight; RaiseEvent(new RoutedEventArgs(JumpedToEndEvent)); }

        var last = anchor;
        for (var u = anchorTop + anchorHeight; u < bottom && last + 1 < items.Count;) u += MeasureRow(++last);
        var first = anchor;
        for (var u = anchorTop; u > top && first > 0;) u -= MeasureRow(--first);

        foreach (var (index, row) in _realized.ToList())
        {
            if (index >= first && index <= last) continue;
            if (row.IsKeyboardFocusWithin) MeasureRow(index);   // keeps the focus and the text selection of a row that is scrolled away
            else Release(index, row);
        }

        // Rows above the anchor got another height: the presenter has to arrange as well, it then moves the offset along with the
        // anchor. Without this it is skipped when the total height happens to stay the same.
        if (_heights.Take(anchor).Sum() != anchorTop)
            for (Visual? v = this; v is Layoutable l; v = v.GetVisualParent()) { l.InvalidateArrange(); if (v is IScrollAnchorProvider) break; }
        return new Size(width, _heights.Sum());

        double MeasureRow(int index)
        {
            var row = _realized.TryGetValue(index, out var existing) ? existing : Realize(items[index], index);
            row.Measure(availableSize.WithHeight(double.PositiveInfinity));
            width = Math.Max(width, row.DesiredSize.Width);
            return _heights[index] = row.DesiredSize.Height;
        }
    }

    /// <summary>
    /// The row that keeps its place while the rows around it are measured: the first one already on screen, otherwise
    /// (after a jump) the one the known heights put there. A NaN position stands for "ends at the bottom of the viewport".
    /// </summary>
    private (int Index, double Top) FindAnchor(double top, double bottom, double total)
    {
        var visible = -1;
        foreach (var (index, row) in _realized)
            if (row.Bounds.Height > 0 && row.Bounds.Bottom > top && row.Bounds.Top < bottom && (visible < 0 || index < visible)) visible = index;
        if (visible >= 0) return (visible, _realized[visible].Bounds.Top);
        if (top > 0 && bottom >= total - 1) return (_heights.Count - 1, double.NaN);
        var u = 0.0;
        for (var i = 0; i < _heights.Count - 1; i++)
        {
            if (u + _heights[i] > top) return (i, u);
            u += _heights[i];
        }
        return (_heights.Count - 1, u);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var u = 0.0;
        for (var i = 0; i < _heights.Count; i++)
        {
            if (_realized.TryGetValue(i, out var row))
            {
                row.Arrange(new Rect(0, u, finalSize.Width, _heights[i]));
                _anchors?.RegisterAnchorCandidate(row);
            }
            u += _heights[i];
        }
        return finalSize;
    }

    /// <summary>Close enough to keep the scroll bar steady; the real height replaces it as soon as the row is shown.</summary>
    private static double EstimateHeight(object? item, double width)
    {
        const double line = 19, gap = 8;
        if (item is TaskCardItem) return 60;
        if (item is not MessageItem message || message is { IsFolded: true, IsExpanded: false }) return 52;
        var perLine = Math.Max(20, (double.IsFinite(width) ? width - 40 : 800) / 7.5);
        var height = 50.0;
        foreach (var text in message.Text.AsSpan().EnumerateLines()) height += text.IsWhiteSpace() ? gap : line * Math.Ceiling(text.Length / perLine);
        return height;
    }

    // ---------------------------------------------------------------- containers

    private Control Realize(object? item, int index)
    {
        var generator = ItemContainerGenerator!;
        var row = generator.NeedsContainer(item, index, out var key) ? generator.CreateContainer(item, index, key) : (Control)item!;
        generator.PrepareItemContainer(row, item, index);
        AddInternalChild(row);
        generator.ItemContainerPrepared(row, item, index);
        return _realized[index] = row;
    }

    private void Release(int index, Control row)
    {
        _realized.Remove(index);
        _anchors?.UnregisterAnchorCandidate(row);
        ItemContainerGenerator!.ClearItemContainer(row);
        RemoveInternalChild(row);
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        _realized.Clear();
        _heights.Clear();
        _heights.AddRange(Enumerable.Repeat(double.NaN, Items.Count));
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(items, e);
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Insert(e.NewStartingIndex, e.NewItems!.Count);
                break;
            case NotifyCollectionChangedAction.Remove:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                break;
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                Insert(e.NewStartingIndex, e.NewItems!.Count);
                break;
            default:
                Remove(0, _heights.Count);
                Insert(0, items.Count);
                break;
        }
        InvalidateMeasure();
    }

    private void Insert(int start, int count)
    {
        _heights.InsertRange(start, Enumerable.Repeat(double.NaN, count));
        Shift(start, count);
    }

    private void Remove(int start, int count)
    {
        foreach (var (index, row) in _realized.ToList()) if (index >= start && index < start + count) Release(index, row);
        _heights.RemoveRange(start, count);
        Shift(start, -count);
    }

    private void Shift(int start, int by)
    {
        if (!_realized.Keys.Any(i => i >= start)) return;
        var moved = new Dictionary<int, Control>();
        foreach (var (index, row) in _realized)
        {
            var target = index >= start ? index + by : index;
            moved[target] = row;
            if (target != index) ItemContainerGenerator!.ItemContainerIndexChanged(row, index, target);
        }
        _realized = moved;
    }

    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= _heights.Count) return null;
        this.BringIntoView(new Rect(0, _heights.Take(index).Sum(h => double.IsNaN(h) ? 0 : h), Bounds.Width, double.IsNaN(_heights[index]) ? 0 : _heights[index]));
        return ContainerFromIndex(index);
    }

    protected override Control? ContainerFromIndex(int index) => _realized.GetValueOrDefault(index);

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, row) in _realized) if (row == container) return index;
        return -1;
    }

    protected override IEnumerable<Control> GetRealizedContainers() => _realized.Values;

    /// <summary>The rows themselves take no focus, so there is nothing to move to with the arrow keys.</summary>
    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap) => null;
}
