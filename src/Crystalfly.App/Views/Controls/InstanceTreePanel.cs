using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;

namespace Crystalfly.App.Views.Controls;

/// <summary>Arrange the same preordered rows as the list, one column per generation.</summary>
public sealed class InstanceTreePanel : Panel, INavigableContainer
{
    private const double CardWidth = 236, CardHeight = 96, ColumnGap = 40, RowGap = 14, Inset = 10;
    private readonly Avalonia.Controls.Shapes.Path links = new()
    {
        IsHitTestVisible = false, StrokeThickness = 1.5, ZIndex = -1
    };

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<InstanceTreePanel, IBrush?>(nameof(LineBrush));

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    private struct Node
    {
        public int Parent;
        public int FirstChild;
        public int LastChild;
        public double X;
        public double Y;
        public readonly Rect Bounds => new(X, Y, CardWidth, CardHeight);
    }

    private Node[] nodes = [];
    private ScrollViewer? panning;
    private Point panStart;
    private Vector panOffset;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LineBrushProperty) links.Stroke = LineBrush;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Children.Count;
        nodes = new Node[count];
        if (count == 0)
        {
            links.Data = null;
            return default;
        }

        var path = new int[count];
        var right = 0d;
        var bottom = Inset - RowGap;
        var previousDepth = -1;
        for (var i = 0; i < count; i++)
        {
            var child = Children[i];
            child.Measure(new Size(CardWidth, CardHeight));
            var depth = child.DataContext is InstanceItemViewModel item
                ? Math.Clamp(item.HierarchyDepth, 0, previousDepth + 1) : 0;
            var parent = depth == 0 ? -1 : path[depth - 1];
            path[depth] = i;
            previousDepth = depth;
            nodes[i] = new Node { Parent = parent, FirstChild = -1, LastChild = -1, X = Inset + depth * (CardWidth + ColumnGap) };
            right = Math.Max(right, nodes[i].X + CardWidth);
            if (parent < 0) continue;
            if (nodes[parent].FirstChild < 0) nodes[parent].FirstChild = i;
            nodes[parent].LastChild = i;
        }

        // Only leaves consume a row. Walk backwards to center each parent over its immediate children.
        for (var i = 0; i < count; i++)
        {
            if (nodes[i].FirstChild >= 0) continue;
            nodes[i].Y = bottom + RowGap;
            bottom = nodes[i].Y + CardHeight;
        }
        for (var i = count - 1; i >= 0; i--)
        {
            ref var node = ref nodes[i];
            if (node.FirstChild >= 0)
                node.Y = Math.Round((nodes[node.FirstChild].Y + nodes[node.LastChild].Y) / 2);
        }

        var geometry = new StreamGeometry();
        using (var pen = geometry.Open())
        {
            foreach (var node in nodes)
            {
                if (node.Parent < 0) continue;
                var parent = nodes[node.Parent].Bounds;
                var start = new Point(parent.Right, parent.Center.Y);
                var end = new Point(node.X, node.Bounds.Center.Y);
                var middle = (start.X + end.X) / 2;
                pen.BeginFigure(start, false);
                pen.CubicBezierTo(new Point(middle, start.Y), new Point(middle, end.Y), end);
                pen.EndFigure(false);
            }
        }
        links.Data = geometry;
        var size = new Size(right + Inset, bottom + Inset);
        links.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Keep the connector layer outside Children so ListBox indices and selection stay intact.
        if (links.GetVisualParent() is null) VisualChildren.Add(links);
        links.Arrange(new Rect(finalSize));
        for (var i = 0; i < Children.Count; i++) Children[i].Arrange(nodes[i].Bounds);
        return finalSize;
    }

    IInputElement? INavigableContainer.GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        if (nodes.Length == 0 || Children.Count != nodes.Length) return null;
        var index = from is Control control ? Children.IndexOf(control) : -1;
        var next = direction switch
        {
            NavigationDirection.Last => nodes.Length - 1,
            NavigationDirection.First => 0,
            _ when index < 0 => 0,
            NavigationDirection.Left => nodes[index].Parent,
            NavigationDirection.Right => nodes[index].FirstChild,
            NavigationDirection.Up or NavigationDirection.Previous => index - 1,
            NavigationDirection.Down or NavigationDirection.Next => index + 1,
            _ => -1
        };
        return next >= 0 && next < nodes.Length ? Children[next] : null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || e.Source != this || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || this.FindAncestorOfType<ScrollViewer>() is not { } scroll
            || scroll.ScrollBarMaximum == default) return;
        panStart = e.GetPosition(scroll);
        panOffset = scroll.Offset;
        panning = scroll;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (panning is not { } scroll || e.Pointer.Captured != this) return;
        scroll.Offset = panOffset + (Vector)(panStart - e.GetPosition(scroll));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (panning is null || e.Pointer.Captured != this) return;
        e.Pointer.Capture(null);
        panning = null;
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        panning = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Handled || e.Delta.X != 0 || e.KeyModifiers != KeyModifiers.None
            || this.FindAncestorOfType<ScrollViewer>() is not { } scroll
            || scroll.ScrollBarMaximum.Y > 0 || scroll.ScrollBarMaximum.X <= 0) return;
        scroll.Offset = new Vector(scroll.Offset.X - e.Delta.Y * 72, scroll.Offset.Y);
        e.Handled = true;
    }
}
