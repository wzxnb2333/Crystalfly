using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels.DependencyGraph;

namespace Crystalfly.App.Views.Controls;

public sealed class DependencyGraphEdges : Control
{
    private static readonly TimeSpan EmphasisTransitionDuration = TimeSpan.FromMilliseconds(140);
    private static readonly CubicEaseOut EmphasisTransitionEasing = new();
    private sealed class EdgeEmphasis
    {
        public double Highlight;
        public double Dim;
        public double StartHighlight;
        public double StartDim;
        public double TargetHighlight;
        public double TargetDim;
    }

    private IReadOnlyList<DependencyGraphEdgeViewModel>? subscribedEdges;
    private IReadOnlyList<DependencyGraphNodeViewModel>? subscribedNodes;
    private readonly Dictionary<DependencyGraphEdgeViewModel, EdgeEmphasis> edgeStates = new();
    private readonly Dictionary<(IBrush Brush, double Thickness, PenLineCap Cap), Pen> penCache = new();
    private long emphasisAnimationId;
    private long emphasisAnimationStartTimestamp;
    private bool emphasisAnimationActive;

    public DependencyGraphEdges()
    {
        DetachedFromVisualTree += (_, _) => CancelEmphasisAnimation();
    }
    public static readonly StyledProperty<IReadOnlyList<DependencyGraphEdgeViewModel>?> EdgesProperty =
        AvaloniaProperty.Register<DependencyGraphEdges, IReadOnlyList<DependencyGraphEdgeViewModel>?>(nameof(Edges));

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<DependencyGraphEdges, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> HighlightBrushProperty =
        AvaloniaProperty.Register<DependencyGraphEdges, IBrush?>(nameof(HighlightBrush));

    public static readonly StyledProperty<IBrush?> ErrorBrushProperty =
        AvaloniaProperty.Register<DependencyGraphEdges, IBrush?>(nameof(ErrorBrush));

    public static readonly StyledProperty<double> RevealProgressProperty =
        AvaloniaProperty.Register<DependencyGraphEdges, double>(nameof(RevealProgress), 1);

    public double RevealProgress
    {
        get => GetValue(RevealProgressProperty);
        set => SetValue(RevealProgressProperty, value);
    }

    static DependencyGraphEdges()
    {
        AffectsRender<DependencyGraphEdges>(EdgesProperty, LineBrushProperty, HighlightBrushProperty, ErrorBrushProperty, RevealProgressProperty);
        EdgesProperty.Changed.AddClassHandler<DependencyGraphEdges>((control, args) =>
            control.Subscribe(control.subscribedEdges, control.Edges));
    }

    public IReadOnlyList<DependencyGraphEdgeViewModel>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? HighlightBrush
    {
        get => GetValue(HighlightBrushProperty);
        set => SetValue(HighlightBrushProperty, value);
    }

    public IBrush? ErrorBrush
    {
        get => GetValue(ErrorBrushProperty);
        set => SetValue(ErrorBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Edges is not { Count: > 0 } edges || LineBrush is null)
        {
            return;
        }

        var highlightBrush = HighlightBrush ?? LineBrush;
        var errorBrush = ErrorBrush ?? highlightBrush;
        for (var i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            GetEdgeEmphasis(edge, out _, out var dim);
            if (!edge.IsCycle && dim >= 0.999)
            {
                DrawEdge(context, edge, LineBrush, 2, 0.8);
            }
        }
        for (var i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            if (edge.IsCycle)
            {
                continue;
            }
            GetEdgeEmphasis(edge, out var highlight, out var dim);
            if (dim >= 0.999)
            {
                continue;
            }
            var thickness = Math.Round(2.5 + highlight * 0.5 - dim * 0.5, 2);
            var opacity = 1.0 - dim * 0.2;
            if (highlight >= 0.999)
            {
                DrawEdge(context, edge, highlightBrush, thickness, opacity);
            }
            else if (highlight <= 0.001)
            {
                DrawEdge(context, edge, LineBrush, thickness, opacity);
            }
            else
            {
                DrawEdge(context, edge, LineBrush, thickness, opacity);
                DrawEdge(context, edge, highlightBrush, thickness, opacity * highlight);
            }
        }
        for (var i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            if (edge.IsCycle)
            {
                DrawEdge(context, edge, errorBrush, 3, 1);
            }
        }
    }

