using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Snapshots;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class DownloadQueueRenderingTests
{
    [AvaloniaFact]
    public async Task Failed_details_translate_in_place_and_copy_original_diagnostics()
    {
        using var directory = ViewModels.TempDirectory.Create();
        var rawError = "Game file hash does not match.";
        var queue = new DownloadQueueService(Path.Combine(directory.DirectoryPath, "download-queue.json"),
            new FailingExecutor(rawError), static () => false, TimeSpan.FromMilliseconds(10));
        await using var model = new MainViewModel(directory.DirectoryPath, downloadQueueOverride: queue)
        {
            CurrentPage = "Downloads", CurrentDownloadSection = "DownloadQueue"
        };
        model.SelectedLanguage = new(UiLanguage.English, "English");
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var window = new MainWindow { Width = 1100, Height = 800 };
        window.Show();
        window.DataContext = model;
        try
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(Group("localized-error"));
            await queue.WaitForIdleAsync();
            await UiInteraction.UntilAsync(() => model.DownloadCenter.DownloadQueueGroups.SingleOrDefault()?.State == DownloadQueueGroupState.Failed);
            UiInteraction.Layout(window);
            var group = Assert.Single(model.DownloadCenter.DownloadQueueGroups);
            var details = Assert.Single(window.GetVisualDescendants().OfType<Expander>(), expander =>
                expander.IsEffectivelyVisible && expander.Header is TextBlock title && title.Text == model.Loc["QueueDetails"]);
            var toggle = Assert.Single(details.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
                button => button.IsEffectivelyVisible);
            UiInteraction.Click(window, toggle);
            Assert.True(details.IsExpanded);
            Assert.Equal(2, ErrorLabels(rawError));

            model.SelectedLanguage = new(UiLanguage.SimplifiedChinese, "简体中文");
            UiInteraction.Layout(window);
            Assert.True(details.IsExpanded);
            Assert.Equal(0, ErrorLabels(rawError));
            Assert.Equal(2, ErrorLabels("游戏文件哈希不匹配。"));
            UiInteraction.Capture(window, "download-error-zh");

            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            DownloadQueueGroupItemViewModel.ClipboardResolverOverride = () => clipboard;
            var copy = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible && ReferenceEquals(button.Command, group.CopyErrorCommand));
            UiInteraction.Click(window, copy);
            await group.CopyErrorCommand.ExecutionTask!;
            Assert.Equal(rawError, await clipboard.TryGetTextAsync());
            Assert.Equal(rawError, Assert.Single(queue.Groups).Error);
            Assert.Equal(rawError, Assert.Single(queue.Groups[0].Items).Error);
        }
        finally
        {
            DownloadQueueGroupItemViewModel.ClipboardResolverOverride = null;
            typeof(MainWindow).GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
        }

        int ErrorLabels(string text) => window.GetVisualDescendants().OfType<TextBlock>()
            .Count(label => label.IsEffectivelyVisible && label.Text == text);
    }

    [AvaloniaTheory]
    [InlineData("retry")]
    [InlineData("clear")]
    [InlineData("pause-resume")]
    public async Task Queue_toolbar_buttons_update_after_queue_changes_and_execute_real_clicks(string action)
    {
        using var directory = ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        var failure = new FailingExecutor();
        IDownloadQueueExecutor executor = action switch
        {
            "retry" => failure,
            "clear" => new CompletingExecutor(),
            _ => new BlockingExecutor()
        };
        var queue = new DownloadQueueService(Path.Combine(root, "download-queue.json"), executor,
            static () => false, TimeSpan.FromMilliseconds(10));
        await using var model = new MainViewModel(root, downloadQueueOverride: queue)
        {
            CurrentPage = "Downloads", CurrentDownloadSection = "DownloadQueue",
            VersionRoot = Path.Combine(root, "versions")
        };
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = model;
        try
        {
            await queue.InitializeAsync();
            UiInteraction.Layout(window);
            var center = model.DownloadCenter;
            var retry = Find("QueueRetryAll");
            var pause = Find("QueuePauseAll");
            var resume = Find("QueueResumeAll");
            var clear = Find("QueueClearCompleted");
            Assert.All(new[] { retry, pause, resume, clear }, button => Assert.False(button.IsEffectivelyEnabled));
            var group = action == "pause-resume"
                ? SteamDownloadQueueGroupFactory.Create("public", "Fixture", null, model.VersionRoot, "steam")
                : Group("toolbar");
            await queue.EnqueueAsync(group);
            if (action == "pause-resume")
            {
                await UiInteraction.UntilAsync(() => center.DownloadQueueGroups.SingleOrDefault()?.State == DownloadQueueGroupState.Running);
                Assert.True(center.CanPauseAll);
                Assert.True(pause.IsEffectivelyEnabled);
                Assert.False(resume.IsEffectivelyEnabled);
                UiInteraction.Click(window, pause);
                await UiInteraction.UntilAsync(() => center.CanResumeAll);
                Assert.True(queue.Groups.Single().IsUserPaused);
                Assert.Equal(model.Loc["QueueStatePaused"], center.DownloadQueueGroups.Single().StageText);
                Assert.True(resume.IsEffectivelyEnabled);
                Assert.False(pause.IsEffectivelyEnabled);
                UiInteraction.Click(window, resume);
                await UiInteraction.UntilAsync(() => center.DownloadQueueGroups.SingleOrDefault()?.State == DownloadQueueGroupState.Running);
                Assert.True(pause.IsEffectivelyEnabled);
                Assert.False(resume.IsEffectivelyEnabled);
                await queue.CancelAsync(group.Id);
                await UiInteraction.UntilAsync(() => center.DownloadQueueGroups.SingleOrDefault()?.State == DownloadQueueGroupState.Canceled);
                Assert.False(pause.IsEffectivelyEnabled);
            }
            else
            {
                await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await UiInteraction.UntilAsync(() => center.DownloadQueueGroups.SingleOrDefault()?.State ==
                    (action == "retry" ? DownloadQueueGroupState.Failed : DownloadQueueGroupState.Completed));
                var button = action == "retry" ? retry : clear;
                Assert.True(button.Command!.CanExecute(null));
                Assert.True(button.IsEffectivelyEnabled);
                UiInteraction.Click(window, button);
                if (action == "retry")
                {
                    await UiInteraction.UntilAsync(() => failure.TransferCalls == 2);
                    await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(DownloadQueueGroupState.Failed, queue.Groups.Single().State);
                }
                else
                {
                    await UiInteraction.UntilAsync(() => center.DownloadQueueGroups.Count == 0);
                    Assert.Empty(queue.Groups);
                    Assert.False(clear.IsEffectivelyEnabled);
                    Assert.False(clear.IsEffectivelyVisible);
                }
            }
            Assert.Null(model.ErrorMessage);
        }
        finally
        {
            typeof(MainWindow).GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
        }

        Button Find(string key) => window.GetVisualDescendants().OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == model.Loc[key]);
    }

    [AvaloniaFact]
    public async Task Offline_queue_keeps_individual_cancel_visible_and_preserves_other_downloads()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-offline-cancel", Guid.NewGuid().ToString("N"));
        var policy = new NetworkPolicy(isOffline: true);
        var executor = new CompletingExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"), executor, static () => false,
            TimeSpan.FromMilliseconds(10), networkPolicy: policy);
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "DownloadQueue"
        };
        var window = new MainWindow { Width = 900, Height = 600, DataContext = viewModel };
        window.Show();
        try
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(Group("offline-first"));
            await queue.EnqueueAsync(Group("offline-second"));
            await WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return viewModel.DownloadCenter.DownloadQueueGroups.Count == 2;
            });

            var cancel = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                ReferenceEquals(button.Command, viewModel.DownloadCenter.CancelQueuedDownloadCommand)
                && Equals(button.CommandParameter, "offline-first"));
            Assert.True(cancel.IsEffectivelyVisible);
            Assert.True(cancel.IsEnabled);
            cancel.Command!.Execute(cancel.CommandParameter);
            await WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return viewModel.DownloadCenter.DownloadQueueGroups.Single(group => group.Id == "offline-first").State
                    == DownloadQueueGroupState.Canceled;
            });
            Assert.False(cancel.IsEffectivelyVisible);
            Assert.Equal(DownloadQueueGroupState.WaitingForNetwork,
                queue.Groups.Single(group => group.Id == "offline-second").State);

            policy.SetOffline(false);
            await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(DownloadQueueGroupState.Canceled,
                queue.Groups.Single(group => group.Id == "offline-first").State);
            Assert.Equal(DownloadQueueGroupState.Completed,
                queue.Groups.Single(group => group.Id == "offline-second").State);
            Assert.Equal(1, executor.TransferCalls);
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Closing_with_active_download_requires_confirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-close", Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(root, "download-queue.json");
        var executor = new BlockingExecutor();
        var queue = new DownloadQueueService(
            storePath,
            executor,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(
            root,
            downloadQueueOverride: queue);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(new DownloadQueueGroup
        {
            Id = "active-group",
            DeduplicationKey = "practice:mod:feature",
            Name = "Feature",
            TargetInstanceId = "practice",
            TargetInstanceName = "Practice",
            TargetInstanceRoot = "C:\\Games\\Practice",
            CreatedAt = DateTimeOffset.UtcNow,
            Items =
            [
                new DownloadQueueItem
                {
                    Id = "active-item",
                    Name = "Feature",
                    PackageId = "feature",
                    State = DownloadQueueItemState.Pending,
                    TotalBytes = 100
                }
            ]
        });
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var attempt = 0; attempt < 50 && !viewModel.DownloadCenter.HasUnfinishedDownloads; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        try
        {
            window.Close();
            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            }

            Assert.True(window.IsVisible);
            var dialog = Assert.Single(dialogs);
            var confirm = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == viewModel.Loc["Confirm"]);
            Assert.NotNull(confirm.Command);
            confirm.Command.Execute(confirm.CommandParameter);
            for (var attempt = 0; attempt < 100 && window.IsVisible; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.False(window.IsVisible);

            var resumedExecutor = new CompletingExecutor();
            await using var resumedQueue = new DownloadQueueService(
                storePath,
                resumedExecutor,
                static () => false,
                TimeSpan.FromMilliseconds(10));
            await resumedQueue.InitializeAsync();
            await resumedQueue.WaitForIdleAsync();
            Assert.Equal(1, resumedExecutor.TransferCalls);
            Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(resumedQueue.Groups).State);
        }
        finally
        {
            if (window.IsVisible)
            {
                typeof(MainWindow)
                    .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(window, true);
                window.Close();
                await viewModel.DisposeAsync();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Canceling_close_confirmation_keeps_window_open()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-close-cancel", Guid.NewGuid().ToString("N"));
        var executor = new BlockingExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"),
            executor,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-close"));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return viewModel.DownloadCenter.HasUnfinishedDownloads;
        });

        try
        {
            window.Close();
            var dialog = await WaitForDialogAsync(window);
            var cancel = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == viewModel.Loc["Cancel"]);
            cancel.Command!.Execute(cancel.CommandParameter);
            await WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return !window.GetVisualDescendants().OfType<CustomDialogControl>().Any();
            });

            Assert.True(window.IsVisible);
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Updating_with_active_download_waits_for_close_confirmation_before_starting()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-update-close", Guid.NewGuid().ToString("N"));
        var executor = new BlockingExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"),
            executor,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        // Startup can open the first-run dialog while this test waits for the download warning.
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("update-cancel"));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return viewModel.DownloadCenter.HasUnfinishedDownloads;
        });

        var started = false;
        try
        {
            Task<bool> update = window.StartApplicationUpdateAsync(
                viewModel,
                _ =>
                {
                    started = true;
                    return Task.FromResult(true);
                });
            var dialog = await WaitForDialogAsync(window);

            Assert.False(started);
            var cancel = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == viewModel.Loc["Cancel"]);
            cancel.Command!.Execute(cancel.CommandParameter);

            Assert.False(await update);
            Assert.False(started);
            Assert.True(window.IsVisible);

            var editor = new SaveEditorViewModel(new NamedSnapshotService(root), "test", null, "Practice")
                { IsLoaded = true, IsDirty = true };
            viewModel.SaveEditor = editor;
            update = window.StartApplicationUpdateAsync(viewModel, _ =>
            {
                started = true;
                return Task.FromResult(true);
            });
            var downloads = await WaitForDialogAsync(window);
            var firstChoice = Assert.IsType<ConfirmationDialogViewModel>(downloads.DataContext);
            Assert.Equal(viewModel.Loc["ConfirmCloseDownloadsTitle"], firstChoice.Title);
            firstChoice.ConfirmCommand.Execute(null);
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<CustomDialogControl>()
                .Any(d => d.DataContext is ConfirmationDialogViewModel { HasAlternate: true }));
            var save = window.GetVisualDescendants().OfType<CustomDialogControl>()
                .Select(d => d.DataContext).OfType<ConfirmationDialogViewModel>().Single(d => d.HasAlternate);
            save.CancelCommand.Execute(null);
            Assert.False(await update);
            Assert.False(started);
            Assert.True(window.IsVisible && editor.IsDirty && viewModel.DownloadCenter.HasUnfinishedDownloads);
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Confirming_update_close_starts_updater_and_closes_without_second_confirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-update-confirm", Guid.NewGuid().ToString("N"));
        var executor = new BlockingExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"),
            executor,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("update-confirm"));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return viewModel.DownloadCenter.HasUnfinishedDownloads;
        });

        var started = false;
        try
        {
            Task<bool> update = window.StartApplicationUpdateAsync(
                viewModel,
                _ =>
                {
                    started = true;
                    return Task.FromResult(true);
                });
            var dialog = await WaitForDialogAsync(window);
            var confirm = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == viewModel.Loc["Confirm"]);
            confirm.Command!.Execute(confirm.CommandParameter);

            Assert.True(await update);
            await WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return !window.IsVisible;
            });
            Assert.True(started);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<CustomDialogControl>(), dialog =>
                dialog.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.Text == viewModel.Loc["ConfirmCloseDownloadsTitle"]));
        }
        finally
        {
            if (window.IsVisible)
            {
                typeof(MainWindow)
                    .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(window, true);
                window.Close();
                await viewModel.DisposeAsync();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Failed_download_requires_close_confirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-close-failed", Guid.NewGuid().ToString("N"));
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"),
            new FailingExecutor(),
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "DownloadQueue"
        };
        viewModel.Loc.Apply(Crystalfly.Core.Configuration.UiLanguage.SimplifiedChinese);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("failed-close"));
        await queue.WaitForIdleAsync();
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return viewModel.DownloadCenter.DownloadQueueGroups.SingleOrDefault()?.State
                == DownloadQueueGroupState.Failed;
        });

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var groupViewModel = Assert.Single(viewModel.DownloadCenter.DownloadQueueGroups);
            var visibleTexts = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text)
                .ToArray();
            Assert.Contains(groupViewModel.ErrorSummaryText, visibleTexts);
            Assert.DoesNotContain(groupViewModel.Error!, visibleTexts);
            Assert.True(groupViewModel.CanRetry);
            Assert.True(groupViewModel.CanCancel);
            var retryAll = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                ReferenceEquals(button.Command, viewModel.DownloadCenter.RetryAllCommand));
            Assert.True(retryAll.IsEffectivelyEnabled);

            var details = Assert.Single(window.GetVisualDescendants().OfType<Expander>(), expander =>
                expander.Header is TextBlock header && header.Text == viewModel.Loc["QueueDetails"]);
            Assert.False(details.IsExpanded);
            details.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.IsEffectivelyVisible && text.Text == groupViewModel.Error);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible && ReferenceEquals(button.Command, groupViewModel.CopyErrorCommand));

            window.Close();
            var dialog = await WaitForDialogAsync(window);

            Assert.True(window.IsVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text == viewModel.Loc["ConfirmCloseDownloadsTitle"]);
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Failed_download_icon_buttons_are_uniform_36px_squares_without_icon_clipping()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-queue-icons", Guid.NewGuid().ToString("N"));
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"),
            new FailingExecutor(),
            static () => false,
            TimeSpan.FromMilliseconds(10));
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "DownloadQueue"
        };
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("failed-icons"));
        await queue.WaitForIdleAsync();
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return viewModel.DownloadCenter.DownloadQueueGroups.SingleOrDefault()?.State
                == DownloadQueueGroupState.Failed;
        });

        try
        {
            var groupViewModel = Assert.Single(viewModel.DownloadCenter.DownloadQueueGroups);
            var details = Assert.Single(window.GetVisualDescendants().OfType<Expander>(), expander =>
                expander.Header is TextBlock header && header.Text == viewModel.Loc["QueueDetails"]);
            details.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var retry = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible
                && ReferenceEquals(button.Command, viewModel.DownloadCenter.RetryQueuedDownloadCommand));
            var cancel = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible
                && ReferenceEquals(button.Command, viewModel.DownloadCenter.CancelQueuedDownloadCommand));
            var copyError = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible
                && ReferenceEquals(button.Command, groupViewModel.CopyErrorCommand));

            foreach (var button in new[] { retry, cancel, copyError })
            {
                Assert.Contains("cfp-icon", button.Classes);
                Assert.DoesNotContain("cfp-secondary", button.Classes);
                Assert.Equal(default(Thickness), button.Padding);
                Assert.Equal(0, button.MinHeight);
                Assert.InRange(Math.Abs(button.Bounds.Width - 36), 0, 0.5);
                Assert.InRange(Math.Abs(button.Bounds.Height - 36), 0, 0.5);

                var icon = Assert.Single(button.GetVisualDescendants().OfType<Control>(), control =>
                    control.IsEffectivelyVisible && control.GetType().Name == "LucideIcon");
                var iconOrigin = Assert.IsType<Point>(icon.TranslatePoint(default, button));
                Assert.True(iconOrigin.X >= -0.5 && iconOrigin.Y >= -0.5);
                Assert.True(iconOrigin.X + icon.Bounds.Width <= button.Bounds.Width + 0.5);
                Assert.True(iconOrigin.Y + icon.Bounds.Height <= button.Bounds.Height + 0.5);
                Assert.True(icon.Bounds.Width >= 14.5 && icon.Bounds.Height >= 14.5);
            }
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Title_bar_download_shortcut_replaces_fab_and_hides_on_download_queue_page()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-titlebar-dl", Guid.NewGuid().ToString("N"));
        var policy = new NetworkPolicy(isOffline: true);
        var executor = new CompletingExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(root, "download-queue.json"), executor, static () => false,
            TimeSpan.FromMilliseconds(10), networkPolicy: policy);
        var viewModel = new MainViewModel(root, downloadQueueOverride: queue)
        {
            CurrentPage = "Launch"
        };
        var window = new MainWindow { Width = 900, Height = 600, DataContext = viewModel };
        window.Show();
        try
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(Group("shortcut-1"));
            await WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return viewModel.DownloadCenter.HasActiveDownloads;
            });

            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("cfp-download-fab"));

            var shortcut = window.FindControl<Button>("TitleBarDownloadsButton");
            Assert.NotNull(shortcut);
            Assert.True(shortcut!.IsEffectivelyVisible);

            viewModel.CurrentPage = "Downloads";
            viewModel.CurrentDownloadSection = "DownloadQueue";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(shortcut.IsEffectivelyVisible);
        }
        finally
        {
            typeof(MainWindow)
                .GetField("closeAfterDispose", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(window, true);
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class BlockingExecutor : IDownloadQueueExecutor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            await networkGate.WaitAsync(cancellationToken);
            try
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                networkGate.Release();
            }
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CompletingExecutor : IDownloadQueueExecutor
    {
        private int transferCalls;

        public int TransferCalls => Volatile.Read(ref transferCalls);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            await networkGate.WaitAsync(cancellationToken);
            try
            {
                Interlocked.Increment(ref transferCalls);
            }
            finally
            {
                networkGate.Release();
            }
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingExecutor(string errorMessage = "Package is invalid.") : IDownloadQueueExecutor
    {
        private int transferCalls;

        public int TransferCalls => Volatile.Read(ref transferCalls);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            await networkGate.WaitAsync(cancellationToken);
            try
            {
                Interlocked.Increment(ref transferCalls);
                throw new InvalidDataException(errorMessage);
            }
            finally
            {
                networkGate.Release();
            }
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static DownloadQueueGroup Group(string id) => new()
    {
        Id = id,
        DeduplicationKey = $"practice:mod:{id}",
        Name = "Feature",
        TargetInstanceId = "practice",
        TargetInstanceName = "Practice",
        TargetInstanceRoot = "C:\\Games\\Practice",
        CreatedAt = DateTimeOffset.UtcNow,
        Items =
        [
            new DownloadQueueItem
            {
                Id = $"{id}-item",
                Name = "Feature",
                PackageId = "feature",
                State = DownloadQueueItemState.Pending,
                TotalBytes = 100
            }
        ]
    };

    private static async Task<CustomDialogControl> WaitForDialogAsync(MainWindow window)
    {
        CustomDialogControl[] dialogs = [];
        await WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            return dialogs.Length > 0;
        });
        return Assert.Single(dialogs);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
