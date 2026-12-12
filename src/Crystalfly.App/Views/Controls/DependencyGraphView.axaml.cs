using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.ApplicationLifetimes;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.DependencyGraph;

namespace Crystalfly.App.Views.Controls;

public partial class DependencyGraphView : UserControl
{
    private const double MinimumScale = 0.35;
    private const double MaximumScale = 2;
    private const double ZoomStep = 0.12;
    private const double ViewportInset = 20;
    private const double TopToolbarInset = 60;
    private static readonly TimeSpan CameraTransitionDuration = TimeSpan.FromMilliseconds(180);
    private static readonly CubicEaseOut CameraTransitionEasing = new();
    private double scale = 1;
    private Vector translation;
    private long transformAnimationId;
    private bool transformAnimationActive;
    private long transformAnimationStartTimestamp;
    private double transformStartScale;
    private Vector transformStartTranslation;
    private double transformTargetScale = 1;
    private Vector transformTargetTranslation;
    private Point lastPointerPosition;
    private IPointer? panningPointer;

    private const double NodeDragThreshold = 4;
    private DependencyGraphModel? nodeDragGraph;
    private DependencyGraphNodeViewModel? nodeDragNode;
    private IPointer? nodeDragPointer;
    private Point nodeDragPointerStart;
    private Point nodeDragGraphStart;
    private IReadOnlyDictionary<string, DependencyGraphNodePosition> nodeDragPositions = new Dictionary<string, DependencyGraphNodePosition>();
    private IPointer? marqueePointer;
    private Point marqueeStart;
    private IReadOnlyList<string> marqueeInitialSelection = [];
    private bool panned;
    private bool isNodeDragActive;
    private DependencyGraphModel? observedGraph;
    private bool needsInitialView = true;
    private readonly MatrixTransform surfaceTransform = new();
    public DependencyGraphView()
    {
        InitializeComponent();
        Surface.RenderTransform = surfaceTransform;
        AttachedToVisualTree += (_, _) =>
        {
            if (Localization is null
                && (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                    ?.MainWindow?.DataContext is MainViewModel mainViewModel)
            {
                Localization = mainViewModel.Loc;
            }
        };
        DetachedFromVisualTree += (_, _) => CancelTransformAnimation();
        DataContextChanged += (_, _) =>
        {
            CancelTransformAnimation();
            ClearNodeDrag();
            marqueePointer = null;
            panningPointer = null;
            SelectionRectangle.IsVisible = false;
            if (observedGraph is not null) observedGraph.PropertyChanged -= OnGraphBoundsChanged;
            observedGraph = DataContext as DependencyGraphModel;
            needsInitialView = true;
            if (observedGraph is not null) observedGraph.PropertyChanged += OnGraphBoundsChanged;
            Dispatcher.UIThread.Post(ShowInitialView, DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) => Dispatcher.UIThread.Post(ShowInitialView, DispatcherPriority.Render);
        AddHandler(PointerPressedEvent, OnGraphPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnGraphPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnGraphPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ContextRequestedEvent, OnGraphContextRequested, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public static readonly StyledProperty<LocalizationViewModel?> LocalizationProperty =
        AvaloniaProperty.Register<DependencyGraphView, LocalizationViewModel?>(nameof(Localization));

    public LocalizationViewModel? Localization
    {
        get => GetValue(LocalizationProperty);
        set => SetValue(LocalizationProperty, value);
    }

    internal double Scale => scale;

    internal Vector Translation => translation;

    private void OnGraphPointerPressed(object? sender, PointerPressedEventArgs eventArgs)
    {
        if (!eventArgs.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed
            || DataContext is not DependencyGraphModel graph
            || !TryGetGraphNode(eventArgs.Source, out _, out var node))
        {
            return;
        }

        if ((eventArgs.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0)
        {
            Focus(NavigationMethod.Pointer);
            graph.ToggleNodeSelection(node.Id);
            eventArgs.Handled = true;
            if (!node.IsSelected) return;
        }
        nodeDragGraph = graph;
        nodeDragNode = node;
        nodeDragPointer = eventArgs.Pointer;
        nodeDragPointerStart = eventArgs.GetPosition(Viewport);
        nodeDragGraphStart = ToGraphPoint(nodeDragPointerStart);
        isNodeDragActive = false;
    }

    private void OnGraphPointerMoved(object? sender, PointerEventArgs eventArgs)
    {
        if (nodeDragPointer != eventArgs.Pointer
            || nodeDragGraph is null
            || nodeDragNode is null)
        {
            return;
        }

        var viewportPosition = eventArgs.GetPosition(Viewport);
        if (!isNodeDragActive)
        {
            var delta = viewportPosition - nodeDragPointerStart;
            if (Math.Abs(delta.X) < NodeDragThreshold && Math.Abs(delta.Y) < NodeDragThreshold)
            {
                return;
            }

            isNodeDragActive = true;
            if (!nodeDragNode.IsSelected) nodeDragGraph.SelectNodeCommand.Execute(nodeDragNode);
            else
            {
                nodeDragGraph.FocusNode(nodeDragNode.Id);
                nodeDragGraph.NodeSelected?.Invoke(nodeDragNode.Id);
            }
            nodeDragPositions = nodeDragGraph.SelectedNodes.ToDictionary(node => node.Id,
                node => new DependencyGraphNodePosition(node.X, node.Y), StringComparer.OrdinalIgnoreCase);
            eventArgs.Pointer.Capture(this);
        }

        var graphPosition = ToGraphPoint(viewportPosition);
        var deltaPosition = graphPosition - nodeDragGraphStart;
        nodeDragGraph.ApplyNodePositions(nodeDragPositions, deltaPosition.X, deltaPosition.Y);
        eventArgs.Handled = true;
    }

    private void OnGraphPointerReleased(object? sender, PointerReleasedEventArgs eventArgs)
    {
        if (nodeDragPointer != eventArgs.Pointer)
        {
            return;
        }

        if (isNodeDragActive)
        {
            nodeDragGraph?.CommitNodePosition();
            eventArgs.Pointer.Capture(null);
            eventArgs.Handled = true;
        }
        ClearNodeDrag();
    }

    private void OnGraphContextRequested(object? sender, ContextRequestedEventArgs eventArgs)
    {
        if (DataContext is not DependencyGraphModel graph
            || !TryGetGraphNode(eventArgs.Source, out var button, out var node))
        {
            return;
        }

        if (!node.IsSelected) graph.SelectNodeCommand.Execute(node);
        else { graph.FocusNode(node.Id); graph.NodeSelected?.Invoke(node.Id); }
        if (graph.SelectedNodes.Count > 1 || !node.CanToggle && !node.CanDelete)
        {
            button.ContextMenu = null;
            return;
        }

        var menu = new ContextMenu();
        if (node.CanToggle)
        {
            var toggle = new MenuItem { Header = node.ToggleActionLabel };
            toggle.Click += (_, _) => graph.RequestNodeToggle(node);
            menu.Items.Add(toggle);
        }
        if (node.CanDelete)
        {
            var delete = new MenuItem { Header = Localization?["DependencyDelete"] ?? "Delete" };
            delete.Click += (_, _) => graph.RequestNodeDelete(node);
            menu.Items.Add(delete);
        }
        button.ContextMenu = menu;
    }

    private Point ToGraphPoint(Point point) => (point - translation) / scale;

    private static bool TryGetGraphNode(
        object? source,
        [NotNullWhen(true)] out Button? button,
        [NotNullWhen(true)] out DependencyGraphNodeViewModel? node)
    {
        button = source as Button
            ?? (source as Avalonia.Visual)?.FindAncestorOfType<Button>();
        node = button?.DataContext as DependencyGraphNodeViewModel;
        return button is not null && node is not null;
    }

    private void ClearNodeDrag()
    {
        nodeDragGraph = null;
        nodeDragNode = null;
        nodeDragPointer = null;
        isNodeDragActive = false;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs eventArgs)
    {
        base.OnPointerPressed(eventArgs);
        var point = eventArgs.GetCurrentPoint(Viewport);
        if (!point.Properties.IsLeftButtonPressed
            || eventArgs.Source is Button
            || eventArgs.Source is Avalonia.Visual visual
            && visual.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        Focus(NavigationMethod.Pointer);
        CancelTransformAnimation();
        if (eventArgs.KeyModifiers.HasFlag(KeyModifiers.Shift) && DataContext is DependencyGraphModel graph)
        {
            marqueePointer = eventArgs.Pointer;
            marqueeStart = point.Position;
            marqueeInitialSelection = eventArgs.KeyModifiers.HasFlag(KeyModifiers.Control)
                ? graph.SelectedNodes.Select(node => node.Id).ToArray() : [];
            UpdateMarquee(point.Position, false);
            eventArgs.Pointer.Capture(Viewport);
            eventArgs.Handled = true;
            return;
        }
        panningPointer = eventArgs.Pointer;
        panned = false;
        lastPointerPosition = point.Position;
        eventArgs.Pointer.Capture(Viewport);
        eventArgs.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs eventArgs)
    {
        base.OnPointerMoved(eventArgs);
        if (marqueePointer == eventArgs.Pointer)
        {
            UpdateMarquee(eventArgs.GetPosition(Viewport), false);
            eventArgs.Handled = true;
            return;
        }
        if (panningPointer != eventArgs.Pointer)
        {
            return;
        }

        var position = eventArgs.GetPosition(Viewport);
        if (position != lastPointerPosition) panned = true;
        translation += position - lastPointerPosition;
        lastPointerPosition = position;
        ApplyTransform();
        eventArgs.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs eventArgs)
    {
        base.OnPointerReleased(eventArgs);
        if (marqueePointer == eventArgs.Pointer)
        {
            UpdateMarquee(eventArgs.GetPosition(Viewport), true);
            marqueePointer = null;
            lastMarqueeSelection = null;
            SelectionRectangle.IsVisible = false;
            eventArgs.Pointer.Capture(null);
            eventArgs.Handled = true;
            return;
        }
        if (panningPointer != eventArgs.Pointer)
        {
            return;
        }

        panningPointer = null;
        if (!panned && DataContext is DependencyGraphModel graph) graph.SetSelection([], notify: true);
        eventArgs.Pointer.Capture(null);
        eventArgs.Handled = true;
    }

    private HashSet<string>? lastMarqueeSelection;

    private void UpdateMarquee(Point end, bool notify)
    {
        var rectangle = new Rect(Math.Min(marqueeStart.X, end.X), Math.Min(marqueeStart.Y, end.Y),
            Math.Abs(end.X - marqueeStart.X), Math.Abs(end.Y - marqueeStart.Y));
        Canvas.SetLeft(SelectionRectangle, rectangle.X);
        Canvas.SetTop(SelectionRectangle, rectangle.Y);
        SelectionRectangle.Width = rectangle.Width;
        SelectionRectangle.Height = rectangle.Height;
        SelectionRectangle.IsVisible = true;
        if (DataContext is not DependencyGraphModel graph) return;
        var start = ToGraphPoint(rectangle.TopLeft);
        var selection = new Rect(start, new Size(rectangle.Width / scale, rectangle.Height / scale));
        var nextSelection = new HashSet<string>(marqueeInitialSelection, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var node = graph.Nodes[i];
            if (selection.Intersects(new Rect(node.X, node.Y, DependencyGraphModel.NodeWidth, DependencyGraphModel.NodeHeight)))
            {
                nextSelection.Add(node.Id);
            }
        }
        if (!notify && lastMarqueeSelection is not null && lastMarqueeSelection.SetEquals(nextSelection))
        {
            return;
        }
        lastMarqueeSelection = nextSelection;
        graph.SetSelection(nextSelection, notify: notify);
    }

    protected override void OnKeyDown(KeyEventArgs eventArgs)
    {
        base.OnKeyDown(eventArgs);
        if (DataContext is not DependencyGraphModel graph) return;
        if (eventArgs.Key == Key.A && eventArgs.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            graph.SetSelection(graph.Nodes.Select(node => node.Id), notify: true);
            eventArgs.Handled = true;
        }
        else if (eventArgs.Key == Key.Escape)
        {
            graph.SetSelection([], notify: true);
            eventArgs.Handled = true;
        }
    }

    private void OnSelectAll(object? sender, RoutedEventArgs args)
    {
        if (DataContext is DependencyGraphModel graph) graph.SetSelection(graph.Nodes.Select(node => node.Id), notify: true);
    }

    private void OnClearSelection(object? sender, RoutedEventArgs args) =>
        (DataContext as DependencyGraphModel)?.SetSelection([], notify: true);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs eventArgs)
    {
        base.OnPointerWheelChanged(eventArgs);
        CancelTransformAnimation();
        ZoomAt(eventArgs.GetPosition(Viewport), eventArgs.Delta.Y > 0 ? ZoomStep : -ZoomStep);
        eventArgs.Handled = true;
    }

    internal void FitToView()
    {
        CancelTransformAnimation();
        if (!TryComputeFitTarget(out var targetScale, out var targetTranslation))
        {
            return;
        }

        needsInitialView = false;
        scale = targetScale;
        translation = targetTranslation;
        ApplyTransform();
    }

    internal void ResetViewport()
    {
        CancelTransformAnimation();
        needsInitialView = false;
        ComputeResetTarget(out scale, out translation);
        ApplyTransform();
    }

    internal Border? FloatingInspector { get; set; }

    private void ShowInitialView()
    {
        if (!needsInitialView || DataContext is not DependencyGraphModel { HasNodes: true } graph
            || Viewport.Bounds.Width <= 0 || Viewport.Bounds.Height <= 0) return;

        // Only frame a new graph. Selection changes and resizes must preserve manual pan and zoom.
        FitToView();
        if (scale < 0.7 && graph.SelectedNode is { } node)
        {
            // Fit the actual cards, without counting the model's canvas padding a second time.
            var cards = new Rect(graph.Left, graph.Top, graph.Width, graph.Height)
                .Deflate(DependencyGraphModel.CanvasPadding);
            var width = Math.Max(1, Viewport.Bounds.Width - 2 * ViewportInset);
            var height = Math.Max(1, Viewport.Bounds.Height - TopToolbarInset - ViewportInset);
            scale = Math.Clamp(Math.Min(width / cards.Width, height / cards.Height), 0.7, 0.75);
            translation = new Vector(
                ViewportInset + FrameAxis(cards.Left, cards.Width, width, node.X + DependencyGraphModel.NodeWidth / 2),
                TopToolbarInset + FrameAxis(cards.Top, cards.Height, height, node.Y + DependencyGraphModel.NodeHeight / 2));
            ApplyTransform();
        }

        PositionInitialInspector(graph);
    }

    private double FrameAxis(double start, double length, double available, double focus)
    {
        var spare = available - length * scale;
        if (spare >= 0) return spare / 2 - start * scale;
        return Math.Clamp(available / 2 - focus * scale, spare - start * scale, -start * scale);
    }

    private void PositionInitialInspector(DependencyGraphModel graph)
    {
        if (FloatingInspector is not { } inspector) return;
        var inset = inspector.Margin.Right - Margin.Right;
        var size = inspector.Bounds.Size;
        var bottom = Viewport.Bounds.Height - size.Height - inset;
        var left = new Rect(new Point(inset, bottom), size);
        var right = new Rect(new Point(Viewport.Bounds.Width - size.Width - inset, bottom), size);
        bool Occupied(Rect corner) => graph.Nodes.Any(node => corner.Intersects(new Rect(
            translation.X + node.X * scale, translation.Y + node.Y * scale,
            DependencyGraphModel.NodeWidth * scale, DependencyGraphModel.NodeHeight * scale)));

        inspector.HorizontalAlignment = Occupied(right) && !Occupied(left)
            ? Avalonia.Layout.HorizontalAlignment.Left
            : Avalonia.Layout.HorizontalAlignment.Right;
    }

    private void OnZoomOut(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs) =>
        ZoomByButton(-ZoomStep);

    private void OnZoomIn(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs) =>
        ZoomByButton(ZoomStep);

    private void OnFit(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (!TryComputeFitTarget(out var targetScale, out var targetTranslation))
        {
            return;
        }

        needsInitialView = false;
        AnimateTransformTo(targetScale, targetTranslation);
    }

    private void OnReset(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        needsInitialView = false;
        ComputeResetTarget(out var targetScale, out var targetTranslation);
        AnimateTransformTo(targetScale, targetTranslation);
    }

    private void OnRestoreAutomaticLayout(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        (DataContext as DependencyGraphModel)?.RestoreAutomaticLayout();
        if (!TryComputeFitTarget(out var targetScale, out var targetTranslation))
        {
            return;
        }

        needsInitialView = false;
        AnimateTransformTo(targetScale, targetTranslation);
    }

    private void ZoomByButton(double delta)
    {
        var anchor = new Point(Viewport.Bounds.Width / 2, Viewport.Bounds.Height / 2);
        var baseScale = transformAnimationActive ? transformTargetScale : scale;
        var baseTranslation = transformAnimationActive ? transformTargetTranslation : translation;
        if (TryComputeZoomTarget(baseScale, baseTranslation, anchor, delta, out var targetScale, out var targetTranslation))
        {
            AnimateTransformTo(targetScale, targetTranslation);
        }
    }

    private void ZoomAt(Point anchor, double delta)
    {
        if (!TryComputeZoomTarget(scale, translation, anchor, delta, out var nextScale, out var nextTranslation))
        {
            return;
        }

        scale = nextScale;
        translation = nextTranslation;
        ApplyTransform();
    }

    private bool TryComputeZoomTarget(
        double baseScale,
        Vector baseTranslation,
        Point anchor,
        double delta,
        out double targetScale,
        out Vector targetTranslation)
    {
        targetScale = Math.Clamp(baseScale + delta, MinimumScale, MaximumScale);
        if (Math.Abs(targetScale - baseScale) < double.Epsilon)
        {
            targetTranslation = baseTranslation;
            return false;
        }

        var graphPoint = (anchor - baseTranslation) / baseScale;
        targetTranslation = anchor - graphPoint * targetScale;
        return true;
    }

    private bool TryComputeFitTarget(out double targetScale, out Vector targetTranslation)
    {
        if (DataContext is not DependencyGraphModel { HasNodes: true } graph
            || Viewport.Bounds.Width <= 0
            || Viewport.Bounds.Height <= 0)
        {
            targetScale = scale;
            targetTranslation = translation;
            return false;
        }

        var availableWidth = Math.Max(1, Viewport.Bounds.Width - ViewportInset * 2);
        var availableHeight = Math.Max(1, Viewport.Bounds.Height - TopToolbarInset - ViewportInset);
        var horizontal = availableWidth / graph.Width;
        var vertical = availableHeight / graph.Height;
        targetScale = Math.Clamp(Math.Min(horizontal, vertical), MinimumScale, 1.25);
        var offsetX = graph.Width * targetScale > availableWidth
            ? ViewportInset - graph.Left * targetScale
            : ViewportInset + (availableWidth - graph.Width * targetScale) / 2 - graph.Left * targetScale;
        var offsetY = TopToolbarInset + Math.Max(0, availableHeight - graph.Height * targetScale) / 2 - graph.Top * targetScale;
        targetTranslation = new Vector(offsetX, offsetY);
        return true;
    }

    private void ComputeResetTarget(out double targetScale, out Vector targetTranslation)
    {
        targetScale = 1;
        var graph = DataContext as DependencyGraphModel;
        targetTranslation = new Vector(ViewportInset - (graph?.Left ?? 0), TopToolbarInset - (graph?.Top ?? 0));
    }

    private void AnimateTransformTo(double targetScale, Vector targetTranslation)
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel
            || !topLevel.Classes.Contains(MotionCoordinator.FullMotionWindowClass))
        {
            CancelTransformAnimation();
            scale = targetScale;
            translation = targetTranslation;
            ApplyTransform();
            return;
        }

        transformStartScale = scale;
        transformStartTranslation = translation;
        transformTargetScale = targetScale;
        transformTargetTranslation = targetTranslation;
        transformAnimationStartTimestamp = 0;
        transformAnimationActive = true;
        var animationId = ++transformAnimationId;
        topLevel.RequestAnimationFrame(_ => StepTransformAnimation(animationId));
    }

    private void StepTransformAnimation(long animationId)
    {
        if (!transformAnimationActive || animationId != transformAnimationId)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (transformAnimationStartTimestamp == 0)
        {
            transformAnimationStartTimestamp = now;
        }

        var elapsed = Stopwatch.GetElapsedTime(transformAnimationStartTimestamp, now);
        var progress = Math.Clamp(elapsed.TotalMilliseconds / CameraTransitionDuration.TotalMilliseconds, 0d, 1d);
        var eased = CameraTransitionEasing.Ease(progress);
        scale = transformStartScale + (transformTargetScale - transformStartScale) * eased;
        translation = transformStartTranslation + (transformTargetTranslation - transformStartTranslation) * eased;
        ApplyTransform();

        if (progress >= 1d)
        {
            transformAnimationActive = false;
            return;
        }

        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_ => StepTransformAnimation(animationId));
        }
        else
        {
            CancelTransformAnimation();
        }
    }

    private void CancelTransformAnimation()
    {
        transformAnimationActive = false;
        transformAnimationId++;
    }

    private void OnGraphBoundsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(DependencyGraphModel.Left) or nameof(DependencyGraphModel.Top)) ApplyTransform();
    }

    private void ApplyTransform()
    {
        var graph = DataContext as DependencyGraphModel;
        surfaceTransform.Matrix = new Matrix(scale, 0, 0, scale,
            translation.X + (graph?.Left ?? 0) * scale,
            translation.Y + (graph?.Top ?? 0) * scale);
    }
}
