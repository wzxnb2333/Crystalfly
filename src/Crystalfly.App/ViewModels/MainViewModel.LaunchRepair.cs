using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel
{
    internal bool CanRepairLaunchDependencies(InstanceRecord? target, IReadOnlyList<LaunchPreflightIssue> issues)
    {
        if (target is null || SelectedInstance?.Record != target || !CanNavigate || IsInstanceInspectionPending
            || IsSelectedInstanceRunning || target.Purpose == InstancePurpose.OfficialSpeedrun)
            return false;
        var installed = ModManagement.InstalledMods.Where(item => item.Receipt is not null)
            .Select(item => item.Receipt!).ToArray();
        return LaunchDependencyRepair.AffectedRoots(installed, issues).Count > 0;
    }

    internal async Task CompleteLaunchDependenciesAsync(InstanceRecord target, IReadOnlyList<LaunchPreflightIssue> issues)
    {
        if (target.GameId == GameId.Silksong)
        {
            await Thunderstore.EnqueueRequiredModsAsync(target, issues,
                () => !lifetimeCancellation.IsCancellationRequested && CanRepairLaunchDependencies(target, issues)
                    && issues.SequenceEqual(LaunchPreflight.Issues),
                message => NotifyToast(message));
            return;
        }

        try
        {
            var plan = ModManagement.CreateModDependencyRepairPlan();
            if (plan.Items.Any(item => item.Action != ModDependencyRepairAction.Unresolved))
                await EnqueueModDependencyRepairAsync(plan, target);
            if (plan.HasUnresolved && SelectedInstance?.Record == target)
                ErrorMessage = string.Format(Loc.Culture, Loc["DependencyRepairUnavailable"],
                    string.Join(", ", plan.Items.Where(item => item.Action == ModDependencyRepairAction.Unresolved)
                        .Select(item => item.Name)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
    }
}
