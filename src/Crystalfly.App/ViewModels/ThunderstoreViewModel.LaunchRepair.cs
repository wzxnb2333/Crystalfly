using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Downloads;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.ViewModels;

public sealed partial class ThunderstoreViewModel
{
    private InstanceRecord? launchRepairTarget;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRequiredModIssues))]
    private partial IReadOnlyList<LaunchPreflightIssue> RequiredModIssues { get; set; } = [];
    public bool HasRequiredModIssues => RequiredModIssues.Count != 0;

    [RelayCommand(CanExecute = nameof(CanManage))]
    private Task PreviewRequiredModsAsync() =>
        getTarget() is { } target ? PreviewLaunchDependencyRepairAsync(target, RequiredModIssues) : Task.CompletedTask;

    internal Task PreviewLaunchDependencyRepairAsync(InstanceRecord target, IReadOnlyList<LaunchPreflightIssue> issues) =>
        PrepareDependencyRepairAsync(target, issues);

    internal async Task EnqueueRequiredModsAsync(InstanceRecord target, IReadOnlyList<LaunchPreflightIssue> issues,
        Func<bool> stillCurrent, Action<string> notify)
    {
        var context = generation;
        await operationTask;
        if (context != generation || !stillCurrent()) return;
        await PrepareDependencyRepairAsync(target, issues, stillCurrent, notify);
    }

    private Task PrepareDependencyRepairAsync(InstanceRecord target, IReadOnlyList<LaunchPreflightIssue> issues,
        Func<bool>? canEnqueue = null, Action<string>? notify = null) =>
        RunAsync("LoadingInstallPlan", target.Name, async () =>
        {
            ResetPlan();
            PendingUninstall = null;
            if (getTarget() != target || !GetAvailableInstallTargets().Contains(target))
                throw new InvalidOperationException(loc["TsTargetChanged"]);
            var expectedGeneration = generation;
            await RequireCatalogAsync();
            if (expectedGeneration != generation || getTarget() != target) return;
            var state = await new ThunderstoreInstallService(target, store).ReadStateAsync();
            if (expectedGeneration != generation || getTarget() != target || !GetAvailableInstallTargets().Contains(target)) return;
            var installed = ThunderstoreReceiptProjection.Mods(state, target.RootPath).InstalledReceipts;
            var roots = LaunchDependencyRepair.AffectedRoots(installed, issues);
            if (roots.Count == 0)
            {
                Status = loc["DependenciesAlreadyReady"];
                notify?.Invoke(Status);
                return;
            }
            var requests = roots.Select(root => (root.Id, (string?)root.Version)).ToArray();
            var plan = new ThunderstoreDependencyResolver(catalog!).Resolve(
                target.GameId, target.BuildId, requests, state.Packages, dependencyRepair: true);
            if (canEnqueue is null)
            {
                PresentPlan(target, plan, requests, repair: false, launchDependencyRepair: true);
                return;
            }
            if (!canEnqueue()) return;
            await enqueue(ThunderstoreQueueExecutor.Create(target, plan, loc["RepairDependencies"], repair: false));
            Status = loc["AddedToDownloadQueue"];
            notify?.Invoke(Status);
        });
}
