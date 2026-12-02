using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Crystalfly.App.ViewModels.DependencyGraph;

public enum DependencyGraphNodeState
{
    Normal,
    Missing,
    Disabled,
    Attention,
    External,
    Local,
    Unknown,
    Cycle
}

public sealed record DependencyGraphNodeDefinition(
    string Id,
    string PrimaryName,
    string SecondaryName,
    string Status,
    DependencyGraphNodeState State,
    string? Action = null,
    bool CanToggle = false,
    string? ToggleActionLabel = null,
    bool CanDelete = false);

public sealed record DependencyGraphEdgeDefinition(string SourceId, string TargetId);

public sealed partial class DependencyGraphNodeViewModel : ObservableObject
{
    private double canvasLeft;
    private double canvasTop;
    private readonly bool missing;
    internal DependencyGraphNodeViewModel(DependencyGraphNodeDefinition definition)
    {
        Id = definition.Id;
        PrimaryName = definition.PrimaryName;
        SecondaryName = definition.SecondaryName;
        Status = definition.Status;
        State = definition.State;
        missing = definition.State == DependencyGraphNodeState.Missing;
        Action = definition.Action;
        CanToggle = definition.CanToggle;
        ToggleActionLabel = definition.ToggleActionLabel;
        CanDelete = definition.CanDelete;
    }

    public string Id { get; }

    public string PrimaryName { get; }

    public string SecondaryName { get; }

    public string Status { get; }

    public DependencyGraphNodeState State { get; internal set; }

    public string? Action { get; }

    public bool CanToggle { get; }

    public string? ToggleActionLabel { get; }

    public bool CanDelete { get; }

    [ObservableProperty]
    public partial double X { get; private set; }

    [ObservableProperty]
    public partial double Y { get; private set; }

    public double CanvasX => X - canvasLeft;

    public double CanvasY => Y - canvasTop;

    partial void OnXChanged(double value) => OnPropertyChanged(nameof(CanvasX));

    partial void OnYChanged(double value) => OnPropertyChanged(nameof(CanvasY));

    internal void SetCanvasOrigin(double left, double top)
    {
        if (canvasLeft == left && canvasTop == top) return;
        canvasLeft = left;
        canvasTop = top;
        OnPropertyChanged(nameof(CanvasX));
        OnPropertyChanged(nameof(CanvasY));
    }

    public bool IsMissing => missing;

    public bool IsWarning => State == DependencyGraphNodeState.Disabled;

    public bool IsProblem => State is DependencyGraphNodeState.Attention or DependencyGraphNodeState.Cycle;

    public bool IsUnknown => State is DependencyGraphNodeState.External or DependencyGraphNodeState.Unknown;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDimmed))]
    public partial bool IsRelated { get; set; }

    public bool IsDimmed => !IsRelated;

    internal void SetHighlight(bool isSelected, bool isRelated)
    {
        IsSelected = isSelected;
        IsRelated = isRelated;
    }

    internal void SetState(DependencyGraphNodeState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsProblem));
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(IsUnknown));
    }

    internal void SetPosition(double x, double y)
    {
        X = x;
        Y = y;
    }
}

public sealed partial class DependencyGraphEdgeViewModel(
    DependencyGraphNodeViewModel source,
    DependencyGraphNodeViewModel target) : ObservableObject
{
    public DependencyGraphNodeViewModel Source { get; } = source;

    public DependencyGraphNodeViewModel Target { get; } = target;

    public bool IsCycle { get; internal set; }

    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }

    [ObservableProperty]
    public partial bool IsDimmed { get; set; }
}

public sealed partial class DependencyGraphModel : ObservableObject
{
    public const double NodeWidth = 228;
    public const double NodeHeight = 82;
    private const double HorizontalGap = 96;
    private const double VerticalGap = 18;
    public const double CanvasPadding = 28;
    private readonly Dictionary<string, DependencyGraphNodeViewModel> nodesById;
    private readonly ILookup<string, DependencyGraphEdgeViewModel> incomingEdges;
    private readonly ILookup<string, DependencyGraphEdgeViewModel> outgoingEdges;
    private readonly Dictionary<string, DependencyGraphNodePosition> automaticPositions = new(StringComparer.OrdinalIgnoreCase);

