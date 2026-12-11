using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel
{
    internal bool CanRepairLaunchDependencies(InstanceRecord? target, IReadOnlyList<LaunchPreflightIssue> issues)
    {
        if (target is null || SelectedInstance?.Record != target || IsBusy || IsInstanceInspectionPending
            || IsSelectedInstanceRunning || target.Purpose == InstancePurpose.OfficialSpeedrun)
            return false;
        var installed = ModManagement.InstalledMods.Where(item => item.Receipt is not null)
            .Select(item => item.Receipt!).ToArray();
        if (LaunchDependencyRepair.AffectedRoots(installed, issues).Count == 0) return false;
        if (target.GameId == GameId.Silksong) return !Thunderstore.IsLoading;
        try
        {
            return ModManagement.CreateModDependencyRepairPlan().Items
                .Any(item => item.Action != ModDependencyRepairAction.Unresolved);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }
}
