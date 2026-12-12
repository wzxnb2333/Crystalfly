using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Crystalfly.App.Tests.Ui;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class LaunchReliabilityTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crystalfly-launch-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Speedrun_card_launch_uses_its_own_instance_and_splits_after_selecting_another_version(bool silksong)
    {
        var lss = Path.Combine(root, "A.lss");
        var speedrun = (silksong ? await CreateSilksongInstanceAsync() : CreateInstance()) with
        {
            Purpose = silksong ? InstancePurpose.CustomSpeedrun : InstancePurpose.OfficialSpeedrun,
            SpeedrunTemplateId = silksong ? null : "runtime-patches-1578",
            SpeedrunLiveSplitPath = lss
        };
        var regular = new InstanceRecord
        {
            Id = "regular-b", Name = "B", GameId = speedrun.GameId, BuildId = "unknown",
            RootPath = Path.Combine(Path.GetDirectoryName(speedrun.RootPath)!, "B")
        };
        var game = GameDefinition.Get(regular.GameId);
        Directory.CreateDirectory(Path.Combine(regular.RootPath, game.DataDirectoryName));
        Directory.CreateDirectory(Path.Combine(GetStateRoot(regular), "local-low"));
        await File.WriteAllTextAsync(Path.Combine(regular.RootPath, game.ExecutableName), "game");
        await File.WriteAllTextAsync(Path.Combine(regular.RootPath, game.GlobalGameManagersPath), "data");
        await File.WriteAllTextAsync(lss, "<Run />");
        await InstanceSidecar.SaveAsync(speedrun);
        await InstanceSidecar.SaveAsync(regular);
        var launched = new List<InstanceRecord?>();
        var opened = new List<string>();
        MainViewModel? current = null;
        await using var model = CreateViewModel(speedrun, () =>
        {
            launched.Add(current?.SelectedInstance?.Record);
            return Task.CompletedTask;
        }, openLiveSplit: opened.Add);
        current = model;
        var card = new InstanceItemViewModel(speedrun, speedrun.BuildId, "Vanilla", 0);
        var other = new InstanceItemViewModel(regular, regular.BuildId, "Vanilla", 0);
        model.Instances.Instances.Add(card);
        model.Instances.Instances.Add(other);
        model.Instances.SpeedrunInstances.Add(card);
        model.SelectPageCommand.Execute("Speedrun");
        model.SelectedSpeedrunInstance = card;
        model.SelectPageCommand.Execute("Versions");
        model.Instances.SelectInstanceForLaunchCommand.Execute(other);
        await WaitUntilAsync(() => !model.IsLoadingInstanceDetails);
        model.SelectPageCommand.Execute("Speedrun");
        Assert.Equal(regular, model.SelectedInstance?.Record);
        Assert.Equal(speedrun, model.SelectedSpeedrunInstance?.Record);

        // A missing/stale command parameter must never fall back to the general launcher.
        await model.LaunchSpeedrunGameCommand.ExecuteAsync(null);
        await model.LaunchSpeedrunGameCommand.ExecuteAsync(other);
        await model.LaunchSpeedrunGameCommand.ExecuteAsync(card with { Record = speedrun with { RootPath = regular.RootPath } });
        Assert.Empty(launched);
        Assert.Empty(opened);
        Assert.Equal(regular, model.SelectedInstance?.Record);

        await model.LaunchSpeedrunGameCommand.ExecuteAsync(card);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(speedrun, Assert.Single(launched));
        Assert.Equal(lss, Assert.Single(opened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dirty_config_is_preserved_until_saved_or_reset_before_launch(bool force)
    {
        var record = CreateInstance();
        var launches = 0;
        await using var model = CreateViewModel(record, () => { launches++; return Task.CompletedTask; });
        model.SelectPageCommand.Execute("Manage");
        model.SelectManageTabCommand.Execute("Config");
        await WaitUntilAsync(() => model.GameConfig?.IsLoaded == true);
        var config = Assert.IsType<GameConfigViewModel>(model.GameConfig);
        config.UseDisplaySettings = true;
        config.DisplayWidth = 2560;
        config.ReducedCameraShake = 0.84;
        model.SelectPageCommand.Execute("Launch");
        var command = force ? model.ForceLaunchGameCommand : model.LaunchGameCommand;
        await command.ExecuteAsync(null);
        Assert.Equal(0, launches);
        Assert.Equal("Manage", model.CurrentPage);
        Assert.Equal("Config", model.CurrentManageTab);
        Assert.Equal(model.Loc["ConfigSaveBeforeLaunch"], model.ErrorMessage);
        Assert.Same(config, model.GameConfig);
        Assert.True(config.IsDirty);
        Assert.Equal(2560, config.DisplayWidth);
        Assert.Equal(0.84, config.ReducedCameraShake);

        await config.ResetCommand.ExecuteAsync(null);
        model.SelectPageCommand.Execute("Launch");
        await command.ExecuteAsync(null);
        Assert.Equal(1, launches);
    }

    [AvaloniaFact]
    public async Task Confirmed_protocol_launch_cannot_discard_another_instances_config_draft()
    {
        var first = CreateInstance();
        var second = first with
        {
            Id = "second", Name = "Second", RootPath = Path.Combine(Path.GetDirectoryName(first.RootPath)!, "Second")
        };
        Directory.CreateDirectory(Path.Combine(second.RootPath, "hollow_knight_Data"));
        File.WriteAllText(Path.Combine(second.RootPath, "hollow_knight.exe"), "game");
        File.WriteAllText(Path.Combine(second.RootPath, "hollow_knight_Data", "globalgamemanagers"), "data");
        Directory.CreateDirectory(Path.Combine(GetStateRoot(second), "local-low"));
        await InstanceSidecar.SaveAsync(first);
        await InstanceSidecar.SaveAsync(second);
        var launches = 0;
        await using var model = CreateViewModel(first, () => { launches++; return Task.CompletedTask; });
        model.Instances.Instances.Add(model.SelectedInstance!);
        model.Instances.Instances.Add(new InstanceItemViewModel(second, second.BuildId, "Vanilla", 0));
        model.SelectPageCommand.Execute("Manage");
        model.SelectManageTabCommand.Execute("Config");
        await UiInteraction.UntilAsync(() => model.GameConfig?.IsLoaded == true);
        var draft = model.GameConfig!;
        draft.UseDisplaySettings = true;
        draft.DisplayWidth = 2560;
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            window.ResumeExternalCommands();
            window.EnqueueExternalMessage($"crystalfly://instance/launch?id={second.Id}");
            await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<ConfirmationDialogView>().Any());
            var prompt = Assert.Single(window.GetVisualDescendants().OfType<ConfirmationDialogView>());
            var confirmation = Assert.IsType<ConfirmationDialogViewModel>(prompt.DataContext);
            Assert.Contains(second.Name, confirmation.Target);
            UiInteraction.Click(window, prompt.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == confirmation.ConfirmCommand));
            await UiInteraction.UntilAsync(() => !model.IsExternalCommandRunning && !model.IsBusy
                && (launches > 0 || !string.IsNullOrEmpty(model.ErrorMessage)) && !prompt.IsAttachedToVisualTree());
            Assert.Equal(0, launches);
            Assert.Equal(first.Id, model.SelectedInstance?.Id);
            Assert.Same(draft, model.GameConfig);
            Assert.True(draft.IsDirty);
            Assert.Equal(2560, draft.DisplayWidth);
            Assert.Equal(model.Loc["ConfigSaveBeforeLaunch"], model.ErrorMessage);
        }
        finally
        {
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Protocol_launch_unlocks_navigation_after_registration_but_remains_serial_until_exit()
    {
        var record = CreateInstance();
        var message = $"crystalfly://instance/launch?id={record.Id}";
        var command = ProtocolCommandParser.Parse(message);
        var transitions = new List<(bool Locked, bool Tracked)>();
        StreamWriter? input = null;
        MainViewModel? current = null;
        var lockedAtSpawn = false;
        await using var model = CreateViewModel(record, null, info =>
        {
            lockedAtSpawn = current is { IsExternalCommandRunning: true, IsWorkspaceEnabled: false, IsGameRunning: false };
            Assert.Equal(record.RootPath, info.WorkingDirectory);
            var child = StartInputFixture();
            input = child.StandardInput;
            return child;
        });
        current = model;
        model.Instances.Instances.Add(model.SelectedInstance!);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsExternalCommandRunning))
                transitions.Add((model.IsExternalCommandRunning, model.IsGameRunning && model.IsSelectedInstanceRunning));
        };
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            window.ResumeExternalCommands();
            window.EnqueueExternalMessage(message);
            await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<ConfirmationDialogView>().Any());
            var prompt = Assert.Single(window.GetVisualDescendants().OfType<ConfirmationDialogView>());
            var confirmation = Assert.IsType<ConfirmationDialogViewModel>(prompt.DataContext);
            Assert.Contains(record.Name, confirmation.Target);
            Assert.Null(input);
            UiInteraction.Click(window, prompt.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == confirmation.ConfirmCommand));
            await UiInteraction.UntilAsync(() => model.IsGameRunning && !model.IsBusy && !prompt.IsAttachedToVisualTree());

            Assert.True(lockedAtSpawn);
            Assert.Equal([(true, false), (false, true)], transitions);
            Assert.True(model.CanNavigate);
            Assert.False(model.CanAttemptLaunch);
            Assert.False(model.CanExecuteProtocolCommand(command, out var reason));
            Assert.Equal(model.Loc["ExternalCommandGameRunning"], reason);
            var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => model.ExecuteProtocolCommandAsync(command));
            Assert.Equal(model.Loc["ExternalCommandBusy"], busy.Message);
            var navigation = window.FindControl<StackPanel>("TopNavigationButtons")!;
            Assert.True(navigation.IsEnabled);
            UiInteraction.Click(window, navigation.Children.OfType<Button>()
                .Single(button => Equals(button.CommandParameter, "Speedrun")));
            Assert.True(model.IsSpeedrunPage);

            // Incoming links wait at the window gate, unlike a direct service call.
            window.EnqueueExternalMessage(message);
            UiInteraction.Layout(window);
            Assert.Empty(window.GetVisualDescendants().OfType<ConfirmationDialogView>());
            input!.Close();
            await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<ConfirmationDialogView>().Any());
            var queued = Assert.Single(window.GetVisualDescendants().OfType<ConfirmationDialogView>());
            var next = Assert.IsType<ConfirmationDialogViewModel>(queued.DataContext);
            Assert.Contains(record.Name, next.Target);
            UiInteraction.Click(window, queued.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == next.CancelCommand));
            Assert.False(model.IsGameRunning);
            Assert.False(model.IsSelectedInstanceRunning);
            Assert.True(model.CanExecuteProtocolCommand(command, out _));
            Assert.True(model.CanNavigate);
            Assert.Equal([(true, false), (false, true)], transitions);
        }
        finally
        {
            input?.Close();
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }
    }

    [Fact]
    public async Task Protocol_launch_shutdown_joins_the_owned_task_once_without_terminating_the_game()
    {
        var record = CreateInstance();
        var command = ProtocolCommandParser.Parse($"crystalfly://instance/launch?id={record.Id}");
        var cleanups = 0;
        StreamWriter? input = null;
        Process? observer = null;
        await using var model = CreateViewModel(record, null, _ =>
        {
            var child = StartInputFixture();
            input = child.StandardInput;
            observer = Process.GetProcessById(child.Id);
            return child;
        }, disposeSteam: () => { cleanups++; return Task.CompletedTask; });
        model.Instances.Instances.Add(model.SelectedInstance!);
        var run = model.ExecuteProtocolCommandAsync(command);
        try
        {
            await WaitUntilAsync(() => model.IsGameRunning && !model.IsBusy);
            Assert.False(run.IsCompleted);
            var shutdown = model.DisposeAsync().AsTask();
            Assert.Same(shutdown, model.DisposeAsync().AsTask());
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(run.IsCompletedSuccessfully);
            Assert.Equal(1, cleanups);
            Assert.False(model.IsExternalCommandRunning);
            Assert.False(model.IsSelectedInstanceRunning);
            Assert.False(observer!.HasExited);
        }
        finally
        {
            input?.Close();
            if (observer is not null)
            {
                using (observer) await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Fact]
    public async Task Protocol_launch_failure_releases_the_workspace_without_registering_a_game()
    {
        var record = CreateInstance();
        var command = ProtocolCommandParser.Parse($"crystalfly://instance/launch?id={record.Id}");
        var attempts = 0;
        await using var model = CreateViewModel(record, null, _ => { attempts++; return null; });
        model.Instances.Instances.Add(model.SelectedInstance!);
        var transitions = new List<(bool Locked, bool Running)>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsExternalCommandRunning))
                transitions.Add((model.IsExternalCommandRunning, model.IsGameRunning));
        };

        await model.ExecuteProtocolCommandAsync(command);
        Assert.Equal(1, attempts);
        Assert.NotNull(model.ErrorMessage);
        Assert.Equal([(true, false), (false, false)], transitions);
        Assert.False(model.IsSelectedInstanceRunning);
        Assert.True(model.CanNavigate);
        Assert.True(model.CanExecuteProtocolCommand(command, out _));
    }

    private static Process StartInputFixture()
    {
        // A fixture process that exits on EOF, independent of game installs and timing.
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/D /Q /C set /p wait=")
            : new ProcessStartInfo("/bin/cat");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        return Process.Start(info)!;
    }

    [Fact]
    public async Task Exiting_game_reopens_config_after_a_running_preflight_snapshot()
    {
        var record = CreateInstance();
        StreamWriter? input = null;
        await using var model = CreateViewModel(record, null, _ =>
        {
            var child = StartInputFixture();
            input = child.StandardInput;
            return child;
        });
        model.SelectPageCommand.Execute("Manage");
        model.SelectManageTabCommand.Execute("Config");
        await WaitUntilAsync(() => model.GameConfig?.IsLoaded == true);
        var run = model.LaunchGameCommand.ExecuteAsync(null);
        try
        {
            await WaitUntilAsync(() => model.IsGameRunning && !model.IsBusy);
            Assert.Null(model.GameConfig);
            model.LaunchPreflight = LaunchPreflightEvaluator.Evaluate(
                false, true, LoaderState.Vanilla, [], true, true, gameProcessRunning: true);
        }
        finally
        {
            input?.Close();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(model.IsSelectedInstanceRunning);
        Assert.Equal("Config", model.CurrentManageTab);
        Assert.True(model.GameConfig?.IsLoaded);
    }

    [Fact]
    public async Task Running_game_opens_its_bound_lss_without_waiting_for_game_exit()
    {
        var lss = Path.Combine(root, "splits.lss");
        var record = CreateInstance() with { Purpose = InstancePurpose.OfficialSpeedrun, SpeedrunLiveSplitPath = lss };
        await File.WriteAllTextAsync(lss, "<Run />");
        Process? child = null;
        var opened = new List<string>();
        await using var model = CreateViewModel(record, null, _ =>
        {
            var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command"); info.ArgumentList.Add("Start-Sleep -Seconds 30");
            return child = Process.Start(info)!;
        }, openLiveSplit: opened.Add);
        var run = model.LaunchGameCommand.ExecuteAsync(null);
        try
        {
            await WaitUntilAsync(() => opened.Count == 1);
            Assert.Equal(lss, opened[0]);
            Assert.True(model.IsGameRunning);
            Assert.False(run.IsCompleted);
            await model.LaunchGameCommand.ExecuteAsync(null);
            Assert.Single(opened);
        }
        finally
        {
            if (child is not null && !child.HasExited) child.Kill();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Bound_lss_opens_only_after_a_successful_game_start(bool gameFails, bool force)
    {
        var lss = Path.Combine(root, "练习 分段.lss");
        var record = CreateInstance() with { Purpose = InstancePurpose.OfficialSpeedrun, SpeedrunLiveSplitPath = lss };
        await File.WriteAllTextAsync(lss, "<Run />");
        var actions = new List<string>();
        await using var model = CreateViewModel(record, () =>
        {
            actions.Add("game");
            if (gameFails) throw new Win32Exception(2);
            return Task.CompletedTask;
        }, openLiveSplit: path => actions.Add(path));
        await (force ? model.ForceLaunchGameCommand : model.LaunchGameCommand).ExecuteAsync(null);
        Assert.Equal(gameFails ? new[] { "game" } : new[] { "game", lss }, actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_lss_or_missing_file_association_does_not_turn_game_start_into_failure(bool missing)
    {
        var lss = Path.Combine(root, "splits.lss");
        var record = CreateInstance() with { Purpose = InstancePurpose.OfficialSpeedrun, SpeedrunLiveSplitPath = lss };
        if (!missing) await File.WriteAllTextAsync(lss, "<Run />");
        var started = false;
        var openAttempts = 0;
        await using var model = CreateViewModel(record, () => { started = true; return Task.CompletedTask; },
            openLiveSplit: _ => { openAttempts++; throw new Win32Exception(1155); });
        await model.LaunchGameCommand.ExecuteAsync(null);
        Assert.True(started);
        Assert.Equal(missing ? 0 : 1, openAttempts);
        Assert.Contains("游戏已启动", model.ErrorMessage);
        Assert.False(model.IsBusy);
    }

    [Fact]
    public async Task LiveSplit_binding_saves_changes_rejects_other_extensions_and_unbinds()
    {
        var record = CreateInstance() with { Purpose = InstancePurpose.OfficialSpeedrun };
        await InstanceSidecar.SaveAsync(record);
        var first = Path.Combine(root, "first.lss");
        var second = Path.Combine(root, "second.lss");
        await File.WriteAllTextAsync(first, "<Run />");
        await File.WriteAllTextAsync(second, "<Run />");
        await using var model = CreateViewModel(record, () => Task.CompletedTask);
        await model.BindSpeedrunLiveSplitAsync(record, first);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(first, (await InstanceSidecar.LoadAsync(record.RootPath))!.SpeedrunLiveSplitPath);
        await model.BindSpeedrunLiveSplitAsync(record, second);
        Assert.Equal(second, (await InstanceSidecar.LoadAsync(record.RootPath))!.SpeedrunLiveSplitPath);
        await model.BindSpeedrunLiveSplitAsync(record, Path.Combine(record.RootPath, "hollow_knight.exe"));
        Assert.NotNull(model.ErrorMessage);
        Assert.Equal(second, (await InstanceSidecar.LoadAsync(record.RootPath))!.SpeedrunLiveSplitPath);
        await model.BindSpeedrunLiveSplitAsync(record, null);
        Assert.Null(model.ErrorMessage);
        Assert.Null((await InstanceSidecar.LoadAsync(record.RootPath))!.SpeedrunLiveSplitPath);
    }

    [Fact]
    public async Task Different_instances_can_run_together_and_exiting_one_does_not_unlock_the_other()
    {
        var first = CreateInstance();
        var second = first with { Id = "second", Name = "Second", RootPath = Path.Combine(Path.GetDirectoryName(first.RootPath)!, "Second") };
        Directory.CreateDirectory(Path.Combine(second.RootPath, "hollow_knight_Data"));
        File.Copy(Path.Combine(first.RootPath, "hollow_knight.exe"), Path.Combine(second.RootPath, "hollow_knight.exe"));
        File.Copy(Path.Combine(first.RootPath, "hollow_knight_Data", "globalgamemanagers"), Path.Combine(second.RootPath, "hollow_knight_Data", "globalgamemanagers"));
        Directory.CreateDirectory(Path.Combine(GetStateRoot(second), "local-low"));
        var children = new List<Process>();
        await using var model = CreateViewModel(first, null, _ =>
        {
            var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command"); info.ArgumentList.Add("Start-Sleep -Seconds 60");
            var process = Process.Start(info)!;
            children.Add(process);
            return process;
        });
        Task? firstRun = null, secondRun = null;
        try
        {
            firstRun = model.LaunchGameCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => model.IsGameRunning && !model.IsBusy);
            Assert.True(model.CanNavigate);
            Assert.False(model.CanAttemptLaunch);
            await model.LaunchGameCommand.ExecuteAsync(null);
            Assert.Single(children);
            model.SelectPageCommand.Execute("Speedrun");
            Assert.Equal("Speedrun", model.CurrentPage);
            typeof(MainViewModel).GetField("<SelectedInstance>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(model, new InstanceItemViewModel(second, second.BuildId, "Vanilla", 0));
            model.SelectManageTabCommand.Execute("Config");
            await WaitUntilAsync(() => model.GameConfig?.IsLoaded == true);
            Assert.NotNull(model.GameConfig);
            secondRun = model.LaunchGameCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => children.Count == 2 && !model.IsBusy);
            Assert.True(model.IsSelectedInstanceRunning);
            Assert.Null(model.GameConfig);
            children[0].Kill();
            await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(model.IsGameRunning);
            Assert.True(model.IsSelectedInstanceRunning);
            Assert.False(model.CanAttemptLaunch);
            // Closing the launcher must not wait for or terminate the remaining game.
            var remainingId = children[1].Id;
            await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await secondRun.WaitAsync(TimeSpan.FromSeconds(10));
            using var remaining = Process.GetProcessById(remainingId);
            Assert.False(remaining.HasExited);
            remaining.Kill();
            remaining.WaitForExit();
        }
        finally
        {
            foreach (var child in children)
            {
                try { if (!child.HasExited) child.Kill(); }
                catch (InvalidOperationException) { }
            }
            if (firstRun is not null) await firstRun;
            if (secondRun is not null) await secondRun;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Failed_launch_recheck_does_not_reuse_a_previous_success(bool force, bool corruptJson)
    {
        var record = CreateInstance();
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(1, launched);
        Assert.True(viewModel.LaunchPreflight.CanLaunchNormally);
        launched = 0;
        var receiptPath = Path.Combine(GetStateRoot(record), "loader.json");
        await File.WriteAllTextAsync(receiptPath, corruptJson ? "{broken" : "{}");
        using var lockedReceipt = corruptJson ? null : new FileStream(receiptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await (force ? viewModel.ForceLaunchGameCommand : viewModel.LaunchGameCommand).ExecuteAsync(null);

        Assert.Equal(0, launched);
        Assert.False(viewModel.LaunchPreflight.CanAttemptLaunch);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnected_disk_cannot_reuse_a_previous_launch_check(bool force)
    {
        var record = CreateInstance();
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(1, launched);
        launched = 0;
        Directory.Move(viewModel.VersionRoot, viewModel.VersionRoot + "-disconnected");

        await (force ? viewModel.ForceLaunchGameCommand : viewModel.LaunchGameCommand).ExecuteAsync(null);

        Assert.Equal(0, launched);
        Assert.False(viewModel.LaunchPreflight.CanAttemptLaunch);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(193)]
    [InlineData(740)]
    [InlineData(1223)]
    public async Task Windows_start_failure_leaves_shared_and_instance_saves_untouched_and_allows_retry(int nativeError)
    {
        var record = CreateInstance();
        var shared = Path.Combine(root, "shared-saves");
        Directory.CreateDirectory(shared);
        await File.WriteAllTextAsync(Path.Combine(shared, "user1.dat"), "original-save");
        var isolatedSave = Path.Combine(GetStateRoot(record), "local-low", "user1.dat");
        await File.WriteAllTextAsync(isolatedSave, "instance-save");
        var attempts = 0;
        await using var viewModel = CreateViewModel(record, null, info =>
        {
            attempts++;
            Assert.Equal(record.RootPath, info.WorkingDirectory);
            Assert.Equal("original-save", File.ReadAllText(Path.Combine(shared, "user1.dat")));
            throw new Win32Exception(nativeError, "Simulated native start failure");
        });

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await viewModel.LaunchGameCommand.ExecuteAsync(null);

            Assert.Equal(attempt, attempts);
            Assert.False(viewModel.IsGameRunning);
            Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
            Assert.Equal("original-save", await File.ReadAllTextAsync(Path.Combine(shared, "user1.dat")));
            Assert.Equal("instance-save", await File.ReadAllTextAsync(isolatedSave));
            var isolation = new LocalLowIsolationService(shared, Path.Combine(viewModel.VersionRoot, ".crystalfly"));
            Assert.Empty(await isolation.RecoverPendingAsync());
        }
    }

    [Theory]
    [InlineData("build-b", "modding-api-77", true, false)]
    [InlineData("build-a", "modding-api-78", true, false)]
    [InlineData("build-a", "modding-api-78", false, true)]
    [InlineData("build-a", "modding-api-77", true, true)]
    public async Task Launch_checks_the_actual_loader_build_and_enabled_mod_combination(
        string buildId, string modLoaderId, bool modEnabled, bool allowed)
    {
        var record = CreateInstance() with { BuildId = buildId };
        await WriteLoaderAsync(record, verified: true);
        var installRoot = modEnabled
            ? "hollow_knight_Data/Managed/Mods/Example"
            : "hollow_knight_Data/Managed/Mods/Disabled/Example";
        var entry = installRoot + "/Example.dll";
        Directory.CreateDirectory(Path.Combine(record.RootPath, installRoot));
        await File.WriteAllTextAsync(Path.Combine(record.RootPath, entry), "mod");
        await AtomicJsonStore.WriteAsync(Path.Combine(GetStateRoot(record), "mods", "example.json"),
            new InstalledModReceipt
            {
                Id = "example", Name = "Example", Version = "1", LoaderId = modLoaderId,
                InstallRoot = installRoot, Enabled = modEnabled, EntryFiles = [entry],
                Files = [new InstalledFileReceipt { RelativePath = entry, Sha256 = Hash("mod") }]
            });
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        SetCatalog(viewModel);

        await viewModel.LaunchGameCommand.ExecuteAsync(null);

        Assert.Equal(allowed ? 1 : 0, launched);
        Assert.Equal(allowed, viewModel.LaunchPreflight.CanLaunchNormally);
        if (!allowed)
        {
            Assert.NotEmpty(viewModel.LaunchPreflight.Issues);
            Assert.True(viewModel.LaunchPreflight.CanForceLaunch);
        }
    }

    [Fact]
    public async Task Taken_over_loader_launches_without_acknowledgement_of_unverified_compatibility()
    {
        var record = CreateInstance() with { BuildId = "build-a" };
        await WriteLoaderAsync(record, verified: false);
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        SetCatalog(viewModel);

        await viewModel.LaunchGameCommand.ExecuteAsync(null);

        Assert.Equal(1, launched);
        Assert.True(viewModel.LaunchPreflight.CanLaunchNormally);
        Assert.False(viewModel.HasLaunchIssues);
        Assert.Empty(viewModel.CreateLaunchIssueItems());
    }

    [Fact]
    public async Task Silksong_unknown_build_keeps_declared_version_without_compatibility_prompt()
    {
        var record = await CreateSilksongInstanceAsync();
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Empty(viewModel.CreateLaunchIssueItems());
        Assert.Equal(1, launched);
        Assert.True(viewModel.LaunchPreflight.CanLaunchNormally);

        var projected = (InstanceItemViewModel)typeof(MainViewModel)
            .GetMethod("ProjectInstanceItem", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [(record, LoaderState.BepInEx,
                new InstalledPackageReceipt { PackageId = "bepinex", IsVerified = false }, 0), new CrystalflySettings()])!;
        Assert.Equal("1.0.28324", projected.DisplayVersion);
        Assert.Equal("bepinex", projected.LoaderDisplay);

        Assert.False(viewModel.HasLaunchIssues);

        await File.AppendAllTextAsync(Path.Combine(record.RootPath, GameDefinition.Silksong.DataDirectoryName, "Managed", "Assembly-CSharp.dll"), "changed game code");
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(2, launched);
        Assert.False(viewModel.HasLaunchIssues);
        Assert.Empty(viewModel.LaunchPreflight.Issues);
    }

    [Fact]
    public async Task Failed_warning_persistence_keeps_mod_warning_unacknowledged()
    {
        var record = await CreateSilksongInstanceAsync();
        await using var viewModel = CreateViewModel(record, () => Task.CompletedTask);
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        viewModel.LaunchPreflight = new(true, true, true, true,
        [
            new LaunchPreflightIssue
            {
                Code = LaunchIssueCode.ModModifiedFile, Severity = LaunchIssueSeverity.Warning,
                SubjectModId = "example", CurrentFileSha256 = Hash("modified mod")
            }
        ]);
        var settingsPath = Path.Combine(root, "app-data", "settings.json");
        await CrystalflySettingsStore.SaveAsync(settingsPath, new CrystalflySettings());
        using var lockedSettings = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await viewModel.AcknowledgeLaunchWarningsCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasLaunchIssues);
        Assert.False(Assert.Single(viewModel.LaunchPreflight.Issues).IsAcknowledged);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
    }

    private async Task<InstanceRecord> CreateSilksongInstanceAsync()
    {
        var game = Path.Combine(root, "versions", "silksong");
        var managed = Path.Combine(game, GameDefinition.Silksong.DataDirectoryName, "Managed");
        Directory.CreateDirectory(managed);
        File.Copy(typeof(LaunchReliabilityTests).Assembly.Location, Path.Combine(managed, "Assembly-CSharp.dll"));
        await File.WriteAllTextAsync(Path.Combine(game, GameDefinition.Silksong.ExecutableName), "game");
        await File.WriteAllTextAsync(Path.Combine(game, GameDefinition.Silksong.GlobalGameManagersPath), "data");
        var record = Assert.Single(await InstanceImportService.DiscoverAsync(Path.GetDirectoryName(game)!, new GameCatalog()));
        Directory.CreateDirectory(Path.Combine(GetStateRoot(record), "local-low"));
        Directory.CreateDirectory(Path.Combine(game, "BepInEx", "core"));
        await File.WriteAllTextAsync(Path.Combine(game, "BepInEx", "core", "BepInEx.dll"), "loader");
        var loaderReceiptPath = Path.Combine(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(game, record.Id))!, "loader.json");
        await AtomicJsonStore.WriteAsync(loaderReceiptPath, new InstalledPackageReceipt
        {
            GameId = GameId.Silksong, PackageId = "bepinex-silksong-5.4.23.4", LoaderState = LoaderState.BepInEx,
            IsVerified = false, Files = [new() { RelativePath = "BepInEx/core/BepInEx.dll", Sha256 = Hash("loader") }]
        });
        return record;
    }

    [Fact]
    public async Task Silksong_custom_speedrun_launch_opens_its_bound_LiveSplit_without_a_template()
    {
        var lss = Path.Combine(root, "silksong.lss");
        var record = await CreateSilksongInstanceAsync();
        await File.WriteAllTextAsync(lss, "<Run />");
        record = record with { Purpose = InstancePurpose.CustomSpeedrun, SpeedrunLiveSplitPath = lss };
        await InstanceSidecar.SaveAsync(record);
        var launched = false;
        string? opened = null;
        await using var vm = CreateViewModel(record, () => { launched = true; return Task.CompletedTask; },
            openLiveSplit: path => { Assert.True(launched); opened = path; });
        await vm.LaunchGameCommand.ExecuteAsync(null);
        Assert.True(launched);
        Assert.Equal(lss, opened);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.SpeedrunReportPath);
    }

    [Fact]
    public async Task Launch_rechecks_game_fingerprint_after_an_external_update()
    {
        var record = CreateInstance() with { BuildId = "build-a" };
        await WriteLoaderAsync(record, verified: true);
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        SetCatalog(viewModel, withBuilds: true);
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(1, launched);
        await File.WriteAllTextAsync(Path.Combine(record.RootPath, "hollow_knight.exe"), "updated-game");

        await viewModel.LaunchGameCommand.ExecuteAsync(null);

        Assert.Equal(1, launched);
        Assert.False(viewModel.LaunchPreflight.LoaderReady);
        Assert.Contains(viewModel.LaunchPreflight.Issues, issue => issue.Arguments.Contains("build-b"));
    }

    [Theory]
    [InlineData("hollow_knight_Data/globalgamemanagers")]
    [InlineData("UnityPlayer.dll")]
    public async Task Launch_rechecks_required_game_data_files(string missingFile)
    {
        var record = CreateInstance() with { BuildId = "build-a" };
        await File.WriteAllTextAsync(Path.Combine(record.RootPath, "UnityPlayer.dll"), "unity");
        var launched = 0;
        await using var viewModel = CreateViewModel(record, () => { launched++; return Task.CompletedTask; });
        SetCatalog(viewModel, withBuilds: true, requireUnityPlayer: true);
        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(1, launched);
        File.Delete(Path.Combine(record.RootPath, missingFile));

        await viewModel.LaunchGameCommand.ExecuteAsync(null);

        Assert.Equal(1, launched);
        Assert.False(viewModel.LaunchPreflight.GameFilesReady);
        Assert.Contains(viewModel.LaunchPreflight.Issues, issue => issue.RelativeFilePath == missingFile);
    }

    private static async Task WriteLoaderAsync(InstanceRecord record, bool verified)
    {
        const string hook = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(record.RootPath, hook))!);
        await File.WriteAllTextAsync(Path.Combine(record.RootPath, hook), "hook");
        await AtomicJsonStore.WriteAsync(Path.Combine(GetStateRoot(record), "loader.json"), new InstalledPackageReceipt
        {
            PackageId = "modding-api-77", LoaderState = LoaderState.ModdingApi, IsVerified = verified,
            Files = [new InstalledFileReceipt { RelativePath = hook, Sha256 = Hash("hook") }]
        });
    }

    private static void SetCatalog(MainViewModel viewModel, bool withBuilds = false, bool requireUnityPlayer = false) =>
        typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(viewModel,
            new GameCatalog
            {
                Builds = withBuilds ? [
                    new GameBuild
                    {
                        Id = "build-a", DisplayVersion = "A", ManifestId = "1",
                        ExecutableSha256 = Hash("game"), GlobalGameManagersSha256 = Hash("data"),
                        UnityPlayerSha256 = requireUnityPlayer ? Hash("unity") : null
                    },
                    new GameBuild
                    {
                        Id = "build-b", DisplayVersion = "B", ManifestId = "2",
                        ExecutableSha256 = Hash("updated-game"), GlobalGameManagersSha256 = Hash("data")
                    }] : [],
                Loaders = [new LoaderManifest
                {
                    Id = "modding-api-77", Name = "API 77", Version = "77",
                    DownloadUrl = "https://example.invalid/loader.zip", Sha256 = new string('A', 64),
                    SupportedBuildIds = ["build-a"]
                }]
            });

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private InstanceRecord CreateInstance()
    {
        var game = Path.Combine(root, "游戏 版本", "空洞骑士 测试");
        Directory.CreateDirectory(Path.Combine(game, "hollow_knight_Data"));
        File.WriteAllText(Path.Combine(game, "hollow_knight.exe"), "game");
        File.WriteAllText(Path.Combine(game, "hollow_knight_Data", "globalgamemanagers"), "data");
        var record = new InstanceRecord
        {
            Id = "test-instance", Name = "测试实例", RootPath = game, BuildId = "unknown", CreatedAt = DateTimeOffset.UtcNow
        };
        Directory.CreateDirectory(Path.Combine(GetStateRoot(record), "local-low"));
        return record;
    }

    private MainViewModel CreateViewModel(
        InstanceRecord record,
        Func<Task>? launch,
        Func<ProcessStartInfo, Process?>? processStarter = null,
        Action<string>? openLiveSplit = null,
        Func<Task>? disposeSteam = null)
    {
        var viewModel = new MainViewModel(
            Path.Combine(root, "app-data"),
            launchOverride: launch,
            disposeSteamOverride: disposeSteam,
            gameProcessRunningOverride: () => false,
            sharedLocalLowPathOverride: Path.Combine(root, "shared-saves"),
            startGameProcessOverride: processStarter,
            openLiveSplitOverride: openLiveSplit)
        {
            VersionRoot = Path.GetDirectoryName(record.RootPath)!
        };
        if (record.GameId == GameId.Silksong)
            typeof(MainViewModel).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(viewModel, new CrystalflySettings { SelectedGameId = GameId.Silksong, OfflineMode = true });
        typeof(MainViewModel).GetField("<SelectedInstance>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));
        return viewModel;
    }

    private static string GetStateRoot(InstanceRecord record) =>
        Path.Combine(Path.GetDirectoryName(record.RootPath)!, ".crystalfly",
            record.GameId == GameId.Silksong ? "games/silksong/instances" : "instances", record.Id);

    [Theory]
    [InlineData(TransactionState.Applying, false)]
    [InlineData(TransactionState.Applying, true)]
    [InlineData(TransactionState.NeedsAttention, true)]
    public async Task Launch_recovers_interrupted_configuration_or_stops_before_process_creation(
        TransactionState state, bool movedOriginal)
    {
        var record = CreateInstance();
        var root = GetStateRoot(record);
        var path = GameDisplaySettingsStore.GetPath(root);
        await GameDisplaySettingsStore.SaveAsync(path, new() { Enabled = true, Width = 1920, Height = 1080 }, record.GameId);
        var id = Guid.NewGuid().ToString("N");
        var restore = Path.Combine(root, ".configuration-transactions", id);
        var backup = Path.Combine(restore, "backup", Path.GetFileName(path));
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Move(path, backup);
        await GameDisplaySettingsStore.SaveAsync(path, new() { Enabled = true, Width = 2560, Height = 1440 }, record.GameId);
        static string FileHash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        var journal = Path.Combine(restore, "journal.json");
        await AtomicJsonStore.WriteAsync(journal, new TransactionJournal
        {
            Id = id, Operation = "game-configuration", State = state, CreatedAt = DateTimeOffset.UtcNow,
            RootPath = root, RestorePointPath = restore, BackupPaths = new Dictionary<string, string> { [path] = backup },
            Changes = [new TransactionFileChange
            {
                RelativePath = Path.GetFileName(path), BackupRelativePath = "backup/" + Path.GetFileName(path),
                OriginalSha256 = FileHash(backup), AppliedSha256 = FileHash(path), MovedOriginal = movedOriginal
            }]
        });
        ProcessStartInfo? attempted = null;
        await using var model = CreateViewModel(record, null, processStarter: info =>
        {
            attempted = info;
            throw new InvalidOperationException("Stopped at the fixture process boundary.");
        });
        await model.LaunchGameCommand.ExecuteAsync(null);
        if (state == TransactionState.NeedsAttention)
        {
            Assert.Null(attempted);
            Assert.False(string.IsNullOrEmpty(model.ErrorMessage));
            Assert.True(File.Exists(journal));
            Assert.True(File.Exists(backup));
            return;
        }
        Assert.NotNull(attempted);
        Assert.Contains("1920", attempted.ArgumentList);
        Assert.Contains("1080", attempted.ArgumentList);
        Assert.DoesNotContain("2560", attempted.ArgumentList);
        Assert.Equal(1920, (await GameDisplaySettingsStore.LoadAsync(path, record.GameId)).Width);
        Assert.False(File.Exists(journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Launch_uses_persisted_instance_display_arguments_without_touching_real_preferences(bool useBackup)
    {
        var record = CreateInstance();
        var path = GameDisplaySettingsStore.GetPath(GetStateRoot(record));
        await GameDisplaySettingsStore.SaveAsync(useBackup ? path + ".bak" : path, new()
        {
            Enabled = true, Width = 2560, Height = 1440,
            WindowMode = GameWindowMode.Windowed, FrameRateMode = GameFrameRateMode.Limited, FrameRateLimit = 144
        }, record.GameId);
        if (useBackup) await File.WriteAllTextAsync(path, "{\"enabled\":true,\"width\":0}");
        ProcessStartInfo? launched = null;
        await using var model = CreateViewModel(record, null, processStarter: info =>
        {
            launched = info;
            throw new InvalidOperationException("Stopped at the fixture process boundary.");
        });
        var steps = new List<string>();
        model.Loading.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LoadingProgress.Detail)) steps.Add(model.Loading.Detail);
        };
        await model.LaunchGameCommand.ExecuteAsync(null);
        Assert.Contains(model.Loc["LoadingGameFiles"], steps);
        Assert.Contains(model.Loc["LoadingSaves"], steps);
        Assert.Contains(model.Loc["LoadingDisplay"], steps);
        Assert.Contains(model.Loc["LoadingProcess"], steps);
        Assert.Empty(model.Loading.Title);
        Assert.Empty(model.Loading.Detail);
        Assert.NotNull(launched);
        Assert.Equal(["-screen-width", "2560", "-screen-height", "1440", "-screen-fullscreen", "0"], launched.ArgumentList);
        Assert.Equal(record.RootPath, launched.WorkingDirectory);
        var config = await AppConfigService.LoadAsync(Path.Combine(record.RootPath, "hollow_knight_Data", "Config.ini"));
        Assert.Equal("144", config.GetValue("VideoSettings", "FrameRateCap"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