    private DependencyGraphModel(
        IReadOnlyList<DependencyGraphNodeViewModel> nodes,
        IReadOnlyList<DependencyGraphEdgeViewModel> edges,
        Dictionary<string, DependencyGraphNodeViewModel> nodesById)
    {
        Nodes = nodes;
        Edges = edges;
        this.nodesById = nodesById;
        incomingEdges = edges.ToLookup(edge => edge.Target.Id, StringComparer.OrdinalIgnoreCase);
        outgoingEdges = edges.ToLookup(edge => edge.Source.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<DependencyGraphNodeViewModel> Nodes { get; }

    public IReadOnlyList<DependencyGraphEdgeViewModel> Edges { get; }

    public double Width { get; private set; }

    public double Height { get; private set; }

    public double Left { get; private set; }

    public double Top { get; private set; }

    public DependencyGraphNodeViewModel? SelectedNode { get; private set; }

    public string SelectedDependenciesText => SelectedNode is { } node
        ? string.Join(", ", incomingEdges[node.Id].Select(edge => edge.Source.PrimaryName)) : "";

    public string SelectedDependentsText => SelectedNode is { } node
        ? string.Join(", ", outgoingEdges[node.Id].Select(edge => edge.Target.PrimaryName)) : "";

    public bool HasNodes => Nodes.Count != 0;

    public IReadOnlyList<DependencyGraphNodeViewModel> SelectedNodes => Nodes.Where(node => node.IsSelected).ToArray();

    public Action<IReadOnlyList<string>>? SelectionChanged { get; set; }

    public Action<string>? NodeSelected { get; set; }

    public Action? NodePositionCommitted { get; set; }

    public Action? AutomaticLayoutRestored { get; set; }

    public Action<string>? NodeToggleRequested { get; set; }

    public Action<string>? NodeDeleteRequested { get; set; }

    public static DependencyGraphModel Create(
        IEnumerable<DependencyGraphNodeDefinition> nodeDefinitions,
        IEnumerable<DependencyGraphEdgeDefinition> edgeDefinitions,
        string? selectedId = null)
    {
        ArgumentNullException.ThrowIfNull(nodeDefinitions);
        ArgumentNullException.ThrowIfNull(edgeDefinitions);

        var definitions = nodeDefinitions
            .Where(definition => !string.IsNullOrWhiteSpace(definition.Id))
            .DistinctBy(definition => definition.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(definition => definition.PrimaryName, StringComparer.CurrentCulture)
            .ThenBy(definition => definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var nodes = definitions.Select(definition => new DependencyGraphNodeViewModel(definition)).ToArray();
        var nodesById = nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        var edges = new List<DependencyGraphEdgeViewModel>();
        var seenEdges = new HashSet<(DependencyGraphNodeViewModel, DependencyGraphNodeViewModel)>();
        foreach (var definition in edgeDefinitions)
        {
            if (nodesById.TryGetValue(definition.SourceId, out var source)
                && nodesById.TryGetValue(definition.TargetId, out var target)
                && source != target && seenEdges.Add((source, target)))
            {
                edges.Add(new DependencyGraphEdgeViewModel(source, target));
            }
        }
        var graph = new DependencyGraphModel(nodes, edges.ToArray(), nodesById);
        graph.Layout();
        graph.Select(selectedId);
        return graph;
    }

    public void Select(string? id)
    {
        var selected = id is not null && nodesById.TryGetValue(id, out var found) ? found : Nodes.FirstOrDefault();
        SetSelection(selected is null ? [] : [selected.Id], selected?.Id);
    }

    public void FocusNode(string? id)
    {
        if (id is null || !nodesById.TryGetValue(id, out var node) || SelectedNode == node) return;
        SelectedNode = node;
        NotifyFocusedNode();
    }

    public void SetSelection(IEnumerable<string> ids, string? focusedId = null, bool notify = false)
    {
        var selected = ids.Where(nodesById.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        SelectedNode = focusedId is not null && selected.Contains(focusedId) ? nodesById[focusedId]
            : Nodes.FirstOrDefault(node => selected.Contains(node.Id));
        var related = FindConnectedIds(selected);
        foreach (var node in Nodes) node.SetHighlight(selected.Contains(node.Id), selected.Count == 0 || related.Contains(node.Id));
        foreach (var edge in Edges)
        {
            // Both ends belong to the same connected component.
            edge.IsHighlighted = selected.Count > 0 && edge.Source.IsRelated;
            edge.IsDimmed = selected.Count > 0 && !edge.IsHighlighted;
        }
        NotifyFocusedNode();
        OnPropertyChanged(nameof(SelectedNodes));
        if (!notify) return;
        SelectionChanged?.Invoke(SelectedNodes.Select(node => node.Id).ToArray());
        if (SelectedNode is { } focused) NodeSelected?.Invoke(focused.Id);
    }

    private void NotifyFocusedNode()
    {
        OnPropertyChanged(nameof(SelectedNode));
        OnPropertyChanged(nameof(SelectedDependenciesText));
        OnPropertyChanged(nameof(SelectedDependentsText));
    }

    public void ToggleNodeSelection(string id)
    {
        if (!nodesById.TryGetValue(id, out var node)) return;
        var selected = SelectedNodes.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!selected.Add(id)) selected.Remove(id);
        SetSelection(selected, node.IsSelected ? null : id, notify: true);
    }

    [RelayCommand]
    private void SelectNode(DependencyGraphNodeViewModel? node)
    {
        if (node is not null) SetSelection([node.Id], node.Id, notify: true);
    }

    public DependencyGraphLayoutApplicationResult ApplySavedPositions(
        IReadOnlyDictionary<string, DependencyGraphNodePosition> positions) => ApplyNodePositions(positions, 0, 0);

    internal DependencyGraphLayoutApplicationResult ApplyNodePositions(
        IReadOnlyDictionary<string, DependencyGraphNodePosition> positions, double offsetX, double offsetY)
    {
        ArgumentNullException.ThrowIfNull(positions);
        var appliedCount = 0;
        var hadExpiredNodes = false;
        foreach (var (id, position) in positions)
        {
            if (!nodesById.TryGetValue(id, out var node))
            {
                hadExpiredNodes = true;
                continue;
            }
            var x = position.X + offsetX;
            var y = position.Y + offsetY;
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                hadExpiredNodes = true;
                continue;
            }

            node.SetPosition(x, y);
            appliedCount++;
        }
        RecalculateBounds();
        return new DependencyGraphLayoutApplicationResult(appliedCount, hadExpiredNodes);
    }

    public bool MoveNode(string id, double x, double y)
    {
        if (!nodesById.TryGetValue(id, out var node)
            || !double.IsFinite(x)
            || !double.IsFinite(y))
        {
            return false;
        }

        node.SetPosition(x, y);
        RecalculateBounds();
        return true;
    }

    public IReadOnlyDictionary<string, DependencyGraphNodePosition> GetPositions() =>
        Nodes.ToDictionary(
            node => node.Id,
            node => new DependencyGraphNodePosition(node.X, node.Y),
            StringComparer.OrdinalIgnoreCase);

    public void RestoreAutomaticLayout()
    {
        foreach (var node in Nodes)
        {
            if (automaticPositions.TryGetValue(node.Id, out var position))
            {
                node.SetPosition(position.X, position.Y);
            }
        }
        RecalculateBounds();
        AutomaticLayoutRestored?.Invoke();
    }

    public void RequestNodeToggle(DependencyGraphNodeViewModel? node)
    {
        if (node?.CanToggle == true)
        {
            NodeToggleRequested?.Invoke(node.Id);
        }
    }

    public void RequestNodeDelete(DependencyGraphNodeViewModel? node)
    {
        if (node?.CanDelete == true)
        {
            NodeDeleteRequested?.Invoke(node.Id);
        }
    }

    public void CommitNodePosition() => NodePositionCommitted?.Invoke();

    private void Layout()
    {
        var cycleIds = FindCycleIds();
        foreach (var node in Nodes.Where(node => cycleIds.Contains(node.Id)))
        {
            node.SetState(DependencyGraphNodeState.Cycle);
        }
        foreach (var edge in Edges)
        {
            edge.IsCycle = cycleIds.Contains(edge.Source.Id) && cycleIds.Contains(edge.Target.Id);
        }

        var layerById = Nodes.ToDictionary(node => node.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var incoming = Nodes.ToDictionary(node => node.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var edge in Edges.Where(edge => !edge.IsCycle))
        {
            incoming[edge.Target.Id]++;
        }
        var pending = new Queue<DependencyGraphNodeViewModel>(Nodes
            .Where(node => incoming[node.Id] == 0)
            .OrderBy(node => node.PrimaryName, StringComparer.CurrentCulture)
            .ThenBy(node => node.Id, StringComparer.OrdinalIgnoreCase));
        while (pending.TryDequeue(out var node))
        {
            foreach (var edge in outgoingEdges[node.Id])
            {
                if (edge.IsCycle) continue;
                layerById[edge.Target.Id] = Math.Max(layerById[edge.Target.Id], layerById[node.Id] + 1);
                if (--incoming[edge.Target.Id] == 0)
                {
                    pending.Enqueue(edge.Target);
                }
            }
        }

        foreach (var edge in Edges.Where(edge => edge.IsCycle))
        {
            layerById[edge.Source.Id] = 0;
            layerById[edge.Target.Id] = 0;
        }
        foreach (var edge in Edges.Where(edge => !edge.IsCycle && cycleIds.Contains(edge.Source.Id)))
        {
            layerById[edge.Target.Id] = Math.Max(layerById[edge.Target.Id], 1);
        }

        automaticPositions.Clear();
        foreach (var layer in Nodes.GroupBy(node => layerById[node.Id]).OrderBy(group => group.Key))
        {
            var row = 0;
            foreach (var node in layer
                .OrderBy(node => node.PrimaryName, StringComparer.CurrentCulture)
                .ThenBy(node => node.Id, StringComparer.OrdinalIgnoreCase))
            {
                node.SetPosition(
                    CanvasPadding + layer.Key * (NodeWidth + HorizontalGap),
                    CanvasPadding + row++ * (NodeHeight + VerticalGap));
                automaticPositions[node.Id] = new DependencyGraphNodePosition(node.X, node.Y);
            }
        }
        RecalculateBounds();
        OnPropertyChanged(nameof(HasNodes));
    }

    private void RecalculateBounds()
    {
        var left = 0d;
        var top = 0d;
        var right = CanvasPadding;
        var bottom = CanvasPadding;
        if (Nodes.Count > 0)
        {
            left = top = double.PositiveInfinity;
            right = bottom = double.NegativeInfinity;
            foreach (var node in Nodes)
            {
                left = Math.Min(left, node.X - CanvasPadding);
                top = Math.Min(top, node.Y - CanvasPadding);
                right = Math.Max(right, node.X + NodeWidth);
                bottom = Math.Max(bottom, node.Y + NodeHeight);
            }
        }
        var previous = (Left, Top, Width, Height);
        (Left, Top, Width, Height) = (left, top, right - left + CanvasPadding, bottom - top + CanvasPadding);
        if (Left != previous.Left || Top != previous.Top)
            foreach (var node in Nodes) node.SetCanvasOrigin(Left, Top);
        if (Left != previous.Left) OnPropertyChanged(nameof(Left));
        if (Top != previous.Top) OnPropertyChanged(nameof(Top));
        if (Width != previous.Width) OnPropertyChanged(nameof(Width));
        if (Height != previous.Height) OnPropertyChanged(nameof(Height));
    }

    private HashSet<string> FindConnectedIds(HashSet<string> selected)
    {
        var result = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(selected);
        while (pending.TryDequeue(out var current))
        {
            foreach (var edge in incomingEdges[current])
                if (result.Add(edge.Source.Id)) pending.Enqueue(edge.Source.Id);
            foreach (var edge in outgoingEdges[current])
                if (result.Add(edge.Target.Id)) pending.Enqueue(edge.Target.Id);
        }
        return result;
    }

    private HashSet<string> FindCycleIds()
    {
        var states = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        var cycles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in Nodes)
        {
            Visit(node.Id);
        }
        return cycles;

        void Visit(string id)
        {
            if (states.TryGetValue(id, out var state))
            {
                if (state == 1)
                {
                    var cycleStart = stack.FindLastIndex(candidate => string.Equals(candidate, id, StringComparison.OrdinalIgnoreCase));
                    foreach (var cycleId in stack.Skip(Math.Max(0, cycleStart)))
                    {
                        cycles.Add(cycleId);
                    }
                }
                return;
            }

            states[id] = 1;
            stack.Add(id);
            foreach (var edge in outgoingEdges[id])
            {
                Visit(edge.Target.Id);
            }
            stack.RemoveAt(stack.Count - 1);
            states[id] = 2;
        }
    }

}