    private Pen GetPen(IBrush brush, double thickness, PenLineCap lineCap)
    {
        var key = (brush, thickness, lineCap);
        if (!penCache.TryGetValue(key, out var pen))
        {
            if (penCache.Count >= 32)
            {
                penCache.Clear();
            }
            pen = new Pen(brush, thickness, lineCap: lineCap);
            penCache[key] = pen;
        }
        return pen;
    }

    private void DrawEdge(
        DrawingContext context,
        DependencyGraphEdgeViewModel edge,
        IBrush brush,
        double thickness,
        double opacity)
    {
        var start = new Point(
            edge.Source.CanvasX + DependencyGraphModel.NodeWidth,
            edge.Source.CanvasY + DependencyGraphModel.NodeHeight / 2);
        var end = new Point(
            edge.Target.CanvasX,
            edge.Target.CanvasY + DependencyGraphModel.NodeHeight / 2);
        var curve = Math.Max(34, Math.Abs(end.X - start.X) * 0.45);
        var control1 = new Point(start.X + curve, start.Y);
        var control2 = new Point(end.X - curve, end.Y);
        var progress = Math.Clamp(RevealProgress, 0, 1);
        // Subdivide the actual curve, so the drawn endpoint stays on its final path.
        var a = Mix(start, control1, progress);
        var b = Mix(control1, control2, progress);
        var c = Mix(control2, end, progress);
        var d = Mix(a, b, progress);
        var e = Mix(b, c, progress);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(start, false);
            path.CubicBezierTo(a, d, Mix(d, e, progress));
        }
        var roundPen = GetPen(brush, thickness, PenLineCap.Round);
        var arrowPen = progress >= 0.99 ? GetPen(brush, thickness, PenLineCap.Flat) : null;
        if (opacity < 0.999)
        {
            using (context.PushOpacity(opacity))
            {
                context.DrawGeometry(null, roundPen, geometry);
                if (arrowPen is not null)
                {
                    context.DrawLine(arrowPen, end + new Vector(-8, -4), end);
                    context.DrawLine(arrowPen, end + new Vector(-8, 4), end);
                }
            }
        }
        else
        {
            context.DrawGeometry(null, roundPen, geometry);
            if (arrowPen is not null)
            {
                context.DrawLine(arrowPen, end + new Vector(-8, -4), end);
                context.DrawLine(arrowPen, end + new Vector(-8, 4), end);
            }
        }
    }

    private static Point Mix(Point from, Point to, double progress) => from + (to - from) * progress;

    private void Subscribe(
        IReadOnlyList<DependencyGraphEdgeViewModel>? oldEdges,
        IReadOnlyList<DependencyGraphEdgeViewModel>? newEdges)
    {
        if (oldEdges is not null)
        {
            foreach (var edge in oldEdges)
            {
                edge.PropertyChanged -= OnEdgeChanged;
            }
        }
        if (subscribedNodes is not null)
        {
            foreach (var node in subscribedNodes)
            {
                node.PropertyChanged -= OnNodeChanged;
            }
        }
        if (newEdges is not null)
        {
            foreach (var edge in newEdges)
            {
                edge.PropertyChanged += OnEdgeChanged;
            }
        }
        var newNodes = newEdges?
            .SelectMany(edge => new[] { edge.Source, edge.Target })
            .Distinct()
            .ToArray();
        if (newNodes is not null)
        {
            foreach (var node in newNodes)
            {
                node.PropertyChanged += OnNodeChanged;
            }
        }
        subscribedEdges = newEdges;
        subscribedNodes = newNodes;
        CancelEmphasisAnimation();
        edgeStates.Clear();
        if (newEdges is not null)
        {
            foreach (var edge in newEdges)
            {
                var highlight = edge.IsHighlighted ? 1d : 0d;
                var dim = edge.IsDimmed ? 1d : 0d;
                edgeStates[edge] = new EdgeEmphasis
                {
                    Highlight = highlight,
                    Dim = dim,
                    StartHighlight = highlight,
                    StartDim = dim,
                    TargetHighlight = highlight,
                    TargetDim = dim
                };
            }
        }
        InvalidateVisual();
    }

    private void GetEdgeEmphasis(DependencyGraphEdgeViewModel edge, out double highlight, out double dim)
    {
        if (edgeStates.TryGetValue(edge, out var state))
        {
            highlight = state.Highlight;
            dim = state.Dim;
            return;
        }
        highlight = edge.IsHighlighted ? 1d : 0d;
        dim = edge.IsDimmed ? 1d : 0d;
    }

    private void OnEdgeChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (subscribedEdges is null)
        {
            InvalidateVisual();
            return;
        }

        if (TopLevel.GetTopLevel(this) is not { } topLevel
            || !topLevel.Classes.Contains(MotionCoordinator.FullMotionWindowClass))
        {
            CancelEmphasisAnimation();
            foreach (var edge in subscribedEdges)
            {
                var highlight = edge.IsHighlighted ? 1d : 0d;
                var dim = edge.IsDimmed ? 1d : 0d;
                edgeStates[edge] = new EdgeEmphasis
                {
                    Highlight = highlight,
                    Dim = dim,
                    StartHighlight = highlight,
                    StartDim = dim,
                    TargetHighlight = highlight,
                    TargetDim = dim
                };
            }
            InvalidateVisual();
            return;
        }

        var changed = false;
        foreach (var edge in subscribedEdges)
        {
            var targetHighlight = edge.IsHighlighted ? 1d : 0d;
            var targetDim = edge.IsDimmed ? 1d : 0d;
            if (!edgeStates.TryGetValue(edge, out var state))
            {
                state = new EdgeEmphasis
                {
                    Highlight = targetHighlight,
                    Dim = targetDim
                };
                edgeStates[edge] = state;
            }
            state.StartHighlight = state.Highlight;
            state.StartDim = state.Dim;
            state.TargetHighlight = targetHighlight;
            state.TargetDim = targetDim;
            if (Math.Abs(state.StartHighlight - targetHighlight) > 0.001
                || Math.Abs(state.StartDim - targetDim) > 0.001)
            {
                changed = true;
            }
        }

        if (!changed)
        {
            InvalidateVisual();
            return;
        }

        emphasisAnimationStartTimestamp = 0;
        emphasisAnimationActive = true;
        var animationId = ++emphasisAnimationId;
        topLevel.RequestAnimationFrame(_ => StepEmphasisAnimation(animationId));
    }

    private void StepEmphasisAnimation(long animationId)
    {
        if (!emphasisAnimationActive || animationId != emphasisAnimationId)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (emphasisAnimationStartTimestamp == 0)
        {
            emphasisAnimationStartTimestamp = now;
        }

        var elapsed = Stopwatch.GetElapsedTime(emphasisAnimationStartTimestamp, now);
        var progress = Math.Clamp(elapsed.TotalMilliseconds / EmphasisTransitionDuration.TotalMilliseconds, 0d, 1d);
        var eased = EmphasisTransitionEasing.Ease(progress);
        foreach (var state in edgeStates.Values)
        {
            state.Highlight = state.StartHighlight + (state.TargetHighlight - state.StartHighlight) * eased;
            state.Dim = state.StartDim + (state.TargetDim - state.StartDim) * eased;
        }
        InvalidateVisual();

        if (progress >= 1d)
        {
            emphasisAnimationActive = false;
            return;
        }

        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_ => StepEmphasisAnimation(animationId));
        }
        else
        {
            CancelEmphasisAnimation();
        }
    }

    private void CancelEmphasisAnimation()
    {
        emphasisAnimationActive = false;
        emphasisAnimationId++;
    }

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(DependencyGraphNodeViewModel.CanvasX)
            or nameof(DependencyGraphNodeViewModel.CanvasY))
        {
            InvalidateVisual();
        }
    }
}
