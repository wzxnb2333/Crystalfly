using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.ViewModels;

public sealed partial class ThunderstoreViewModel
{
    private InstanceRecord? launchRepairTarget;

    internal Task PreviewLaunchDependencyRepairAsync(InstanceRecord target, IReadOnlyList<LaunchPreflightIssue> issues) =>
        RunAsync(async () =>
        {
            ResetPlan();
            if (getTarget() != target || !GetAvailableInstallTargets().Contains(target))
                throw new InvalidOperationException(loc["TsTargetChanged"]);
            var expectedGeneration = generation;
            await RequireCatalogAsync();
            var state = await new ThunderstoreInstallService(target, store).ReadStateAsync();
            if (expectedGeneration != generation || getTarget() != target) return;
            var roots = LaunchDependencyRepair.AffectedRoots(
                ThunderstoreReceiptProjection.Mods(state, target.RootPath).InstalledReceipts, issues);
            if (roots.Count == 0) return;
            var requests = roots.Select(root => (root.Id, (string?)root.Version)).ToArray();
            var plan = new ThunderstoreDependencyResolver(catalog!).Resolve(target.GameId, target.BuildId, requests, state.Packages);
            PresentPlan(target, plan, repair: false, launchDependencyRepair: true);
            installRequests = requests;
        });
}
