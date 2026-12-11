using System.Diagnostics;
using Crystalfly.App.Downloads;
using Crystalfly.App.Services;
using Crystalfly.Core.Models;
using Crystalfly.Core.Packages;
using Crystalfly.Steam.Downloads;

namespace Crystalfly.App.Tests.Services;

public sealed class AsyncWakeSignalTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Crystalfly.WakeSignal.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AsyncWakeSignal_wakes_waiter_immediately_instead_of_waiting_full_fallback_delay()
    {
        var signal = new AsyncWakeSignal();
        var captured = signal.CaptureWaitTask();
        var stopwatch = Stopwatch.StartNew();

        var waitTask = signal.WaitOrDelayAsync(captured, TimeSpan.FromSeconds(30), CancellationToken.None);
        signal.Signal();
        await waitTask.WaitAsync(TimeSpan.FromSeconds(3));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AsyncWakeSignal_handles_signal_before_wait_without_losing_wakeup()
    {
        var signal = new AsyncWakeSignal();
        var captured = signal.CaptureWaitTask();
        signal.Signal();

        await signal.WaitOrDelayAsync(captured, TimeSpan.FromSeconds(30), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task AsyncWakeSignal_propagates_cancellation_cleanly()
    {
        var signal = new AsyncWakeSignal();
        var captured = signal.CaptureWaitTask();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            signal.WaitOrDelayAsync(captured, TimeSpan.FromSeconds(30), cts.Token));
    }

    [Fact]
    public async Task DownloadQueueService_NotifyGameExited_wakes_waiting_install_without_waiting_poll_interval()
    {
        Directory.CreateDirectory(root);
        var storePath = Path.Combine(root, "queue.json");
        var gameRunning = true;
        var waitingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new FakeQueueExecutor(
            requiresGameExit: true,
            onInstall: () => installed.TrySetResult());

        await using var queue = new DownloadQueueService(
            storePath,
            executor,
            () => Volatile.Read(ref gameRunning),
            TimeSpan.FromSeconds(30));

        queue.QueueChanged += groups =>
        {
            if (groups.Any(g => g.Items.Any(i => i.State == DownloadQueueItemState.WaitingForGameExit)))
            {
                waitingEntered.TrySetResult();
            }
        };

        await queue.InitializeAsync();
        await queue.EnqueueAsync(new DownloadQueueGroup
        {
            Id = "group-wake",
            DeduplicationKey = "wake-test",
            Name = "Wake Test",
            TargetInstanceId = "inst-1",
            TargetInstanceRoot = Path.Combine(root, "inst-1"),
            ExpectedBuildId = "1.5.78.11833",
            Items =
            [
                new DownloadQueueItem
                {
                    Id = "item-1",
                    Name = "TestMod",
                    Kind = DownloadQueueItemKind.Mod,
                    PackageId = "mod-1",
                    Version = "1.0.0"
                }
            ]
        });

        await waitingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref gameRunning, false);
        queue.NotifyGameExited();

        await installed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SteamDownloadQueueExecutor_NotifyLoginStateChanged_wakes_waiting_transfer_immediately()
    {
        Directory.CreateDirectory(root);
        var loggedOn = false;
        var waitingReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new SteamDownloadQueueExecutor(
            new FakeQueueExecutor(requiresGameExit: false, onInstall: null),
            (request, _, _) =>
            {
                Directory.CreateDirectory(request.StagingDirectory);
                downloadStarted.TrySetResult();
                return Task.FromResult(new SteamDownloadResult(
                    request.AppId,
                    request.DepotId,
                    request.ManifestId ?? 123UL,
                    request.StagingDirectory,
                    [],
                    0));
            },
            _ => "1.5.78.11833",
            isLoggedOn: () => Volatile.Read(ref loggedOn),
            loginPollInterval: TimeSpan.FromSeconds(30));

        var group = SteamDownloadQueueGroupFactory.CreateCustomManifest(
            4539921744901848404UL,
            "Hollow Knight",
            root,
            "inst-steam");

        using var networkGate = new SemaphoreSlim(1, 1);
        var progress = new Progress<PackageTransferProgress>(report =>
        {
            if (report.Stage == "Waiting for Steam login")
            {
                waitingReported.TrySetResult();
            }
        });

        var transferTask = executor.TransferAsync(group, group.Items[0], progress, networkGate, CancellationToken.None);
        await waitingReported.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Volatile.Write(ref loggedOn, true);
        executor.NotifyLoginStateChanged();

        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await transferTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeQueueExecutor(bool requiresGameExit, Action? onInstall) : IDownloadQueueExecutor
    {
        public bool RequiresGameExit(DownloadQueueItem item) => requiresGameExit;
        public bool IsTransient(Exception exception) => false;
        public Task TransferAsync(DownloadQueueGroup group, DownloadQueueItem item, IProgress<PackageTransferProgress> progress, SemaphoreSlim networkGate, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task InstallAsync(DownloadQueueGroup group, DownloadQueueItem item, CancellationToken cancellationToken)
        {
            onInstall?.Invoke();
            return Task.CompletedTask;
        }
    }
}
