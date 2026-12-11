using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.ViewModels;

internal static class LaunchDependencyRepair
{
    internal static IReadOnlyList<InstalledModReceipt> AffectedRoots(
        IReadOnlyList<InstalledModReceipt> installed, IReadOnlyList<LaunchPreflightIssue> issues) =>
        installed.Where(root => root.Enabled && issues.Any(issue =>
            issue.Code is LaunchIssueCode.MissingDependency or LaunchIssueCode.DisabledDependency
            && string.Equals(issue.SubjectModId, root.Id, StringComparison.OrdinalIgnoreCase)
            && issue.Arguments.Count == 2
            && string.Equals(issue.Arguments[0], root.Id, StringComparison.OrdinalIgnoreCase)
            && root.Dependencies.Contains(issue.Arguments[1], StringComparer.OrdinalIgnoreCase)
            && !installed.Any(dependency => dependency.Enabled
                && string.Equals(dependency.Id, issue.Arguments[1], StringComparison.OrdinalIgnoreCase))))
        .ToArray();
}
