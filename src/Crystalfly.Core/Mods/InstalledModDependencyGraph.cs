using Crystalfly.Core.Models;

namespace Crystalfly.Core.Mods;

public static class InstalledModDependencyGraph
{
    public static ModRemovalImpactPlan CreateRemovalPlan(
        IReadOnlyList<InstalledModReceipt> installed,
        IEnumerable<string> selectedIds)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(selectedIds);
        var byId = installed.ToDictionary(mod => mod.Id, StringComparer.OrdinalIgnoreCase);
        var targets = selectedIds
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id => byId.TryGetValue(id, out var mod)
                ? mod.Id
                : throw new KeyNotFoundException($"Mod '{id}' is not installed."))
            .ToArray();
        var nodes = targets.Select(id => ToNode(byId[id], ModRemovalImpactKind.WillRemove, null, 0)).ToList();
        foreach (var (mod, parent, depth) in WalkDependents(installed, targets, enabledOnly: true))
        {
            nodes.Add(ToNode(mod, ModRemovalImpactKind.DependencyWillBeMissing, parent, depth));
        }

        return new ModRemovalImpactPlan { TargetModIds = targets, Nodes = nodes };
    }

    public static IReadOnlyList<InstalledModReceipt> FindExternalDependents(
        IReadOnlyList<InstalledModReceipt> installed,
        IEnumerable<string> selectedIds)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(selectedIds);
        var affected = WalkDependents(installed, selectedIds, enabledOnly: false)
            .Select(hit => hit.Mod.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return installed.Where(mod => affected.Contains(mod.Id)).ToArray();
    }

    private static IEnumerable<(InstalledModReceipt Mod, string Parent, int Depth)> WalkDependents(
        IReadOnlyList<InstalledModReceipt> installed, IEnumerable<string> roots, bool enabledOnly)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Id, int Depth)>();
        foreach (var id in roots)
        {
            if (visited.Add(id)) pending.Enqueue((id, 0));
        }
        if (pending.Count == 0) yield break;
        var dependents = new Dictionary<string, List<InstalledModReceipt>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in installed)
        {
            if (enabledOnly && !mod.Enabled) continue;
            for (var i = 0; i < mod.Dependencies.Count; i++)
            {
                var dependency = mod.Dependencies[i];
                if (!dependents.TryGetValue(dependency, out var group))
                {
                    group = [];
                    dependents.Add(dependency, group);
                }
                group.Add(mod);
            }
        }
        while (pending.TryDequeue(out var parent))
        {
            if (!dependents.TryGetValue(parent.Id, out var group)) continue;
            foreach (var mod in group)
            {
                if (!visited.Add(mod.Id)) continue;
                var depth = parent.Depth + 1;
                yield return (mod, parent.Id, depth);
                pending.Enqueue((mod.Id, depth));
            }
        }
    }

    public static IReadOnlyList<InstalledModReceipt> OrderDependentsFirst(
        IReadOnlyList<InstalledModReceipt> installed,
        IEnumerable<string> selectedIds)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(selectedIds);
        var selected = selectedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byId = installed
            .Where(mod => selected.Contains(mod.Id))
            .ToDictionary(mod => mod.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledModReceipt>(byId.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in byId.Values)
        {
            Visit(mod);
        }
        result.Reverse();
        return result;

        void Visit(InstalledModReceipt mod)
        {
            if (!visited.Add(mod.Id))
            {
                return;
            }
            foreach (var dependency in mod.Dependencies)
            {
                if (byId.TryGetValue(dependency, out var selectedDependency))
                {
                    Visit(selectedDependency);
                }
            }
            result.Add(mod);
        }
    }

    private static ModRemovalImpactNode ToNode(
        InstalledModReceipt mod,
        ModRemovalImpactKind kind,
        string? relatedToModId,
        int depth) => new()
        {
            ModId = mod.Id,
            ReceiptName = mod.Name,
            InstallRoot = mod.InstallRoot,
            Enabled = mod.Enabled,
            Kind = kind,
            RelatedToModId = relatedToModId,
            Depth = depth
        };
}
