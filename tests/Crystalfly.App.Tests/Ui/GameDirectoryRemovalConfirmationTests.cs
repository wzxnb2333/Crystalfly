using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class GameDirectoryRemovalConfirmationTests
{
    [AvaloniaFact]
    public async Task Remove_game_directory_shows_dangerous_confirmation_before_removal()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var viewModel = new MainViewModel(root);
        var directory = new GameDirectoryItemViewModel(new GameDirectoryRegistration
        {
            Path = Path.Combine(root, "game"),
            DisplayName = "Test versions",
            Source = GameDirectorySourceKind.Managed
        });
        viewModel.Instances.GameDirectories.Add(directory);
        viewModel.Instances.SelectedGameDirectory = directory;
        viewModel.CurrentPage = "Versions";
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        try
        {
            Dispatcher.UIThread.RunJobs();
            var remove = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible && AutomationProperties.GetName(button) == viewModel.Loc["RemoveGameDirectory"]);
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ConfirmationDialogView? dialog = null;
            for (var attempt = 0; attempt < 50 && dialog is null; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialog = window.GetVisualDescendants().OfType<ConfirmationDialogView>().SingleOrDefault();
            }
            Assert.NotNull(dialog);
            var dialogViewModel = Assert.IsType<ConfirmationDialogViewModel>(dialog.DataContext);
            Assert.True(dialogViewModel.IsDangerous);
            Assert.Equal(directory.Path, dialogViewModel.Target);
            Assert.Contains(directory, viewModel.Instances.GameDirectories);
            Assert.Same(directory, viewModel.Instances.SelectedGameDirectory);

            var confirm = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button =>
                AutomationProperties.GetName(button) == viewModel.Loc["Confirm"]);
            // ConfirmCommand 驱动按钮：直接触发路由 Click 事件不会执行命令。
            confirm.Command!.Execute(null);
            for (var attempt = 0; attempt < 100 && viewModel.Instances.GameDirectories.Count > 0; attempt++)
            {
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Empty(viewModel.Instances.GameDirectories);
            Assert.True(viewModel.ErrorMessage is null, viewModel.ErrorMessage);
        }
        finally
        {
            Close(window);
            await viewModel.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Steam_move_shows_both_paths_and_only_moves_after_explicit_confirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var game = GameDefinition.HollowKnight;
        var source = Path.Combine(root, "我的 Steam 库", "steamapps", "common", "Hollow Knight");
        var library = Directory.CreateDirectory(Path.Combine(root, "我的实例库")).FullName;
        var destination = Path.Combine(library, Path.GetFileName(source));
        Directory.CreateDirectory(Path.Combine(source, game.DataDirectoryName));
        File.WriteAllText(Path.Combine(source, game.ExecutableName), "exe");
        File.WriteAllText(Path.Combine(source, game.GlobalGameManagersPath), "data");
        var viewModel = new MainViewModel(Path.Combine(root, "app"), sharedLocalLowPathOverride: Path.Combine(root, "local-low"));
        var window = new MainWindow { Width = 900, Height = 600 };
        try
        {
            await viewModel.InitializeAsync();
            await viewModel.Instances.UseDownloadDirectoryAsync(library);
            await viewModel.Instances.AddCustomGameDirectoryAsync(source);
            var candidate = Assert.Single(viewModel.Instances.GameDirectoryCandidates);
            window.Show();
            window.DataContext = viewModel;
            foreach (var confirm in new[] { false, true })
            {
                var move = window.ConfirmSteamMigrationAsync(viewModel, candidate, library);
                ConfirmationDialogViewModel? dialog = null;
                for (var attempt = 0; attempt < 100 && dialog is null; attempt++)
                {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                    dialog = window.GetVisualDescendants().OfType<ConfirmationDialogView>()
                        .LastOrDefault(view => view.IsEffectivelyVisible)?.DataContext as ConfirmationDialogViewModel;
                }
                Assert.NotNull(dialog);
                Assert.True(dialog.IsDangerous);
                Assert.Equal(viewModel.Loc["MigrationMoveWarning"], dialog.Message);
                Assert.Contains("Steam", dialog.Message, StringComparison.Ordinal);
                Assert.Contains(source, dialog.Target, StringComparison.Ordinal);
                Assert.Contains(destination, dialog.Target, StringComparison.Ordinal);
                Assert.Equal(viewModel.Loc["ConfirmMigrationMove"], dialog.ConfirmText);
                Assert.True(Directory.Exists(source));
                Assert.False(Directory.Exists(destination));
                if (confirm) dialog.ConfirmCommand.Execute(null);
                else dialog.CancelCommand.Execute(null);
                await move.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(confirm, Directory.Exists(destination));
                Assert.Equal(!confirm, Directory.Exists(source));
            }
            Assert.Equal(destination, Assert.Single(viewModel.Instances.Instances).RootPath);
            Assert.True(viewModel.ErrorMessage is null, viewModel.ErrorMessage);
        }
        finally
        {
            Close(window);
            await viewModel.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Close(MainWindow window)
    {
        foreach (var dialog in window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray()) dialog.Close();
        typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.Close();
    }
}
