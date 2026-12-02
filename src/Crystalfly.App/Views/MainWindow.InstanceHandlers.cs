using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Models;
using Ursa.Controls;

namespace Crystalfly.App.Views;

public partial class MainWindow
{
    private async void AddCustomGameDirectory(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel viewModel)
        {
            if (discoveryFlow.IsCompleted) discoveryFlow = PickAndAddGameDirectoryAsync(viewModel);
            await discoveryFlow;
        }
    }

    private async void ConfirmRemoveGameDirectory(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel
            || viewModel.Instances.SelectedGameDirectory is not { } directory)
        {
            return;
        }
        var confirmed = await ShowConfirmationAsync(
            viewModel.Loc["RemoveGameDirectory"],
            viewModel.Loc["RemoveGameDirectoryConfirmMessage"],
            directory.Path,
            viewModel,
            isDangerous: true);
        if (confirmed)
        {
            await viewModel.Instances.RemoveSelectedGameDirectoryCommand.ExecuteAsync(null);
        }
    }

    private async Task<string?> PickGameDirectoryAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private bool IsCurrentDirectoryFlow(MainViewModel owner, int generation) =>
        generation == directoryDialogGeneration && !closeRequested && IsVisible && DataContext == owner;

    private async Task PickAndAddGameDirectoryAsync(MainViewModel viewModel)
    {
        var generation = directoryDialogGeneration;
        try
        {
            var path = await pickGameDirectory(viewModel.Loc["SelectGameDirectory"]);
            if (!IsCurrentDirectoryFlow(viewModel, generation) || string.IsNullOrWhiteSpace(path)) return;
            var outcome = await viewModel.Instances.AddCustomGameDirectoryAsync(path);
            if (!IsCurrentDirectoryFlow(viewModel, generation)) return;
            if (outcome == CustomGameDirectoryScanOutcome.CandidatesFound)
            {
                await ShowGameDirectoryDiscoveryAsync(viewModel);
                return;
            }
            if (outcome != CustomGameDirectoryScanOutcome.NoGameInstallation)
            {
                return;
            }
            bool addAsVersionRoot = await ShowConfirmationAsync(
                viewModel.Loc["AddGameDirectoryWithoutInstallTitle"],
                string.Format(
                    viewModel.Loc.Culture,
                    viewModel.Loc["AddGameDirectoryWithoutInstallHint"],
                    viewModel.SelectedGameName),
                path,
                viewModel,
                confirmText: viewModel.Loc["AddAsVersionLibrary"], dismissOnContextChange: true);
            if (addAsVersionRoot && IsCurrentDirectoryFlow(viewModel, generation))
            {
                await viewModel.Instances.AddGameDirectoryAsVersionRootAsync(path);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
            if (IsCurrentDirectoryFlow(viewModel, generation)) viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(error);
        }
    }

    private async Task ShowGameDirectoryDiscoveryAsync(MainViewModel viewModel)
    {
        if (closeRequested || !IsVisible || DataContext != viewModel) return;
        var generation = directoryDialogGeneration;
        using var dialog = new GameDirectoryDiscoveryDialogViewModel(
            string.Format(viewModel.Loc.Culture, viewModel.Loc["GameDirectoryDiscoveryTitle"], viewModel.SelectedGameName),
            viewModel.Loc["GameDirectoryDiscoveryHint"],
            viewModel.Instances.GameDirectoryCandidates,
            viewModel.Loc["ScanGameDirectories"],
            viewModel.Loc["AddGameDirectory"],
            viewModel.Loc["ConfirmAddDirectories"],
            viewModel.Loc["SkipForNow"]);
        var result = await OverlayDialog.ShowCustomAsync<GameDirectoryDiscoveryDialogView,
            GameDirectoryDiscoveryDialogViewModel, GameDirectoryDiscoveryDialogResult>(
            dialog, OverlayHostId, CreateOverlayOptions());
        if (!IsCurrentDirectoryFlow(viewModel, generation)) return;
        switch (result)
        {
            case GameDirectoryDiscoveryDialogResult.StartScan:
                await viewModel.Instances.ScanGameDirectoriesCommand.ExecuteAsync(null);
                if (IsCurrentDirectoryFlow(viewModel, generation)) await ShowGameDirectoryDiscoveryAsync(viewModel);
                break;
            case GameDirectoryDiscoveryDialogResult.AddCustom:
                await PickAndAddGameDirectoryAsync(viewModel);
                break;
            case GameDirectoryDiscoveryDialogResult.Confirm:
                await viewModel.Instances.ConfirmGameDirectoryCandidatesCommand.ExecuteAsync(null);
                break;
        }
    }

    private async Task ShowOnboardingAsync(MainViewModel viewModel, int generation)
    {
        await discoveryFlow;
        if (!IsCurrentDirectoryFlow(viewModel, generation)) return;
        var dialog = new OnboardingDialogViewModel(
            key => viewModel.Loc[key],
            viewModel.OnboardingTasks,
            action =>
            {
                viewModel.RunOnboardingAction(action);
                return Task.CompletedTask;
            });
        bool completed = await OverlayDialog.ShowCustomAsync<OnboardingDialogView,
            OnboardingDialogViewModel, bool>(
            dialog, OverlayHostId, CreateOverlayOptions());
        if (completed && IsCurrentDirectoryFlow(viewModel, generation))
        {
            viewModel.CompleteOnboarding();
        }
    }

    private async Task ShowSteamDirectoryRiskAsync(MainViewModel viewModel, GameDirectoryCandidateItemViewModel candidate)
    {
        try { await ChooseSteamDirectoryActionAsync(viewModel, candidate); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            if (DataContext == viewModel) viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(error);
        }
    }

    private async Task ChooseSteamDirectoryActionAsync(MainViewModel viewModel, GameDirectoryCandidateItemViewModel candidate)
    {
        var generation = directoryDialogGeneration;
        if (!IsCurrentDirectoryFlow(viewModel, generation)) return;
        var dialog = new ThreeChoiceDialogViewModel(
            viewModel.Loc["SteamDirectoryRiskTitle"],
            viewModel.Loc["SteamDirectoryRiskHint"],
            candidate.Path,
            viewModel.Loc["MigrateInstance"],
            viewModel.Loc["AcceptSteamRisk"],
            viewModel.Loc["Cancel"],
            primaryDangerous: false);
        var result = await OverlayDialog.ShowCustomAsync<SteamDirectoryRiskDialogView,
            ThreeChoiceDialogViewModel, ThreeChoiceDialogResult>(dialog, OverlayHostId, CreateOverlayOptions());
        if (!IsCurrentDirectoryFlow(viewModel, generation) || !viewModel.Instances.GameDirectoryCandidates.Contains(candidate)) return;
        if (result == ThreeChoiceDialogResult.Secondary)
        {
            await viewModel.Instances.AcceptSteamGameDirectoryAsync(candidate);
            return;
        }
        if (result != ThreeChoiceDialogResult.Primary)
        {
            return;
        }
        var target = await pickGameDirectory(viewModel.Loc["SelectMigrationTarget"]);
        if (IsCurrentDirectoryFlow(viewModel, generation) && !string.IsNullOrWhiteSpace(target))
            await ConfirmSteamMigrationAsync(viewModel, candidate, target);
    }

    internal async Task ConfirmSteamMigrationAsync(MainViewModel viewModel, GameDirectoryCandidateItemViewModel candidate, string target)
    {
        var generation = directoryDialogGeneration;
        if (!IsCurrentDirectoryFlow(viewModel, generation) || !viewModel.Instances.GameDirectoryCandidates.Contains(candidate)) return;
        var destination = viewModel.Instances.GetMigrationDestination(candidate, target);
        var locations = string.Format(viewModel.Loc.Culture, viewModel.Loc["MigrationLocations"], candidate.Path, destination);
        if (await ShowConfirmationAsync(viewModel.Loc["MigrateInstance"], viewModel.Loc["MigrationMoveWarning"],
            locations, viewModel, isDangerous: true, confirmText: viewModel.Loc["ConfirmMigrationMove"], dismissOnContextChange: true)
            && IsCurrentDirectoryFlow(viewModel, generation) && viewModel.Instances.GameDirectoryCandidates.Contains(candidate))
            await viewModel.Instances.MigrateSteamGameDirectoryAsync(candidate, target);
    }

    private async void CloneInstanceWithName(object? sender, RoutedEventArgs eventArgs)
        => await CloneInstanceWithNameAsync(sender, shareContent: true);

    private async void CloneIndependentInstanceWithName(object? sender, RoutedEventArgs eventArgs)
        => await CloneInstanceWithNameAsync(sender, shareContent: false);

    private async Task CloneInstanceWithNameAsync(object? sender, bool shareContent)
    {
        if (DataContext is not MainViewModel viewModel
            || sender is not Control { DataContext: InstanceItemViewModel instance })
        {
            return;
        }
        viewModel.SelectedInstance = instance;
        var dialog = new TextInputDialogViewModel(
            viewModel.Loc[shareContent ? "CloneSharedInstance" : "CloneIndependentInstance"],
            viewModel.Loc[shareContent ? "CloneSharedHint" : "CloneIndependentHint"],
            $"{instance.Name} {viewModel.Loc["CopySuffix"]}",
            viewModel.Loc["CloneInstanceName"],
            viewModel.Loc["Confirm"],
            viewModel.Loc["Cancel"]);
        var name = await OverlayDialog.ShowCustomAsync<
            TextInputDialogView,
            TextInputDialogViewModel,
            string?>(dialog, OverlayHostId, CreateOverlayOptions());
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        viewModel.CloneInstanceName = name;
        await (shareContent ? viewModel.Instances.CloneSelectedInstanceCommand
            : viewModel.Instances.CloneIndependentInstanceCommand).ExecuteAsync(null);
        if (viewModel.SelectedInstance is { } selected
            && !string.Equals(selected.Id, instance.Id, StringComparison.Ordinal))
        {
            viewModel.CurrentPage = "Versions";
        }
    }

    private async void OptimizeInstanceStorage(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel viewModel && sender is Control { DataContext: InstanceItemViewModel instance })
        {
            viewModel.SelectedInstance = instance;
            await viewModel.Instances.OptimizeSelectedStorageCommand.ExecuteAsync(null);
        }
    }

    private async void MaterializeInstanceStorage(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel viewModel && sender is Control { DataContext: InstanceItemViewModel instance })
        {
            viewModel.SelectedInstance = instance;
            await viewModel.Instances.MaterializeSelectedStorageCommand.ExecuteAsync(null);
        }
    }

    private async void ConfirmDeleteInstance(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel
            || sender is not Control { DataContext: InstanceItemViewModel instance })
        {
            return;
        }
        await ConfirmDeleteInstanceAsync(viewModel, instance);
    }

    private async void ConfirmDeleteSelectedInstances(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.CanNavigate) return;
        var instances = viewModel.Instances.SelectedInstances.ToArray();
        if (instances.Length == 0) return;
        if (viewModel.Instances.SelectedGameDirectory?.IsSteam == true)
        {
            await ConfirmDeleteInstanceAsync(viewModel, instances[0]);
            return;
        }
        if (await ShowConfirmationAsync(
            viewModel.Loc["DeleteSelectedInstances"], viewModel.Loc["DeleteInstanceMessage"],
            string.Join("\n\n", instances.Select(instance => $"{instance.Name} · {instance.DisplayVersion}\n{instance.RootPath}")),
            viewModel, isDangerous: true))
            await viewModel.Instances.DeleteSelectedInstancesCommand.ExecuteAsync(instances);
    }

    private void OnInstancesKeyDown(object? sender, KeyEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.Instances.IsSelectingInstances) return;
        if (eventArgs.Key == Key.A && eventArgs.KeyModifiers.HasFlag(KeyModifiers.Control))
            viewModel.Instances.SelectAllInstancesCommand.Execute(null);
        else if (eventArgs.Key == Key.Escape)
            viewModel.Instances.IsSelectingInstances = false;
        else return;
        eventArgs.Handled = true;
    }

    private async void ConfirmDeleteSelectedInstance(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel { SelectedInstance: { } instance } viewModel)
        {
            await ConfirmDeleteInstanceAsync(viewModel, instance);
        }
    }

    private async Task ConfirmDeleteInstanceAsync(MainViewModel viewModel, InstanceItemViewModel instance)
    {
        if (viewModel.Instances.SelectedGameDirectory?.IsSteam == true)
        {
            var dialog = new ThreeChoiceDialogViewModel(
                viewModel.Loc["DeleteSteamInstanceTitle"],
                viewModel.Loc["DeleteSteamInstanceHint"],
                instance.RootPath,
                viewModel.Loc["PermanentlyDeleteDirectory"],
                viewModel.Loc["UnregisterOnly"],
                viewModel.Loc["Cancel"],
                primaryDangerous: true);
            var result = await OverlayDialog.ShowCustomAsync<SteamInstanceDeletionDialogView,
                ThreeChoiceDialogViewModel, ThreeChoiceDialogResult>(dialog, OverlayHostId, CreateOverlayOptions());
            if (result == ThreeChoiceDialogResult.Secondary)
            {
                await viewModel.Instances.UnregisterCurrentSteamDirectoryAsync();
            }
            else if (result == ThreeChoiceDialogResult.Primary)
            {
                await viewModel.Instances.DeleteInstanceCommand.ExecuteAsync(instance);
                if (!Directory.Exists(instance.RootPath))
                {
                    await viewModel.Instances.UnregisterCurrentSteamDirectoryAsync();
                }
            }
            return;
        }
        var confirmed = await ShowConfirmationAsync(
            viewModel.Loc["DeleteInstance"],
            viewModel.Loc["PermanentDeleteWarning"],
            instance.Name,
            viewModel,
            isDangerous: true);
        if (confirmed)
        {
            await viewModel.Instances.DeleteInstanceCommand.ExecuteAsync(instance);
        }
    }

    private async void RenameSelectedInstance(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel { SelectedInstance: { } instance } viewModel)
        {
            return;
        }
        await ShowRenameInstanceDialogAsync(viewModel, instance);
    }

    private async Task ShowRenameInstanceDialogAsync(MainViewModel viewModel, InstanceItemViewModel instance)
    {
        if (!viewModel.CanNavigate)
        {
            return;
        }
        bool isSpeedrun = instance.Record.Purpose == InstancePurpose.OfficialSpeedrun;
        var dialog = new TextInputDialogViewModel(
            viewModel.Loc[isSpeedrun ? "SpeedrunRename" : "RenameInstance"],
            viewModel.Loc[isSpeedrun ? "SpeedrunRenameHint" : "RenameInstanceHint"],
            instance.Name,
            viewModel.Loc[isSpeedrun ? "SpeedrunEnvironmentName" : "HistoricalInstanceName"],
            viewModel.Loc["Confirm"],
            viewModel.Loc["Cancel"]);
        var name = await OverlayDialog.ShowCustomAsync<
            TextInputDialogView,
            TextInputDialogViewModel,
            string?>(dialog, OverlayHostId, CreateOverlayOptions());
        if (!string.IsNullOrWhiteSpace(name))
        {
            viewModel.SelectedInstance = instance;
            await viewModel.Instances.RenameInstanceCommand.ExecuteAsync(name);
        }
    }

    private void OpenSelectedInstanceFolder(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel { SelectedInstance: { } instance } viewModel)
        {
            OpenSafeAbsoluteFolder(instance.RootPath, instance.RootPath, create: false, viewModel);
        }
    }

    private void OpenSelectedSaveFolder(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel
            || viewModel.GetSelectedInstanceSaveDirectory() is not { } saveDirectory)
        {
            return;
        }
        OpenSafeAbsoluteFolder(
            Path.Combine(viewModel.VersionRoot, ".crystalfly"),
            saveDirectory,
            create: true,
            viewModel);
    }

    private async void ConfirmCompleteInstanceFiles(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel { SelectedInstance: { } instance } viewModel)
        {
            return;
        }
        var confirmed = await ShowConfirmationAsync(
            viewModel.Loc["CompleteInstanceFiles"],
            viewModel.Loc["CompleteInstanceFilesHint"],
            instance.Name,
            viewModel,
            isDangerous: false);
        if (confirmed)
        {
            await viewModel.EnqueueSelectedInstanceRepairCommand.ExecuteAsync(null);
        }
    }
}
