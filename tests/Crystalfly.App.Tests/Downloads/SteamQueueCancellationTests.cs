using System.Security.Cryptography;
using Crystalfly.App.Downloads;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;

namespace Crystalfly.App.Tests.Downloads;

public sealed class SteamQueueCancellationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly-SteamCancel-").FullName;

    [Fact]
    public async Task Cancel_waits_for_the_last_cache_write_before_idle_and_preserves_other_tasks()
    {
        var group = CreateGroup();
        var first = WriteChunk(group, "before");
        var otherTask = WriteChunk(CreateGroup(), "before");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? last = null;
        await using var queue = CreateQueue(async token =>
        {
            started.SetResult();
            // Already-started Steam chunk writes intentionally finish even after cancellation.
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            last = WriteChunk(group, "after");
            token.ThrowIfCancellationRequested();
        });
        await queue.InitializeAsync();
        await queue.EnqueueAsync(group);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await queue.CancelAsync(group.Id);
            Assert.True(File.Exists(first));
        }
        finally
        {
            release.TrySetResult();
        }

        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
        Assert.NotNull(last);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(last));
        Assert.True(File.Exists(otherTask));
    }

    [Fact]
    public async Task Failed_repair_keeps_cache_until_explicit_cancellation()
    {
        var group = SteamDownloadQueueGroupFactory.CreateManifestRepair(new InstanceRecord
        {
            Id = "instance", Name = "target", RootPath = Path.Combine(root, "target"),
            BuildId = "steam-public-42"
        }, 42);
        var cached = WriteChunk(group, "retry");
        await using var queue = CreateQueue(_ => throw new IOException("Interrupted transfer"));
        await queue.InitializeAsync();
        await queue.EnqueueAsync(group);
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadQueueGroupState.Failed, Assert.Single(queue.Groups).State);
        Assert.True(File.Exists(cached));

        await queue.CancelAsync(group.Id);
        Assert.False(File.Exists(cached));
    }

    [Fact]
    public async Task Pause_keeps_the_cache_and_resume_reuses_it()
    {
        var group = CreateGroup();
        var cached = WriteChunk(group, "resume");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = CreateQueue(async token =>
        {
            if (started.TrySetResult())
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            Assert.True(File.Exists(cached));
        });
        await queue.InitializeAsync();
        await queue.EnqueueAsync(group);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.PauseSteamDownloadsAsync();
        Assert.True(File.Exists(cached));
        await queue.ResumeSteamDownloadsAsync();
        await queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadQueueGroupState.Completed, Assert.Single(queue.Groups).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Offline_cancel_only_discards_verified_chunks_with_matching_ownership(bool matches)
    {
        var group = CreateGroup();
        var cached = WriteChunk(group, "known");
        var unreadable = WriteChunk(group, "busy");
        var invalid = WriteChunk(group, "changed");
        File.WriteAllText(invalid, "other data");
        var unknown = Path.Combine(Path.GetDirectoryName(cached)!, "unknown.chunk");
        File.WriteAllText(unknown, "other data");
        using var held = File.Open(unreadable, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var policy = new NetworkPolicy(isOffline: true);
        await using var queue = CreateQueue(_ => throw new InvalidOperationException(), policy);
        await queue.InitializeAsync();
        await queue.EnqueueAsync(matches ? group : group with { DeduplicationKey = "not-owned" });
        Assert.True(File.Exists(cached));

        await queue.CancelAsync(group.Id);
        Assert.Equal(DownloadQueueGroupState.Canceled, Assert.Single(queue.Groups).State);
        Assert.Equal(!matches, File.Exists(cached));
        Assert.True(File.Exists(unreadable));
        Assert.Equal("other data", File.ReadAllText(invalid));
        Assert.Equal("other data", File.ReadAllText(unknown));
    }

    private DownloadQueueGroup CreateGroup() =>
        SteamDownloadQueueGroupFactory.Create("public", "Public", null, root, "target");

    private static string WriteChunk(DownloadQueueGroup group, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var id = Convert.ToHexString(SHA1.HashData(bytes));
        var bucket = Path.Combine(SteamDownloadQueueGroupFactory.GetChunkCacheDirectory(group), id[..2]);
        Directory.CreateDirectory(bucket);
        var path = Path.Combine(bucket, $"{id}.chunk");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private DownloadQueueService CreateQueue(Func<CancellationToken, Task> transfer, INetworkPolicy? policy = null) =>
        new(Path.Combine(root, "queue.json"), new Executor(transfer), () => false, TimeSpan.FromMilliseconds(10), policy);

    private sealed class Executor(Func<CancellationToken, Task> transfer) : IDownloadQueueExecutor
    {
        public bool RequiresGameExit(DownloadQueueItem item) => false;
        public bool IsTransient(Exception exception) => false;
        public Task TransferAsync(DownloadQueueGroup group, DownloadQueueItem item,
            IProgress<PackageTransferProgress> progress, SemaphoreSlim networkGate, CancellationToken cancellationToken)
            => transfer(cancellationToken);
        public Task InstallAsync(DownloadQueueGroup group, DownloadQueueItem item, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
