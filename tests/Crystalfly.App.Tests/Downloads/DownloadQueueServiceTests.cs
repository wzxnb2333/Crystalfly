using System.Collections.Concurrent;
using System.Net;
using Avalonia.Headless.XUnit;
using Crystalfly.App.Downloads;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;

namespace Crystalfly.App.Tests.Downloads;

public sealed class DownloadQueueServiceTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "Crystalfly.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Initialize_can_retry_after_store_write_failure_without_stranding_groups()
    {
        await WriteStoredGroupsAsync([Group("resume", "feature")], CancellationToken.None);
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);
        using (var lockedStore = new FileStream(
            Path.Combine(root, "download-queue.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => queue.InitializeAsync());
        }

        Assert.Empty(queue.Groups);
        await queue.InitializeAsync();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(1, executor.StartedTransfers);
    }

    [Fact]
    public async Task Independent_groups_use_at_most_three_concurrent_network_transfers()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();

        for (var index = 0; index < 4; index++)
        {
            await queue.EnqueueAsync(Group($"group-{index}", $"mod-{index}"));
        }

        await executor.WaitForStartedAsync(3);
        await Task.Delay(100);
        Assert.Equal(3, executor.StartedTransfers);
        Assert.Equal(3, executor.MaxConcurrentTransfers);

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();

        Assert.Equal(4, executor.StartedTransfers);
        Assert.Equal(3, executor.MaxConcurrentTransfers);
    }

    [Fact]
    public async Task Steam_login_waiters_do_not_starve_catalog_transfers()
    {
        var catalogExecutor = new ControlledExecutor();
        var executor = new SteamDownloadQueueExecutor(
            catalogExecutor,
            (_, _, _) => throw new InvalidOperationException("Steam download started before login."),
            _ => null,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        var steamGroups = Enumerable.Range(0, 3)
            .Select(index => SteamDownloadQueueGroupFactory.Create(
                "public",
                "Steam public",
                null,
                Path.Combine(root, "versions"),
                $"steam-{index}"))
            .ToArray();
        foreach (var group in steamGroups)
        {
            await queue.EnqueueAsync(group);
        }
        await WaitUntilAsync(() => steamGroups.All(group => queue.Groups
            .Single(candidate => candidate.Id == group.Id)
            .Items.Single().State == DownloadQueueItemState.Transferring));

        await queue.EnqueueAsync(Group("catalog", "feature"));

        await catalogExecutor.WaitForStartedAsync(1);
        await WaitUntilAsync(() => queue.Groups.Single(group => group.Id == "catalog").State
            == DownloadQueueGroupState.Completed);
        Assert.Equal(DownloadQueueGroupState.Completed,
            queue.Groups.Single(group => group.Id == "catalog").State);

        foreach (var group in steamGroups)
        {
            await queue.CancelAsync(group.Id);
        }
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Steam_sign_out_pauses_active_download_until_login_resumes_it()
    {
        var loggedOn = true;
        var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var catalogExecutor = new ControlledExecutor();
        var executor = new SteamDownloadQueueExecutor(
            catalogExecutor,
            async (request, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstAttemptStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                Directory.CreateDirectory(request.StagingDirectory);
                await File.WriteAllTextAsync(Path.Combine(request.StagingDirectory, "hollow_knight.exe"), "game", cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(request.StagingDirectory, "steam_appid.txt"), "367520", cancellationToken);
                return new Crystalfly.Steam.Downloads.SteamDownloadResult(
                    367520, 367521, 42, request.StagingDirectory, ["hollow_knight.exe", "steam_appid.txt"], 4);
            },
            _ => null,
            () => loggedOn,
            TimeSpan.FromMilliseconds(10));
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        var group = SteamDownloadQueueGroupFactory.CreateCustomManifest(
            42, "Historical", Path.Combine(root, "versions"), "target");

        await queue.EnqueueAsync(group);
        await firstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loggedOn = false;
        await queue.PauseSteamDownloadsAsync();
        await WaitUntilAsync(() => queue.Groups.Single().Stage == "Waiting for Steam login");

        Assert.Equal(DownloadQueueGroupState.Pending, Assert.Single(queue.Groups).State);
        Assert.Equal(DownloadQueueItemState.Pending, Assert.Single(queue.Groups).Items.Single().State);

        loggedOn = true;
        await queue.ResumeSteamDownloadsAsync();
        await queue.WaitForIdleAsync();

        Assert.Equal(2, attempts);
        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Steam_sign_out_and_immediate_resume_restarts_after_slow_persistence()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        var persistenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = CreateQueue(
            executor,
            persistOverride: async (_, cancellationToken) =>
            {
                if (_.Any(group => group.Stage == "Waiting for Steam login")
                    && !persistenceStarted.Task.IsCompleted)
                {
                    persistenceStarted.TrySetResult();
                    await releasePersistence.Task.WaitAsync(cancellationToken);
                }
            });
        await queue.InitializeAsync();
        await queue.EnqueueAsync(SteamDownloadQueueGroupFactory.Create(
            "public", "Steam public", null, Path.Combine(root, "versions"), "steam-slow-persist"));
        await executor.WaitForStartedAsync(1);

        var pause = queue.PauseSteamDownloadsAsync();
        await persistenceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resume = queue.ResumeSteamDownloadsAsync();
        releasePersistence.TrySetResult();
        await pause.WaitAsync(TimeSpan.FromSeconds(5));
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, executor.StartedTransfers);
        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Steam_pause_from_running_notification_resumes_the_group()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        var pauseStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedPersistenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePausedPersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRequested = 0;
        await using var queue = CreateQueue(
            executor,
            persistOverride: async (groups, _) =>
            {
                if (groups.Any(group => group.Stage == "Waiting for Steam login")
                    && !pausedPersistenceStarted.Task.IsCompleted)
                {
                    pausedPersistenceStarted.TrySetResult();
                    await releasePausedPersistence.Task;
                }
            });
        queue.QueueChanged += groups =>
        {
            if (groups.SingleOrDefault()?.State == DownloadQueueGroupState.Running
                && Interlocked.Exchange(ref pauseRequested, 1) == 0)
            {
                pauseStarted.TrySetResult(queue.PauseSteamDownloadsAsync());
            }
        };
        await queue.InitializeAsync();
        await queue.EnqueueAsync(SteamDownloadQueueGroupFactory.Create(
            "public", "Steam public", null, Path.Combine(root, "versions"), "steam-dispatch-race"));

        var pause = await pauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pausedPersistenceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(pause.IsCompleted);
        }
        finally
        {
            releasePausedPersistence.TrySetResult();
        }
        await pause.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.ResumeSteamDownloadsAsync();
        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, executor.StartedTransfers);
        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Items_in_one_group_run_in_dependency_order()
    {
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        var group = Group(
            "feature-group",
            "feature",
            Item("loader", DownloadQueueItemKind.Loader),
            Item("library", DownloadQueueItemKind.Dependency),
            Item("feature", DownloadQueueItemKind.Mod));

        await queue.EnqueueAsync(group);
        await queue.WaitForIdleAsync();

        Assert.Equal(
            [
                "transfer:loader", "install:loader",
                "transfer:library", "install:library",
                "transfer:feature", "install:feature"
            ],
            executor.Events);
    }

    [Fact]
    public async Task Preset_groups_for_one_instance_run_serially()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        var first = ValidPresetGroup(
            "preset-one",
            Item("one", DownloadQueueItemKind.PresetPrepare),
            Item("one-change", DownloadQueueItemKind.PresetDisable));
        var second = ValidPresetGroup(
            "preset-two",
            Item("two", DownloadQueueItemKind.PresetPrepare),
            Item("two-change", DownloadQueueItemKind.PresetDisable));

        await queue.EnqueueAsync(first);
        await queue.EnqueueAsync(second);
        await executor.WaitForStartedAsync(1);
        await Task.Delay(100);

        Assert.Equal(1, executor.StartedTransfers);

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
        Assert.Equal(4, executor.StartedTransfers);
    }

    [Fact]
    public async Task Preset_group_holds_the_shared_instance_operation_gate_until_completion()
    {
        var coordinator = new InstanceOperationCoordinator();
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor, operationCoordinator: coordinator);
        await queue.InitializeAsync();
        var group = ValidPresetGroup(
            "preset-exclusive",
            Item("preset", DownloadQueueItemKind.PresetPrepare),
            Item("feature", DownloadQueueItemKind.PresetDisable));

        await queue.EnqueueAsync(group);
        await executor.WaitForStartedAsync(1);
        var directEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var direct = coordinator.RunAsync("instance", _ =>
        {
            directEntered.TrySetResult();
            return Task.CompletedTask;
        });
        await Task.Delay(100);

        Assert.False(directEntered.Task.IsCompleted);
        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
        await direct.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Restart_recaptures_preset_state_when_no_change_item_completed()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        var prepare = Item("preset", DownloadQueueItemKind.PresetPrepare) with
        {
            State = DownloadQueueItemState.Completed,
            Stage = "Completed"
        };
        var change = Item("feature", DownloadQueueItemKind.PresetDisable);
        var stored = ValidPresetGroup("preset-restart", prepare, change) with
        {
            State = DownloadQueueGroupState.Running,
            Stage = "Installing"
        };
        await WriteStoredGroupsAsync([stored], CancellationToken.None);
        await using var queue = CreateQueue(executor);

        await queue.InitializeAsync();
        await executor.WaitForStartedAsync(1);

        Assert.Equal("transfer:preset", Assert.Single(executor.Events));

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Restart_preserves_preset_prepare_when_a_change_may_have_been_applied()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        var prepare = Item("preset", DownloadQueueItemKind.PresetPrepare) with
        {
            State = DownloadQueueItemState.Completed,
            Stage = "Completed"
        };
        var change = Item("feature", DownloadQueueItemKind.PresetDisable) with
        {
            State = DownloadQueueItemState.Installing,
            Stage = "Installing"
        };
        var stored = ValidPresetGroup("preset-uncertain", prepare, change) with
        {
            State = DownloadQueueGroupState.Running,
            Stage = "Installing"
        };
        await WriteStoredGroupsAsync([stored], CancellationToken.None);
        await using var queue = CreateQueue(executor);

        await queue.InitializeAsync();
        await executor.WaitForStartedAsync(1);

        Assert.Equal("transfer:feature", Assert.Single(executor.Events));

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Enqueue_rejects_preset_group_without_a_leading_prepare_item()
    {
        await using var queue = CreateQueue(new ControlledExecutor());
        await queue.InitializeAsync();
        var invalid = ValidPresetGroup(
            "preset-invalid",
            Item("feature", DownloadQueueItemKind.PresetDisable));

        await Assert.ThrowsAsync<ArgumentException>(() => queue.EnqueueAsync(invalid));
    }

    [Fact]
    public async Task Initialize_rejects_preset_group_with_duplicate_prepare_items()
    {
        var invalid = ValidPresetGroup(
            "preset-invalid-stored",
            Item("preset", DownloadQueueItemKind.PresetPrepare),
            Item("preset-copy", DownloadQueueItemKind.PresetPrepare),
            Item("feature", DownloadQueueItemKind.PresetDisable));
        await WriteStoredGroupsAsync([invalid], CancellationToken.None);
        await using var queue = CreateQueue(new ControlledExecutor());

        await Assert.ThrowsAsync<InvalidDataException>(() => queue.InitializeAsync());
    }

    [Fact]
    public async Task Duplicate_instance_and_mod_request_reuses_existing_group()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        var group = Group("first", "feature");

        var first = await queue.EnqueueAsync(group);
        var duplicate = await queue.EnqueueAsync(group with { Id = "second" });

        Assert.True(first.Added);
        Assert.False(duplicate.Added);
        Assert.Equal("first", duplicate.Group.Id);

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Failed_request_does_not_block_a_new_catalog_plan()
    {
        var executor = new ControlledExecutor(
            transferFailure: _ => new InvalidDataException("bad package"));
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("failed", "feature"));
        await queue.WaitForIdleAsync();

        var duplicate = await queue.EnqueueAsync(Group("duplicate", "feature"));

        Assert.True(duplicate.Added);
        Assert.Equal("duplicate", duplicate.Group.Id);
        Assert.Equal(2, queue.Groups.Count);
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Retry_does_not_bypass_deduplication_when_a_new_plan_is_already_waiting()
    {
        using var policy = new NetworkPolicy();
        var executor = new ControlledExecutor(
            transferFailure: attempt => attempt == 1 ? new InvalidDataException("bad package") : null);
        await using var queue = CreateQueue(executor, networkPolicy: policy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("failed", "feature"));
        await queue.WaitForIdleAsync();
        policy.SetOffline(true);
        await queue.EnqueueAsync(Group("replacement", "FEATURE"));

        await Assert.ThrowsAsync<DuplicateDownloadException>(() => queue.RetryAsync("failed"));
        Assert.Equal(DownloadQueueGroupState.Failed, queue.Groups.Single(group => group.Id == "failed").State);
        policy.SetOffline(false);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, executor.StartedInstalls);
        Assert.Equal(DownloadQueueGroupState.Completed, queue.Groups.Single(group => group.Id == "replacement").State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Offline_during_Steam_login_wait_never_consumes_a_transfer_retry(int priorRetries)
    {
        using var policy = new NetworkPolicy();
        var executor = new SteamDownloadQueueExecutor(
            new ControlledExecutor(),
            (_, _, _) => throw new InvalidOperationException("Download started before login."),
            _ => null,
            isLoggedOn: static () => false,
            networkPolicy: policy);
        await using var queue = CreateQueue(executor, networkPolicy: policy);
        await queue.InitializeAsync();
        var group = SteamDownloadQueueGroupFactory.Create("public", "Public", null, root, "login");
        group.Items[0].RetryCount = priorRetries;
        await queue.EnqueueAsync(group);
        await WaitUntilAsync(() => queue.Groups.Single().Stage == "Waiting for Steam login");

        policy.SetOffline(true);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = Assert.Single(queue.Groups);
        Assert.Equal(DownloadQueueGroupState.WaitingForNetwork, waiting.State);
        Assert.Equal(priorRetries, Assert.Single(waiting.Items).RetryCount);
        policy.SetOffline(false);
        await WaitUntilAsync(() => queue.Groups.Single().Stage == "Waiting for Steam login");
        await queue.CancelAsync(group.Id);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
    }

    [AvaloniaFact]
    public async Task Steam_pause_and_resume_before_first_dispatch_run_the_download_only_once()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor, persistOverride: static (_, _) => Task.CompletedTask);
        await queue.InitializeAsync();
        // Synchronous persistence keeps the first dispatch on the UI queue until these commands return.
        await queue.EnqueueAsync(SteamDownloadQueueGroupFactory.Create("public", "Public", null, root, "rapid"));
        await queue.PauseSteamDownloadsAsync();
        var paused = Assert.Single(queue.Groups);
        await queue.ResumeSteamDownloadsAsync();
        await executor.WaitForStartedAsync(1);
        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Waiting for Steam login", paused.Stage);
        Assert.Equal(1, executor.StartedTransfers);
        Assert.Equal(1, executor.StartedInstalls);
        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Transient_transfer_failure_retries_three_times()
    {
        var executor = new ControlledExecutor(
            transferFailure: _ => new HttpRequestException(
                "temporary", null, HttpStatusCode.ServiceUnavailable));
        var waits = new List<TimeSpan>();
        await using var queue = CreateQueue(executor, retryPolicy: new DownloadRetryPolicy(
            (delay, _) => { waits.Add(delay); return Task.CompletedTask; }, () => true));
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("retry", "feature"));
        await queue.WaitForIdleAsync();

        var group = Assert.Single(queue.Groups);
        var item = Assert.Single(group.Items);
        Assert.Equal(4, executor.StartedTransfers);
        Assert.Equal(3, item.RetryCount);
        Assert.Equal([2d, 10d, 30d], waits.Select(delay => delay.TotalSeconds));
        Assert.Equal(DownloadQueueItemState.Failed, item.State);
    }

    [Fact]
    public async Task Interrupted_stream_waits_for_connectivity_and_resumes_only_the_unfinished_item()
    {
        var executor = new ControlledExecutor(transferFailure: attempt => attempt == 2
            ? new HttpIOException(HttpRequestError.ResponseEnded, "partial response") : null);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        var retryPolicy = new DownloadRetryPolicy(
            (_, token) => ++waits == 1 ? Task.CompletedTask : connected.Task.WaitAsync(token),
            () => connected.Task.IsCompleted);
        await using var queue = CreateQueue(executor, retryPolicy: retryPolicy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("recover", "feature",
            Item("library", DownloadQueueItemKind.Dependency), Item("feature", DownloadQueueItemKind.Mod)));
        await WaitUntilAsync(() => queue.Groups.Single().Stage == "Waiting for network");
        var waiting = Assert.Single(queue.Groups);
        Assert.Equal(0, waiting.BytesPerSecond);
        Assert.Null(waiting.Error);
        Assert.Equal(2, executor.StartedTransfers);
        connected.SetResult();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadQueueGroupState.Completed, queue.Groups.Single().State);
        Assert.Equal(["transfer:library", "install:library", "transfer:feature", "transfer:feature", "install:feature"],
            executor.Events.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_or_offline_interrupts_retry_wait_and_only_offline_resumes(bool cancel)
    {
        using var policy = new NetworkPolicy();
        var executor = new ControlledExecutor(transferFailure: attempt => attempt == 1
            ? new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests) : null);
        var waiting = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryPolicy = new DownloadRetryPolicy((delay, token) =>
        {
            waiting.TrySetResult(delay);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        await using var queue = CreateQueue(executor, networkPolicy: policy, retryPolicy: retryPolicy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("interrupted", "feature"));
        Assert.Equal(TimeSpan.FromMinutes(1), await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Waiting to retry", queue.Groups.Single().Stage);
        if (cancel)
            await queue.CancelAsync("interrupted");
        else
            policy.SetOffline(true);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cancel ? DownloadQueueGroupState.Canceled : DownloadQueueGroupState.WaitingForNetwork,
            queue.Groups.Single().State);
        policy.SetOffline(false);
        if (!cancel)
            await WaitUntilAsync(() => queue.Groups.Single().State == DownloadQueueGroupState.Completed);
        Assert.Equal(cancel ? 1 : 2, executor.StartedTransfers);
        Assert.Equal(cancel ? 0 : 1, executor.StartedInstalls);
    }

    [Fact]
    public async Task Manual_pause_during_retry_survives_restart_and_Steam_reconnect_until_user_resumes()
    {
        var executor = new ControlledExecutor(transferFailure: _ => new TimeoutException());
        await using (var queue = CreateQueue(executor))
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(SteamDownloadQueueGroupFactory.Create("public", "Public", null, root, "manual"));
            await WaitUntilAsync(() => queue.Groups.Single().Stage == "Waiting to retry");
            await queue.PauseSteamDownloadsAsync(userInitiated: true);
            Assert.Equal(1, executor.StartedTransfers);
        }

        var resumed = new ControlledExecutor();
        await using var restored = CreateQueue(resumed);
        await restored.InitializeAsync();
        await restored.PauseSteamDownloadsAsync();
        await restored.ResumeSteamDownloadsAsync();
        Assert.True(restored.GetSummary().CanResumeAll);
        Assert.Equal("Paused", restored.Groups.Single().Stage);
        Assert.Equal(0, resumed.StartedTransfers);
        await restored.ResumeSteamDownloadsAsync(userInitiated: true);
        await restored.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadQueueGroupState.Completed, restored.Groups.Single().State);
        Assert.Equal(1, resumed.StartedTransfers);
    }

    [Fact]
    public async Task Deterministic_failure_is_not_retried_and_blocks_later_items()
    {
        var executor = new ControlledExecutor(
            transferFailure: _ => new InvalidDataException("bad hash"));
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group(
            "blocked",
            "feature",
            Item("library", DownloadQueueItemKind.Dependency),
            Item("feature", DownloadQueueItemKind.Mod)));
        await queue.WaitForIdleAsync();

        var items = Assert.Single(queue.Groups).Items;
        Assert.Equal(1, executor.StartedTransfers);
        Assert.Equal(DownloadQueueItemState.Failed, items[0].State);
        Assert.Equal(DownloadQueueItemState.Blocked, items[1].State);
    }

    [Fact]
    public async Task Cancel_group_stops_current_transfer_and_does_not_start_later_items()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group(
            "cancel",
            "feature",
            Item("library", DownloadQueueItemKind.Dependency),
            Item("feature", DownloadQueueItemKind.Mod)));
        await executor.WaitForStartedAsync(1);

        await queue.CancelAsync("cancel");
        await queue.WaitForIdleAsync();

        var items = Assert.Single(queue.Groups).Items;
        Assert.Equal(1, executor.StartedTransfers);
        Assert.All(items, item => Assert.Equal(DownloadQueueItemState.Canceled, item.State));
        Assert.Empty(await ReadStoredGroupsAsync());
    }

    [Fact]
    public async Task Cancel_after_transfer_returns_does_not_install_or_complete_group()
    {
        var installPersistenceStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInstallPersistence = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(
            executor,
            persistOverride: async (groups, _) =>
            {
                if (groups.SingleOrDefault()?.Items.Single().State
                    == DownloadQueueItemState.Installing)
                {
                    installPersistenceStarted.TrySetResult();
                    await releaseInstallPersistence.Task;
                }
            });
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-transfer-boundary", "feature"));
        await installPersistenceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancellation = queue.CancelAsync("cancel-transfer-boundary");
        await WaitUntilAsync(() => Assert.Single(queue.Groups).State
            == DownloadQueueGroupState.Canceled);
        releaseInstallPersistence.TrySetResult();
        await cancellation;
        await queue.WaitForIdleAsync();

        var group = Assert.Single(queue.Groups);
        Assert.Equal(0, executor.StartedInstalls);
        Assert.Equal(DownloadQueueGroupState.Canceled, group.State);
        Assert.Equal(DownloadQueueItemState.Canceled, Assert.Single(group.Items).State);
    }

    [Fact]
    public async Task Failed_group_can_be_retried()
    {
        var executor = new ControlledExecutor(
            transferFailure: attempt => attempt == 1 ? new InvalidDataException("bad package") : null);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("retry-group", "feature"));
        await queue.WaitForIdleAsync();
        Assert.Equal(DownloadQueueGroupState.Failed, Assert.Single(queue.Groups).State);

        await queue.RetryAsync("retry-group");
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(2, executor.StartedTransfers);
    }

    [Theory]
    [InlineData(DownloadQueueGroupKind.ModDependencyRepair, 2)]
    [InlineData(DownloadQueueGroupKind.ModInstall, 1)]
    public async Task Retry_replays_completed_steps_only_for_dependency_repairs(
        DownloadQueueGroupKind groupKind,
        int expectedLibraryTransfers)
    {
        var executor = new ControlledExecutor(
            transferFailure: attempt => attempt == 2 ? new InvalidDataException("bad package") : null);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group(
            "retry-steps",
            "feature",
            Item("library", DownloadQueueItemKind.Dependency),
            Item("feature", DownloadQueueItemKind.Mod)) with { Kind = groupKind });
        await queue.WaitForIdleAsync();

        await queue.RetryAsync("retry-steps");
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(
            expectedLibraryTransfers,
            executor.Events.Count(entry => entry == "transfer:library"));
        Assert.Equal(2, executor.Events.Count(entry => entry == "transfer:feature"));
    }

    [Fact]
    public async Task Failed_group_can_be_canceled_and_removed_from_persistence()
    {
        var executor = new ControlledExecutor(
            transferFailure: _ => new InvalidDataException("bad package"));
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("failed-cancel", "feature"));
        await queue.WaitForIdleAsync();

        await queue.CancelAsync("failed-cancel");

        Assert.Equal(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
        Assert.Empty(await ReadStoredGroupsAsync());
    }

    [Fact]
    public async Task Failed_group_can_be_retried_as_soon_as_failure_is_published()
    {
        var executor = new ControlledExecutor(
            transferFailure: attempt => attempt == 1 ? new InvalidDataException("bad package") : null);
        await using var queue = CreateQueue(executor);
        Task? retry = null;
        queue.QueueChanged += groups =>
        {
            if (groups.SingleOrDefault()?.State == DownloadQueueGroupState.Failed)
            {
                retry ??= queue.RetryAsync("retry-now");
            }
        };
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("retry-now", "feature"));
        await WaitUntilAsync(() => retry is not null);
        await retry!;
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(2, executor.StartedTransfers);
    }

    [Fact]
    public async Task Retry_rolls_back_when_persistence_fails()
    {
        var failWrites = false;
        var executor = new ControlledExecutor(
            transferFailure: attempt => attempt == 1 ? new InvalidDataException("bad package") : null);
        await using var queue = CreateQueue(
            executor,
            persistOverride: (groups, cancellationToken) => failWrites
                ? Task.FromException(new IOException("disk failed"))
                : WriteStoredGroupsAsync(groups, cancellationToken));
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("retry-persist", "feature"));
        await queue.WaitForIdleAsync();

        failWrites = true;
        await Assert.ThrowsAsync<IOException>(() => queue.RetryAsync("retry-persist"));
        await queue.WaitForIdleAsync();

        var group = Assert.Single(queue.Groups);
        Assert.Equal(DownloadQueueGroupState.Failed, group.State);
        Assert.Equal(DownloadQueueItemState.Failed, Assert.Single(group.Items).State);
        failWrites = false;
    }

    [Fact]
    public async Task Completed_groups_remain_in_memory_but_are_not_persisted()
    {
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("complete", "feature"));
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Empty(await ReadStoredGroupsAsync());
    }

    [Fact]
    public async Task Completed_groups_are_removed_from_active_task_tracking()
    {
        await using var queue = CreateQueue(new ControlledExecutor());
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("tracked", "feature"));
        await queue.WaitForIdleAsync();
        await Task.Delay(50);

        var tasks = Assert.IsAssignableFrom<ICollection<Task>>(typeof(DownloadQueueService)
            .GetField("groupTasks", System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(queue));
        Assert.Empty(tasks);
    }

    [Fact]
    public async Task Install_waits_only_for_its_recorded_game()
    {
        var hollowKnightRunning = 1;
        var executor = new ControlledExecutor(requiresGameExit: true);
        await using (var queue = CreateQueue(executor, static () => true))
        {
            queue.IsTargetGameRunning = group => group.GameId == GameId.HollowKnight
                && Volatile.Read(ref hollowKnightRunning) != 0;
            await queue.InitializeAsync();
            await queue.EnqueueAsync(Group("silksong", "silksong-feature") with
            {
                GameId = GameId.Silksong,
                TargetInstanceId = "silksong-instance"
            });
            await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);

            await queue.EnqueueAsync(Group("hollow-knight", "hk-feature"));
            await WaitUntilAsync(() => queue.Groups.Single(group => group.Id == "hollow-knight")
                .Items[0].State == DownloadQueueItemState.WaitingForGameExit);
            Assert.Equal(1, executor.StartedInstalls);
            Volatile.Write(ref hollowKnightRunning, 0);
            await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, executor.StartedInstalls);
        }

        Assert.Empty(await ReadStoredGroupsAsync());
    }

    [Fact]
    public async Task Interrupted_games_preserve_their_game_and_instance_after_restart()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using (var queue = CreateQueue(executor))
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(Group("silksong", "silksong-feature") with
            {
                GameId = GameId.Silksong,
                TargetInstanceId = "silksong-instance",
                TargetInstanceRoot = Path.Combine(root, "silksong")
            });
            await queue.EnqueueAsync(Group("hollow-knight", "hk-feature"));
            await executor.WaitForStartedAsync(2);
        }

        await using var restored = CreateQueue(new ControlledExecutor());
        await restored.InitializeAsync();
        await restored.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var silksong = restored.Groups.Single(group => group.Id == "silksong");
        Assert.Equal(GameId.Silksong, silksong.GameId);
        Assert.Equal("silksong-instance", silksong.TargetInstanceId);
        Assert.Equal(Path.Combine(root, "silksong"), silksong.TargetInstanceRoot);
        Assert.Equal(GameId.HollowKnight, restored.Groups.Single(group => group.Id == "hollow-knight").GameId);
        Assert.All(restored.Groups, group => Assert.Equal(DownloadQueueGroupState.Completed, group.State));
    }

    [Fact]
    public async Task Install_waits_for_game_exit_without_holding_transfer_slot()
    {
        var gameRunning = true;
        var executor = new ControlledExecutor(requiresGameExit: true);
        await using var queue = CreateQueue(executor, () => gameRunning);
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("wait", "feature"));
        await executor.WaitForStartedAsync(1);
        await WaitUntilAsync(() => Assert.Single(queue.Groups).Items[0].State
            == DownloadQueueItemState.WaitingForGameExit);
        Assert.Equal(0, executor.StartedInstalls);

        gameRunning = false;
        await queue.WaitForIdleAsync();

        Assert.Equal(1, executor.StartedInstalls);
    }

    [Fact]
    public async Task Interrupted_group_resumes_after_restart()
    {
        var firstExecutor = new ControlledExecutor(blockTransfers: true);
        var firstQueue = CreateQueue(firstExecutor);
        await firstQueue.InitializeAsync();
        await firstQueue.EnqueueAsync(Group("resume", "feature"));
        await firstExecutor.WaitForStartedAsync(1);
        await firstQueue.DisposeAsync();

        var secondExecutor = new ControlledExecutor();
        await using var secondQueue = CreateQueue(secondExecutor);
        await secondQueue.InitializeAsync();
        await secondQueue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(secondQueue.Groups).State);
        Assert.Equal(1, secondExecutor.StartedTransfers);
    }

    [Fact]
    public async Task Offline_restart_persists_waiting_state_and_online_restart_resumes()
    {
        var interrupted = Group("offline-restart", "feature") with
        {
            State = DownloadQueueGroupState.Running,
            Stage = "Downloading"
        };
        interrupted.Items[0].State = DownloadQueueItemState.Transferring;
        interrupted.Items[0].Stage = "Downloading";
        await WriteStoredGroupsAsync([interrupted], CancellationToken.None);
        var offlinePolicy = new NetworkPolicy(isOffline: true);

        await using (var offlineQueue = CreateQueue(
                         new ControlledExecutor(),
                         networkPolicy: offlinePolicy))
        {
            await offlineQueue.InitializeAsync();

            var waiting = Assert.Single(await ReadStoredGroupsAsync());
            Assert.Equal(DownloadQueueGroupState.WaitingForNetwork, waiting.State);
            Assert.Equal(
                DownloadQueueItemState.WaitingForNetwork,
                Assert.Single(waiting.Items).State);
        }

        var onlineExecutor = new ControlledExecutor();
        await using var onlineQueue = CreateQueue(
            onlineExecutor,
            networkPolicy: new NetworkPolicy());
        await onlineQueue.InitializeAsync();
        await onlineQueue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(onlineQueue.Groups).State);
        Assert.Equal(1, onlineExecutor.StartedTransfers);
    }

    [Theory]
    [InlineData(DownloadQueueGroupKind.ModDependencyRepair, 1)]
    [InlineData(DownloadQueueGroupKind.ModInstall, 0)]
    public async Task Restart_replays_completed_steps_only_for_dependency_repairs(
        DownloadQueueGroupKind groupKind,
        int expectedLibraryTransfers)
    {
        var library = Item("library", DownloadQueueItemKind.Dependency);
        library.State = DownloadQueueItemState.Completed;
        library.Stage = "Completed";
        library.CompletedAt = DateTimeOffset.UtcNow;
        var feature = Item("feature", DownloadQueueItemKind.Mod);
        feature.State = DownloadQueueItemState.Installing;
        feature.Stage = "Installing";
        var interrupted = Group("resume-steps", "feature", library, feature) with
        {
            Kind = groupKind,
            State = DownloadQueueGroupState.Running,
            Stage = "Installing"
        };
        await WriteStoredGroupsAsync([interrupted], CancellationToken.None);
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);

        await queue.InitializeAsync();
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(
            expectedLibraryTransfers,
            executor.Events.Count(entry => entry == "transfer:library"));
        Assert.Equal(1, executor.Events.Count(entry => entry == "transfer:feature"));
    }

    [Fact]
    public async Task Groups_returns_a_deep_snapshot()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("snapshot", "feature"));
        await executor.WaitForStartedAsync(1);

        var snapshot = Assert.Single(queue.Groups);
        snapshot.State = DownloadQueueGroupState.Canceled;
        snapshot.Items[0].State = DownloadQueueItemState.Canceled;

        Assert.NotEqual(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
        Assert.NotEqual(DownloadQueueItemState.Canceled, Assert.Single(queue.Groups).Items[0].State);
        await queue.CancelAsync("snapshot");
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task QueueChanged_publishes_progress_and_terminal_state_snapshots()
    {
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);
        var states = new ConcurrentQueue<DownloadQueueGroupState>();
        queue.QueueChanged += groups =>
        {
            if (groups.Count > 0)
            {
                states.Enqueue(groups[0].State);
            }
        };
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("notify", "feature"));
        await queue.WaitForIdleAsync();

        Assert.Contains(DownloadQueueGroupState.Running, states);
        Assert.Contains(DownloadQueueGroupState.Completed, states);
    }

    [Fact]
    public async Task Concurrent_dispose_calls_wait_for_the_same_shutdown()
    {
        var executor = new ControlledExecutor(blockTransfers: true, ignoreTransferCancellation: true);
        var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("dispose", "feature"));
        await executor.WaitForStartedAsync(1);

        var first = queue.DisposeAsync().AsTask();
        var second = queue.DisposeAsync().AsTask();
        await Task.Delay(50);

        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        executor.ReleaseTransfers();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task Cancellation_callback_reentering_dispose_receives_same_shutdown_task()
    {
        DownloadQueueService? queue = null;
        Task? reentrant = null;
        var callbackRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ControlledExecutor(
            blockTransfers: true,
            ignoreTransferCancellation: true,
            cancellationCallback: () =>
            {
                reentrant = queue!.DisposeAsync().AsTask();
                callbackRan.TrySetResult();
            });
        queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("dispose-reenter", "feature"));
        await executor.WaitForStartedAsync(1);

        var shutdown = queue.DisposeAsync().AsTask();
        await callbackRan.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(shutdown, reentrant);

        executor.ReleaseTransfers();
        await shutdown;
    }

    [Fact]
    public async Task User_cancel_remains_canceled_when_shutdown_starts_concurrently()
    {
        var executor = new ControlledExecutor(blockTransfers: true, ignoreTransferCancellation: true);
        var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-close", "feature"));
        await executor.WaitForStartedAsync(1);

        await queue.CancelAsync("cancel-close");
        var shutdown = queue.DisposeAsync().AsTask();
        executor.ReleaseTransfers();
        await shutdown;

        var stored = await ReadStoredGroupsAsync();
        Assert.Empty(stored);
    }

    [Fact]
    public async Task Cancel_notification_can_reenter_queue_without_deadlock()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        Task<DownloadQueueEnqueueResult>? reentry = null;
        queue.QueueChanged += groups =>
        {
            if (groups.Any(group => group.Id == "cancel-reenter"
                && group.State == DownloadQueueGroupState.Canceled))
            {
                reentry ??= queue.EnqueueAsync(Group("replacement", "other"));
            }
        };
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-reenter", "feature"));
        await executor.WaitForStartedAsync(1);

        await queue.CancelAsync("cancel-reenter").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await reentry!.WaitAsync(TimeSpan.FromSeconds(5))).Added);

        executor.ReleaseTransfers();
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Cancellation_callback_failure_still_persists_canceled_state()
    {
        var executor = new ControlledExecutor(
            blockTransfers: true,
            cancellationCallback: () => throw new InvalidOperationException("callback failed"));
        await using var queue = CreateQueue(executor);
        var canceledPublished = false;
        queue.QueueChanged += groups => canceledPublished |= groups.Any(group =>
            group.Id == "cancel-callback" && group.State == DownloadQueueGroupState.Canceled);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-callback", "feature"));
        await executor.WaitForStartedAsync(1);
        await executor.WaitForCancellationRegistrationAsync();

        await Assert.ThrowsAsync<AggregateException>(() => queue.CancelAsync("cancel-callback"));
        await queue.WaitForIdleAsync();

        Assert.True(canceledPublished);
        Assert.Empty(await ReadStoredGroupsAsync());
    }

    [Fact]
    public async Task Duplicate_group_id_is_rejected_even_with_a_different_deduplication_key()
    {
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("same-id", "feature"));

        var duplicateId = Group("same-id", "other") with { DeduplicationKey = "instance:other" };
        await Assert.ThrowsAsync<ArgumentException>(() => queue.EnqueueAsync(duplicateId));

        await queue.CancelAsync("same-id");
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Empty_group_id_is_rejected()
    {
        await using var queue = CreateQueue(new ControlledExecutor());
        await queue.InitializeAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.EnqueueAsync(Group(" ", "feature")));
    }

    [Fact]
    public async Task QueueChanged_subscriber_failure_does_not_fail_download()
    {
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor);
        queue.QueueChanged += _ => throw new InvalidOperationException("subscriber failed");
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("event", "feature"));
        await queue.WaitForIdleAsync();

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Enqueue_while_offline_waits_without_starting_network_work_then_resumes_online()
    {
        var policy = new NetworkPolicy(isOffline: true);
        var executor = new ControlledExecutor();
        await using var queue = CreateQueue(executor, networkPolicy: policy);
        await queue.InitializeAsync();

        await queue.EnqueueAsync(Group("offline-enqueue", "feature"));

        var waiting = Assert.Single(queue.Groups);
        Assert.Equal(DownloadQueueGroupState.WaitingForNetwork, waiting.State);
        Assert.Equal(DownloadQueueItemState.WaitingForNetwork, Assert.Single(waiting.Items).State);
        Assert.Equal(0, executor.StartedTransfers);

        policy.SetOffline(false);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(1, executor.StartedTransfers);
    }

    [Fact]
    public async Task Offline_transition_retains_active_group_as_waiting_and_resumes_it_online()
    {
        var policy = new NetworkPolicy();
        var executor = new PolicyAwareExecutor(policy);
        await using var queue = CreateQueue(executor, networkPolicy: policy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("offline-transition", "feature"));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        policy.SetOffline(true);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var waiting = Assert.Single(queue.Groups);
        Assert.Equal(DownloadQueueGroupState.WaitingForNetwork, waiting.State);
        Assert.Equal(DownloadQueueItemState.WaitingForNetwork, Assert.Single(waiting.Items).State);
        Assert.Null(waiting.CompletedAt);
        Assert.Equal(1, executor.StartedTransfers);

        policy.SetOffline(false);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
        Assert.Equal(2, executor.StartedTransfers);
    }

    [Fact]
    public async Task User_cancel_of_offline_waiting_group_is_not_resumed_by_queued_dispatch()
    {
        var policy = new NetworkPolicy();
        var executor = new DelayedOfflineExecutor(policy);
        await using var queue = CreateQueue(executor, networkPolicy: policy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("cancel-offline", "feature"));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        policy.SetOffline(true);
        await executor.OfflineObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.CancelAsync("cancel-offline");
        executor.Release.TrySetResult();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
    }

    [Fact]
    public async Task Final_persistence_failure_faults_idle_and_shutdown()
    {
        var emptyWrites = 0;
        var executor = new ControlledExecutor();
        var queue = CreateQueue(
            executor,
            persistOverride: (groups, cancellationToken) =>
            {
                if (groups.Count == 0 && Interlocked.Increment(ref emptyWrites) == 2)
                {
                    return Task.FromException(new IOException("final persistence failed"));
                }
                return WriteStoredGroupsAsync(groups, cancellationToken);
            });
        await queue.InitializeAsync();
        await queue.EnqueueAsync(Group("persist-final", "feature"));

        await Assert.ThrowsAsync<IOException>(() => queue.WaitForIdleAsync());
        await Assert.ThrowsAsync<IOException>(() => queue.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task ClearCompletedAsync_removes_completed_groups_and_persists()
    {
        var completedOne = Completed("done-one");
        var completedTwo = Completed("done-two");
        var active = Group("active", "feature");
        await WriteStoredGroupsAsync([completedOne, completedTwo, active], CancellationToken.None);
        var executor = new ControlledExecutor(blockTransfers: true);
        await using var queue = CreateQueue(executor);

        await queue.InitializeAsync();
        await executor.WaitForStartedAsync(1);
        await queue.ClearCompletedAsync();

        var remaining = Assert.Single(queue.Groups);
        Assert.Equal("active", remaining.Id);
        Assert.NotEqual(DownloadQueueGroupState.Completed, remaining.State);
        Assert.Equal("active", Assert.Single(await ReadStoredGroupsAsync()).Id);

        await using var resumedQueue = CreateQueue(new ControlledExecutor(blockTransfers: true));
        await resumedQueue.InitializeAsync();

        Assert.Equal("active", Assert.Single(resumedQueue.Groups).Id);
    }

    private static DownloadQueueGroup Completed(string id)
    {
        var group = Group(id, id);
        group.Items[0].State = DownloadQueueItemState.Completed;
        group.Items[0].Stage = "Completed";
        return group with { State = DownloadQueueGroupState.Completed, Stage = "Completed" };
    }

    private DownloadQueueService CreateQueue(
        IDownloadQueueExecutor executor,
        Func<bool>? isGameRunning = null,
        Func<IReadOnlyList<DownloadQueueGroup>, CancellationToken, Task>? persistOverride = null,
        INetworkPolicy? networkPolicy = null,
        InstanceOperationCoordinator? operationCoordinator = null,
        DownloadRetryPolicy? retryPolicy = null) => new(
        Path.Combine(root, "download-queue.json"),
        executor,
        isGameRunning ?? (static () => false),
        gameExitPollInterval: TimeSpan.FromMilliseconds(10),
        persistOverride,
        networkPolicy,
        operationCoordinator,
        retryPolicy: retryPolicy);

    private Task WriteStoredGroupsAsync(
        IReadOnlyList<DownloadQueueGroup> groups,
        CancellationToken cancellationToken) =>
        Crystalfly.Core.Serialization.AtomicJsonStore.WriteAsync(
            Path.Combine(root, "download-queue.json"),
            groups,
            cancellationToken);

    private async Task<IReadOnlyList<DownloadQueueGroup>> ReadStoredGroupsAsync() =>
        await Crystalfly.Core.Serialization.AtomicJsonStore.ReadAsync<DownloadQueueGroup[]>(
            Path.Combine(root, "download-queue.json"));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static DownloadQueueGroup Group(
        string id,
        string modId,
        params DownloadQueueItem[] items) => new()
        {
            Id = id,
            DeduplicationKey = $"instance:{modId}",
            Kind = DownloadQueueGroupKind.ModInstall,
            Name = modId,
            TargetInstanceId = "instance",
            TargetInstanceName = "Instance",
            TargetInstanceRoot = "C:\\game",
            CreatedAt = DateTimeOffset.UtcNow,
            Items = items.Length == 0 ? [Item(modId, DownloadQueueItemKind.Mod)] : items
        };

    private static DownloadQueueGroup ValidPresetGroup(
        string id,
        params DownloadQueueItem[] items) => Group(id, "preset", items) with
        {
            Kind = DownloadQueueGroupKind.ModPresetApply,
            DeduplicationKey = $"instance:preset:{id}",
            ExpectedBuildId = "test",
            ExpectedLoaderId = "modding-api-77"
        };

    private static DownloadQueueItem Item(string id, DownloadQueueItemKind kind) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Kind = kind,
        PackageId = id,
        Name = id,
        Version = "1.0",
        LoaderId = "modding-api-77",
        State = DownloadQueueItemState.Pending
    };

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ControlledExecutor : IDownloadQueueExecutor
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cancellationRegistered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool blockTransfers;
        private readonly bool requiresGameExit;
        private readonly bool ignoreTransferCancellation;
        private readonly Action? cancellationCallback;
        private readonly Func<int, Exception?>? transferFailure;
        private int activeTransfers;
        private int maxConcurrentTransfers;
        private int startedTransfers;
        private int startedInstalls;

        public ControlledExecutor(
            bool blockTransfers = false,
            bool requiresGameExit = false,
            bool ignoreTransferCancellation = false,
            Action? cancellationCallback = null,
            Func<int, Exception?>? transferFailure = null)
        {
            this.blockTransfers = blockTransfers;
            this.requiresGameExit = requiresGameExit;
            this.ignoreTransferCancellation = ignoreTransferCancellation;
            this.cancellationCallback = cancellationCallback;
            this.transferFailure = transferFailure;
        }

        public ConcurrentQueue<string> Events { get; } = new();

        public int StartedTransfers => Volatile.Read(ref startedTransfers);

        public int MaxConcurrentTransfers => Volatile.Read(ref maxConcurrentTransfers);

        public int StartedInstalls => Volatile.Read(ref startedInstalls);

        public bool RequiresGameExit(DownloadQueueItem item) => requiresGameExit;

        public bool IsTransient(Exception exception) => DownloadRetryPolicy.IsTransient(exception);

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            await networkGate.WaitAsync(cancellationToken);
            var attempt = Interlocked.Increment(ref startedTransfers);
            var active = Interlocked.Increment(ref activeTransfers);
            InterlockedExtensions.Max(ref maxConcurrentTransfers, active);
            Events.Enqueue($"transfer:{item.PackageId}");
            Task? blockedTransfer = blockTransfers
                ? ignoreTransferCancellation
                    ? release.Task
                    : release.Task.WaitAsync(cancellationToken)
                : null;
            using var registration = cancellationCallback is null
                ? default
                : cancellationToken.Register(cancellationCallback);
            if (cancellationCallback is not null)
            {
                cancellationRegistered.TrySetResult();
            }
            try
            {
                if (blockTransfers)
                {
                    await blockedTransfer!;
                }
                if (transferFailure?.Invoke(attempt) is { } exception)
                {
                    throw exception;
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeTransfers);
                networkGate.Release();
            }
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref startedInstalls);
            Events.Enqueue($"install:{item.PackageId}");
            return Task.CompletedTask;
        }

        public async Task WaitForStartedAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (StartedTransfers < count)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        public void ReleaseTransfers() => release.TrySetResult();

        public Task WaitForCancellationRegistrationAsync() =>
            cancellationRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class PolicyAwareExecutor(INetworkPolicy policy) : IDownloadQueueExecutor
    {
        private int startedTransfers;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int StartedTransfers => Volatile.Read(ref startedTransfers);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            CancellationToken onlineCancellation = policy.GetOnlineCancellationToken();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                onlineCancellation);
            int attempt = Interlocked.Increment(ref startedTransfers);
            Started.TrySetResult();
            if (attempt > 1)
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            }
            catch (OperationCanceledException exception) when (
                onlineCancellation.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                throw new OfflineTransitionException(exception, onlineCancellation);
            }
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DelayedOfflineExecutor(INetworkPolicy policy) : IDownloadQueueExecutor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OfflineObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            CancellationToken onlineCancellation = policy.GetOnlineCancellationToken();
            using var registration = onlineCancellation.Register(() =>
            {
                OfflineObserved.TrySetResult();
            });
            Started.TrySetResult();
            await OfflineObserved.Task;
            await Release.Task;
            throw new OfflineTransitionException(
                new OperationCanceledException(onlineCancellation),
                onlineCancellation);
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value
                && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }
}
