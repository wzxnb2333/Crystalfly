using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Ursa.Controls;

namespace Crystalfly.App.Views;

public partial class MainWindow
{
    private async Task PreviewLaunchDependencyRepairAsync(MainViewModel viewModel, InstanceRecord target,
        IReadOnlyList<LaunchPreflightIssue> issues)
    {
        if (target.GameId != GameId.Silksong)
        {
            await ConfirmRepairDependenciesAsync(viewModel);
            return;
        }
        await viewModel.Thunderstore.PreviewLaunchDependencyRepairAsync(target, issues);
        if (!viewModel.Thunderstore.HasPlan || closeRequested || DataContext != viewModel) return;
        if (!viewModel.CanRepairLaunchDependencies(target, issues))
        {
            viewModel.Thunderstore.CancelPreviewCommand.Execute(null);
            return;
        }
        using var dialog = new ThunderstoreConfirmationDialogViewModel(viewModel.Thunderstore);
        await OverlayDialog.ShowCustomAsync<ThunderstoreConfirmationDialogView,
            ThunderstoreConfirmationDialogViewModel, object?>(dialog, OverlayHostId, CreateOverlayOptions());
    }
}
