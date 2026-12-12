using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.ViewModels;

internal static class LaunchDependencyRepair
{
    internal static bool IsRequiredModIssue(LaunchPreflightIssue issue) =>
        issue.Code is LaunchIssueCode.MissingDependency or LaunchIssueCode.DisabledDependency or LaunchIssueCode.OutdatedDependency;

    internal static IReadOnlyList<InstalledModReceipt> AffectedRoots(
        IReadOnlyList<InstalledModReceipt> installed, IReadOnlyList<LaunchPreflightIssue> issues) =>
        installed.Where(root => root.Enabled && issues.Any(issue =>
            IsRequiredModIssue(issue)
            && string.Equals(issue.SubjectModId, root.Id, StringComparison.OrdinalIgnoreCase)
            && issue.Arguments.Count == (issue.Code == LaunchIssueCode.OutdatedDependency ? 3 : 2)
            && string.Equals(issue.Arguments[0], root.Id, StringComparison.OrdinalIgnoreCase)
            && root.Dependencies.Contains(issue.Arguments[1], StringComparer.OrdinalIgnoreCase)
            && StillNeedsRepair(root, issue, installed)))
        .ToArray();

    private static bool StillNeedsRepair(InstalledModReceipt root, LaunchPreflightIssue issue, IReadOnlyList<InstalledModReceipt> installed)
    {
        var dependency = installed.FirstOrDefault(item => item.Enabled
            && string.Equals(item.Id, issue.Arguments[1], StringComparison.OrdinalIgnoreCase));
        return issue.Code == LaunchIssueCode.OutdatedDependency
            ? dependency is not null && root.UnmetMinimumFor(dependency) is not null
            : dependency is null;
    }
}
