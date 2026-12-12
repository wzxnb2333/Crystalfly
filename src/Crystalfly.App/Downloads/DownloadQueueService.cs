using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Runtime.ExceptionServices;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Serialization;
using Crystalfly.App.Services;
using Crystalfly.Core.Diagnostics;
using Crystalfly.Steam.Downloads;

namespace Crystalfly.App.Downloads;

public sealed class DownloadQueueService : IAsyncDisposable
{
    private readonly DownloadRetryPolicy retryPolicy;
    private readonly IErrorReporter errorReporter;
    private readonly string storePath;
    private readonly IDownloadQueueExecutor executor;
    private readonly Func<bool> isGameRunning;
    public Func<DownloadQueueGroup, bool>? IsTargetGameRunning { get; set; }
    private readonly Func<IReadOnlyList<DownloadQueueGroup>, CancellationToken, Task>? persistOverride;
    private readonly TimeSpan gameExitPollInterval;
    private readonly AsyncWakeSignal gameExitSignal = new();
    private readonly INetworkPolicy? networkPolicy;
    private readonly InstanceOperationCoordinator? operationCoordinator;
    private readonly Channel<QueueAttempt> channel = Channel.CreateUnbounded<QueueAttempt>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly SemaphoreSlim networkGate = new(3, 3);
    private readonly SemaphoreSlim persistenceGate = new(1, 1);
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> presetInstanceGates =
        new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object disposeSync = new();
    private readonly Lock sync = new();
    private readonly List<DownloadQueueGroup> groups = [];
    private readonly List<Task> groupTasks = [];
    private readonly Dictionary<string, Task> activeGroupTasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> groupCancellations =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> userCanceledGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> networkWaitingGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> steamLoginWaitingGroups = new(StringComparer.Ordinal);
    private readonly object networkStateSync = new();
    private TaskCompletionSource idle = CompletedSource();
    private Task? dispatcher;
    private int pendingGroups;
    private Task? disposeTask;
    private Task networkStateTask = Task.CompletedTask;
    private Exception? idleFailure;
    private Exception? backgroundFailure;
    private bool initialized;
    private bool shuttingDown;
    private bool disposed;

    public DownloadQueueService(
        string storePath,
        IDownloadQueueExecutor executor,
        Func<bool> isGameRunning,
        TimeSpan gameExitPollInterval,
        INetworkPolicy? networkPolicy = null,
        InstanceOperationCoordinator? operationCoordinator = null,
        IErrorReporter? errorReporter = null)
        : this(
            storePath,
            executor,
            isGameRunning,
            gameExitPollInterval,
            null,
            networkPolicy,
            operationCoordinator,
            errorReporter)
    {
    }

    internal DownloadQueueService(
        string storePath,
        IDownloadQueueExecutor executor,
        Func<bool> isGameRunning,
        TimeSpan gameExitPollInterval,
        Func<IReadOnlyList<DownloadQueueGroup>, CancellationToken, Task>? persistOverride,
        INetworkPolicy? networkPolicy = null,
        InstanceOperationCoordinator? operationCoordinator = null,
        IErrorReporter? errorReporter = null,
        DownloadRetryPolicy? retryPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(isGameRunning);
        if (gameExitPollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gameExitPollInterval));
        }
        this.storePath = storePath;
        this.executor = executor;
        this.isGameRunning = isGameRunning;
        this.gameExitPollInterval = gameExitPollInterval;
        this.persistOverride = persistOverride;
        this.retryPolicy = retryPolicy ?? new DownloadRetryPolicy();
        this.networkPolicy = networkPolicy;
        this.operationCoordinator = operationCoordinator;
        this.errorReporter = errorReporter ?? NullErrorReporter.Instance;
        if (networkPolicy is not null)
        {
            networkPolicy.Changed += NetworkPolicyChanged;
        }
    }

    public void NotifyGameExited() => gameExitSignal.Signal();

    private const long ProgressNotifyIntervalMs = 75;
    private long lastProgressNotifyTickMs;

    public IReadOnlyList<DownloadQueueGroup> Groups
    {
        get
        {
            lock (sync)
            {
                return groups.Select(CloneGroup).ToArray();
            }
        }
    }

    internal DownloadQueueSummary GetSummary()
    {
        lock (sync)
        {
            var activeCount = 0;
            var totalBytesPerSecond = 0.0;
            long activeCompletedBytes = 0;
            long activeTotalBytes = 0;
            var canRetryAll = false;
            var canPauseAll = false;
            var canResumeAll = false;
            var canCancelAll = false;
            var canClearCompleted = false;

            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                var state = group.State;
                if (state is DownloadQueueGroupState.Pending
                    or DownloadQueueGroupState.Running
                    or DownloadQueueGroupState.WaitingForNetwork)
                {
                    activeCount++;
                    totalBytesPerSecond += group.BytesPerSecond;
                    activeCompletedBytes += group.CompletedBytes;
                    activeTotalBytes += group.TotalBytes;
                }
                if (state == DownloadQueueGroupState.Failed)
                {
                    canRetryAll = true;
                }
                if (!canPauseAll
                    && state is DownloadQueueGroupState.Pending or DownloadQueueGroupState.Running
                    && !steamLoginWaitingGroups.Contains(group.Id))
                {
                    for (var j = 0; j < group.Items.Count; j++)
                    {
                        if (SteamDownloadQueueGroupFactory.IsSteamItem(group.Items[j]))
                        {
                            canPauseAll = true;
                            break;
                        }
                    }
                }
                if (state == DownloadQueueGroupState.Pending && steamLoginWaitingGroups.Contains(group.Id))
                {
                    canResumeAll = true;
                }
                if (state is not (DownloadQueueGroupState.Completed or DownloadQueueGroupState.Canceled))
                {
                    canCancelAll = true;
                }
                if (state == DownloadQueueGroupState.Completed)
                {
                    canClearCompleted = true;
                }
            }

            return new DownloadQueueSummary(
                activeCount,
                totalBytesPerSecond,
                activeCompletedBytes,
                activeTotalBytes,
                canRetryAll,
                canPauseAll,
                canResumeAll,
                canCancelAll,
                canClearCompleted);
        }
    }

    public event Action<IReadOnlyList<DownloadQueueGroup>>? QueueChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var notify = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (initialized)
            {
                return;
            }

            var loaded = File.Exists(storePath)
                ? await AtomicJsonStore.ReadAsync<DownloadQueueGroup[]>(storePath, cancellationToken)
                    : File.Exists(storePath + ".bak")
                    ? await AtomicJsonStore.ReadAsync<DownloadQueueGroup[]>(storePath + ".bak", cancellationToken)
                    : [];
            ValidateLoadedGroups(loaded);
            var resumable = loaded.Where(NormalizeLoadedGroup).ToArray();
            var isOffline = networkPolicy?.IsOffline == true;
            if (isOffline)
            {
                foreach (var group in resumable)
                {
                    PauseForNetwork(group);
                }
            }
            if (loaded.Length > 0)
            {
                await AtomicJsonStore.WriteAsync(
                    storePath,
                    CreatePersistableSnapshot(loaded),
                    cancellationToken);
            }
            DownloadQueueGroup[] scheduled;
            lock (sync)
            {
                groups.AddRange(loaded);
                foreach (var group in loaded.Where(group => group.IsUserPaused && group.State == DownloadQueueGroupState.Pending))
                {
                    steamLoginWaitingGroups.Add(group.Id);
                }
                if (!isOffline && resumable.Length > 0)
                {
                    pendingGroups = resumable.Length;
                    idle = NewSource();
                }
                initialized = true;
                dispatcher = DispatchAsync(lifetime.Token);
                if (isOffline)
                {
                    foreach (var group in resumable)
                    {
                        networkWaitingGroups.Add(group.Id);
                    }
                    scheduled = [];
                }
                else
                {
                    scheduled = resumable;
                }
            }
            foreach (var group in scheduled)
            {
                lock (sync)
                {
                    groupCancellations[group.Id] = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                }
                Schedule(group);
            }
            if (isOffline != (networkPolicy?.IsOffline == true))
            {
                ScheduleNetworkStateUpdate();
            }
            notify = true;
        }
        finally
        {
            mutationGate.Release();
        }
        if (notify)
        {
            NotifyChanged();
        }
    }

    public async Task<DownloadQueueEnqueueResult> EnqueueAsync(
        DownloadQueueGroup group,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (string.IsNullOrWhiteSpace(group.Id)
            || string.IsNullOrWhiteSpace(group.DeduplicationKey)
            || group.Items.Count == 0)
        {
            throw new ArgumentException(
                "A queue group needs an ID, a deduplication key, and at least one item.",
                nameof(group));
        }
        ValidatePresetGroupStructure(group, persisted: false);

        DownloadQueueEnqueueResult result;
        var notify = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            var queued = CloneGroup(group);
            lock (sync)
            {
                if (groups.Any(candidate => string.Equals(candidate.Id, group.Id, StringComparison.Ordinal)))
                {
                    throw new ArgumentException($"Download group ID '{group.Id}' already exists.", nameof(group));
                }
                var duplicate = FindActiveDuplicate(group);
                if (duplicate is not null)
                {
                    result = new(false, CloneGroup(duplicate));
                    return result;
                }
                var waitForNetwork = networkPolicy?.IsOffline == true;
                queued.State = waitForNetwork
                    ? DownloadQueueGroupState.WaitingForNetwork
                    : DownloadQueueGroupState.Pending;
                queued.CompletedAt = null;
                queued.Error = null;
                if (waitForNetwork)
                {
                    PauseForNetwork(queued);
                }
                groups.Add(queued);
                if (waitForNetwork)
                {
                    networkWaitingGroups.Add(queued.Id);
                }
                else
                {
                    groupCancellations[queued.Id] =
                        CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    if (pendingGroups++ == 0)
                    {
                        idle = NewSource();
                        idleFailure = null;
                    }
                }
            }

            try
            {
                await PersistAsync(cancellationToken);
                if (queued.State != DownloadQueueGroupState.WaitingForNetwork)
                {
                    Schedule(queued);
                }
            }
            catch
            {
                lock (sync)
                {
                    groups.Remove(queued);
                    networkWaitingGroups.Remove(queued.Id);
                    groupCancellations.Remove(queued.Id, out var source);
                    source?.Dispose();
                    if (queued.State != DownloadQueueGroupState.WaitingForNetwork)
                    {
                        CompletePendingGroup();
                    }
                }
                throw;
            }
            result = new(true, CloneGroup(queued));
            notify = true;
        }
        finally
        {
            mutationGate.Release();
        }
        if (notify)
        {
            NotifyChanged();
        }
        return result;
    }

    public async Task CancelAsync(string groupId, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? source = null;
        DownloadQueueGroup? inactive = null;
        var notify = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            lock (sync)
            {
                var group = FindGroup(groupId);
                if (group.State is DownloadQueueGroupState.Completed or DownloadQueueGroupState.Canceled)
                {
                    return;
                }
                groupCancellations.TryGetValue(group.Id, out source);
                if (source is not null)
                {
                    userCanceledGroups.Add(group.Id);
                }
                else
                {
                    inactive = group;
                }
                CancelGroup(group);
                networkWaitingGroups.Remove(group.Id);
                steamLoginWaitingGroups.Remove(group.Id);
                notify = true;
            }
        }
        finally
        {
            mutationGate.Release();
        }
        Exception? cancellationFailure = null;
        try
        {
            CancelAttempt(source);
        }
        catch (Exception exception)
        {
            cancellationFailure = exception;
        }
        Exception? persistenceFailure = null;
        if (notify)
        {
            try
            {
                await PersistAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                persistenceFailure = exception;
            }
            NotifyChanged();
        }
        if (cancellationFailure is not null && persistenceFailure is not null)
        {
            throw new AggregateException(cancellationFailure, persistenceFailure);
        }
        if (cancellationFailure is not null)
        {
            ExceptionDispatchInfo.Capture(cancellationFailure).Throw();
        }
        if (persistenceFailure is not null)
        {
            ExceptionDispatchInfo.Capture(persistenceFailure).Throw();
        }
        if (inactive is not null)
        {
            await DiscardCanceledSteamCacheAsync(inactive);
        }
    }

    private async Task DiscardCanceledSteamCacheAsync(DownloadQueueGroup group)
    {
        lock (sync)
        {
            if (group.State != DownloadQueueGroupState.Canceled
                || group.Kind is not (DownloadQueueGroupKind.AssetInstall or DownloadQueueGroupKind.InstanceRepair)
                || groups.Any(other => !ReferenceEquals(other, group)
                    && string.Equals(other.Id, group.Id, StringComparison.OrdinalIgnoreCase)))
                return;
        }
        try
        {
            if (SteamDownloadQueueGroupFactory.GetOwnedChunkCacheDirectory(group) is { } path)
                await new SteamChunkCache(path).DiscardVerifiedChunksAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException
            or System.Security.Cryptography.CryptographicException)
        {
            // Cleanup is optional. Never turn a canceled download into a failed one.
        }
    }

    private static void CancelAttempt(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A worker can finish after we release sync but before we invoke callbacks.
        }
    }

    public async Task PauseSteamDownloadsAsync(CancellationToken cancellationToken = default, bool userInitiated = false)
    {
        var cancellations = new List<CancellationTokenSource>();
        var activeTasks = new List<Task>();
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            lock (sync)
            {
                foreach (var group in groups.Where(group =>
                             (group.State is DownloadQueueGroupState.Pending or DownloadQueueGroupState.Running)
                             && group.Items.Any(SteamDownloadQueueGroupFactory.IsSteamItem)))
                {
                    group.IsUserPaused |= userInitiated;
                    steamLoginWaitingGroups.Add(group.Id);
                    if (activeGroupTasks.TryGetValue(group.Id, out var active))
                    {
                        activeTasks.Add(active);
                        cancellations.Add(groupCancellations[group.Id]);
                    }
                    else if (groupCancellations.Remove(group.Id, out var queued))
                    {
                        // Invalidate the queued attempt before resume can schedule another one.
                        queued.Dispose();
                        PauseForSteamLogin(group);
                        CompletePendingGroup();
                    }
                    else if (userInitiated)
                    {
                        PauseForSteamLogin(group);
                    }
                }
            }
            foreach (var source in cancellations)
            {
                CancelAttempt(source);
            }
            if (activeTasks.Count != 0)
            {
                await Task.WhenAll(activeTasks).WaitAsync(cancellationToken);
            }
            await PersistAsync(cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
        NotifyChanged();
    }

    public async Task ResumeSteamDownloadsAsync(CancellationToken cancellationToken = default, bool userInitiated = false)
    {
        var resume = new List<DownloadQueueGroup>();
        var changed = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            lock (sync)
            {
                foreach (var groupId in steamLoginWaitingGroups.ToArray())
                {
                    var group = FindGroup(groupId);
                    if (group.State is DownloadQueueGroupState.Completed or DownloadQueueGroupState.Canceled)
                    {
                        steamLoginWaitingGroups.Remove(groupId);
                        continue;
                    }
                    if (activeGroupTasks.ContainsKey(groupId) || (group.IsUserPaused && !userInitiated))
                    {
                        continue;
                    }
                    changed = true;
                    group.IsUserPaused = false;
                    steamLoginWaitingGroups.Remove(group.Id);
                    if (networkPolicy?.IsOffline == true)
                    {
                        PauseForNetwork(group);
                        networkWaitingGroups.Add(group.Id);
                        continue;
                    }
                    ResetInterruptedGroup(group);
                    groupCancellations[group.Id] =
                        CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    if (pendingGroups++ == 0)
                    {
                        idle = NewSource();
                        idleFailure = null;
                    }
                    resume.Add(group);
                }
            }
            foreach (var group in resume)
            {
                Schedule(group);
            }
            if (changed)
            {
                await PersistAsync(cancellationToken);
            }
        }
        finally
        {
            mutationGate.Release();
        }
        if (changed)
        {
            NotifyChanged();
        }
    }

    public async Task RetryAsync(string groupId, CancellationToken cancellationToken = default)
    {
        var notify = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            DownloadQueueGroup group;
            Task? activeTask;
            lock (sync)
            {
                group = FindGroup(groupId);
                if (group.State != DownloadQueueGroupState.Failed)
                {
                    throw new InvalidOperationException("Only failed download groups can be retried.");
                }
                activeGroupTasks.TryGetValue(group.Id, out activeTask);
            }
            if (activeTask is not null)
            {
                await activeTask.WaitAsync(cancellationToken);
            }

            DownloadQueueGroup snapshot;
            CancellationTokenSource? retryCancellation;
            lock (sync)
            {
                group = FindGroup(groupId);
                if (group.State != DownloadQueueGroupState.Failed)
                {
                    throw new InvalidOperationException("Only failed download groups can be retried.");
                }
                if (FindActiveDuplicate(group) is not null)
                {
                    throw new DuplicateDownloadException();
                }
                snapshot = CloneGroup(group);
                if (group.Kind == DownloadQueueGroupKind.ModDependencyRepair)
                {
                    ResetRepairItems(group);
                    UpdateGroupProgress(group);
                }
                else
                {
                    ResetPresetPreparationIfNoChangesApplied(group);
                    foreach (var item in group.Items.Where(item => item.State is
                        DownloadQueueItemState.Failed or DownloadQueueItemState.Blocked))
                    {
                        item.State = DownloadQueueItemState.Pending;
                        item.Stage = "Pending";
                        item.Error = null;
                        item.RetryCount = 0;
                        item.BytesPerSecond = 0;
                        item.CompletedAt = null;
                    }
                }
                var waitForNetwork = networkPolicy?.IsOffline == true;
                group.State = waitForNetwork
                    ? DownloadQueueGroupState.WaitingForNetwork
                    : DownloadQueueGroupState.Pending;
                group.Stage = waitForNetwork ? "Waiting for network" : "Pending";
                group.Error = null;
                group.CompletedAt = null;
                groupCancellations.Remove(group.Id, out var previous);
                previous?.Dispose();
                if (waitForNetwork)
                {
                    retryCancellation = null;
                    networkWaitingGroups.Add(group.Id);
                }
                else
                {
                    retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    groupCancellations[group.Id] = retryCancellation;
                }
                userCanceledGroups.Remove(group.Id);
                if (!waitForNetwork && pendingGroups++ == 0)
                {
                    idle = NewSource();
                    idleFailure = null;
                }
            }
            try
            {
                await PersistAsync(cancellationToken);
                if (group.State != DownloadQueueGroupState.WaitingForNetwork)
                {
                    Schedule(group);
                }
            }
            catch
            {
                lock (sync)
                {
                    var index = groups.IndexOf(group);
                    if (index >= 0)
                    {
                        groups[index] = snapshot;
                    }
                    if (groupCancellations.TryGetValue(group.Id, out var current)
                        && ReferenceEquals(current, retryCancellation))
                    {
                        groupCancellations.Remove(group.Id);
                    }
                    networkWaitingGroups.Remove(group.Id);
                    if (group.State != DownloadQueueGroupState.WaitingForNetwork)
                    {
                        CompletePendingGroup();
                    }
                }
                retryCancellation?.Dispose();
                throw;
            }
            notify = true;
        }
        finally
        {
            mutationGate.Release();
        }
        if (notify)
        {
            NotifyChanged();
        }
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            ThrowIfNotReady();
            return idle.Task.WaitAsync(cancellationToken);
        }
    }

    public async Task ClearCompletedAsync(CancellationToken cancellationToken = default)
    {
        var removed = false;
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfNotReady();
            lock (sync)
            {
                removed = groups.RemoveAll(group =>
                    group.State == DownloadQueueGroupState.Completed) > 0;
            }
            if (removed)
            {
                await PersistAsync(cancellationToken);
            }
        }
        finally
        {
            mutationGate.Release();
        }
        if (removed)
        {
            NotifyChanged();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (disposeSync)
        {
            return new ValueTask(disposeTask ??= DisposeCoreDeferredAsync());
        }
    }

    private async Task DisposeCoreDeferredAsync()
    {
        await Task.Yield();
        await DisposeCoreAsync();
    }

    private async Task DisposeCoreAsync()
    {
        Task pendingNetworkState;
        lock (sync)
        {
            shuttingDown = true;
        }
        if (networkPolicy is not null)
        {
            networkPolicy.Changed -= NetworkPolicyChanged;
        }
        lock (networkStateSync)
        {
            pendingNetworkState = networkStateTask;
        }
        await pendingNetworkState;

        await mutationGate.WaitAsync();
        Task? dispatchTask;
        try
        {
            lock (sync)
            {
                disposed = true;
                channel.Writer.TryComplete();
                idle.TrySetCanceled();
                dispatchTask = dispatcher;
            }
        }
        finally
        {
            mutationGate.Release();
        }
        Exception? shutdownFailure = null;
        try
        {
            try
            {
                lifetime.Cancel();
            }
            catch (Exception exception)
            {
                shutdownFailure = exception;
            }
            if (dispatchTask is not null)
            {
                await dispatchTask;
            }
            Task[] tasks;
            lock (sync)
            {
                tasks = groupTasks.ToArray();
            }
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception exception)
            {
                shutdownFailure = exception;
            }
            lock (sync)
            {
                shutdownFailure ??= backgroundFailure;
            }
            if (initialized)
            {
                try
                {
                    await PersistAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    shutdownFailure ??= exception;
                }
            }
        }
        finally
        {
            lock (sync)
            {
                foreach (var source in groupCancellations.Values)
                {
                    source.Dispose();
                }
                groupCancellations.Clear();
            }
            lifetime.Dispose();
            networkGate.Dispose();
            persistenceGate.Dispose();
            mutationGate.Dispose();
            foreach (var gate in presetInstanceGates.Values)
            {
                gate.Dispose();
            }
            presetInstanceGates.Clear();
        }
        if (shutdownFailure is not null)
        {
            ExceptionDispatchInfo.Capture(shutdownFailure).Throw();
        }
    }

    private readonly record struct QueueAttempt(DownloadQueueGroup Group, CancellationTokenSource Source);

    private void Schedule(DownloadQueueGroup group)
    {
        lock (sync)
        {
            if (!channel.Writer.TryWrite(new QueueAttempt(group, groupCancellations[group.Id])))
            {
                throw new InvalidOperationException("Download queue is closed.");
            }
        }
    }

    private async Task DispatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (group, source) in channel.Reader.ReadAllAsync(cancellationToken))
            {
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task task;
                lock (sync)
                {
                    if (!ReferenceEquals(groupCancellations.GetValueOrDefault(group.Id), source))
                    {
                        continue;
                    }
                    task = RunGroupAfterRegistrationAsync(group, registered.Task, cancellationToken);
                    groupTasks.Add(task);
                    activeGroupTasks[group.Id] = task;
                }
                registered.SetResult();
                _ = task.ContinueWith(
                    completed =>
                    {
                        lock (sync)
                        {
                            groupTasks.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunGroupAfterRegistrationAsync(
        DownloadQueueGroup group,
        Task registration,
        CancellationToken cancellationToken)
    {
        await registration;
        await RunGroupAsync(group, cancellationToken);
    }

    private async Task RunGroupAsync(DownloadQueueGroup group, CancellationToken cancellationToken)
    {
        CancellationTokenSource groupCancellation;
        lock (sync)
        {
            groupCancellation = groupCancellations[group.Id];
        }
        var pausedForNetwork = false;
        SemaphoreSlim? presetInstanceGate = null;
        var presetInstanceGateHeld = false;
        try
        {
            if (group.Kind == DownloadQueueGroupKind.ModPresetApply
                && operationCoordinator is not null)
            {
                await operationCoordinator.RunAsync(
                    group.TargetInstanceId,
                    token => ProcessGroupAsync(group, token),
                    groupCancellation.Token);
            }
            else
            {
                if (group.Kind == DownloadQueueGroupKind.ModPresetApply)
                {
                    presetInstanceGate = presetInstanceGates.GetOrAdd(
                        group.TargetInstanceId,
                        static _ => new SemaphoreSlim(1, 1));
                    await presetInstanceGate.WaitAsync(groupCancellation.Token);
                    presetInstanceGateHeld = true;
                }
                await ProcessGroupAsync(group, groupCancellation.Token);
            }
        }
        catch (Exception exception) when (exception is OfflineModeException or OfflineTransitionException)
        {
            lock (sync)
            {
                if (userCanceledGroups.Contains(group.Id))
                {
                    CancelGroup(group);
                }
                else if (steamLoginWaitingGroups.Contains(group.Id))
                {
                    PauseForSteamLogin(group);
                }
                else
                {
                    PauseForNetwork(group);
                    pausedForNetwork = true;
                }
            }
            NotifyChanged();
        }
        catch (OperationCanceledException) when (groupCancellation.IsCancellationRequested)
        {
            lock (sync)
            {
                if (userCanceledGroups.Contains(group.Id))
                {
                    CancelGroup(group);
                }
                else if (steamLoginWaitingGroups.Contains(group.Id))
                {
                    PauseForSteamLogin(group);
                }
                else if (cancellationToken.IsCancellationRequested)
                {
                    ResetInterruptedGroup(group);
                }
                else
                {
                    CancelGroup(group);
                }
            }
            NotifyChanged();
        }
        catch (Exception exception)
        {
            lock (sync)
            {
                FailGroup(group, exception);
            }
            NotifyChanged();
        }
        finally
        {
            Exception? persistenceFailure = null;
            try
            {
                await PersistAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                persistenceFailure = exception;
                throw;
            }
            finally
            {
                CancellationTokenSource? completedCancellation;
                bool discardCache;
                lock (sync)
                {
                    if (groupCancellations.TryGetValue(group.Id, out var current)
                        && ReferenceEquals(current, groupCancellation))
                    {
                        // Retire the task and its cancellation source together before a new
                        // retry or resume can be mistaken for the previous attempt.
                        groupCancellations.Remove(group.Id);
                        activeGroupTasks.Remove(group.Id);
                        completedCancellation = current;
                    }
                    else
                    {
                        completedCancellation = null;
                    }
                    // Steam drains its in-flight chunk writes even after cancellation.
                    // Only the retiring worker can safely discard an active task's cache.
                    discardCache = userCanceledGroups.Remove(group.Id)
                        && completedCancellation is not null && persistenceFailure is null;
                    if (group.State != DownloadQueueGroupState.Pending)
                    {
                        steamLoginWaitingGroups.Remove(group.Id);
                    }
                    if (!discardCache)
                        CompletePendingGroup(persistenceFailure);
                    if (pausedForNetwork && group.State == DownloadQueueGroupState.WaitingForNetwork)
                    {
                        networkWaitingGroups.Add(group.Id);
                    }
                }
                completedCancellation?.Dispose();
                if (presetInstanceGateHeld)
                {
                    presetInstanceGate!.Release();
                }
                if (discardCache)
                {
                    try
                    {
                        await DiscardCanceledSteamCacheAsync(group);
                    }
                    finally
                    {
                        lock (sync)
                            CompletePendingGroup();
                    }
                }
            }
        }
        if (pausedForNetwork && networkPolicy?.IsOffline == false)
        {
            ScheduleNetworkStateUpdate();
        }
    }

    private async Task ProcessGroupAsync(DownloadQueueGroup group, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = networkPolicy?.GetOnlineCancellationToken();
        Update(group, null, () =>
        {
            group.State = DownloadQueueGroupState.Running;
            group.StartedAt ??= DateTimeOffset.UtcNow;
            group.Stage = "Starting";
        });
        await PersistAsync(cancellationToken);

        for (var index = 0; index < group.Items.Count; index++)
        {
            var item = group.Items[index];
            if (item.State == DownloadQueueItemState.Completed)
            {
                continue;
            }
            var succeeded = await TransferAsync(group, item, cancellationToken);
            if (succeeded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsUserCanceled(group))
                {
                    return;
                }
                succeeded = await InstallAsync(group, item, cancellationToken);
            }
            if (!succeeded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsUserCanceled(group))
                {
                    return;
                }
                lock (sync)
                {
                    BlockFollowingItems(group, index + 1, item);
                    group.State = DownloadQueueGroupState.Failed;
                    group.CompletedAt = DateTimeOffset.UtcNow;
                    group.Stage = "Failed";
                    group.Error = item.Error;
                    UpdateGroupProgress(group);
                }
                await PersistAsync(cancellationToken);
                NotifyChanged();
                return;
            }
        }

        lock (sync)
        {
            if (userCanceledGroups.Contains(group.Id)
                || group.State == DownloadQueueGroupState.Canceled)
            {
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            group.State = DownloadQueueGroupState.Completed;
            group.CompletedAt = DateTimeOffset.UtcNow;
            group.Stage = "Completed";
            group.Error = null;
            UpdateGroupProgress(group);
        }
        await PersistAsync(cancellationToken);
        NotifyChanged();
    }

    private async Task<bool> TransferAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        // RetryCount is persisted for display. A resumed transfer gets a fresh retry budget.
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _ = networkPolicy?.GetOnlineCancellationToken();
                Update(group, item, () =>
                {
                    item.State = DownloadQueueItemState.Transferring;
                    item.StartedAt ??= DateTimeOffset.UtcNow;
                    item.Stage = item.RetryCount == 0 ? "Downloading" : "Retrying";
                    item.Error = null;
                });
                await PersistAsync(cancellationToken);
                await executor.TransferAsync(group, item,
                    new InlineProgress<PackageTransferProgress>(
                        value => ReportProgress(group, item, value)),
                    networkGate,
                    cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is OfflineModeException or OfflineTransitionException)
            {
                throw;
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (executor.IsTransient(exception) && retry < DownloadRetryPolicy.MaxRetries)
                {
                    Update(group, item, () =>
                    {
                        item.RetryCount++;
                        item.BytesPerSecond = 0;
                        item.Stage = "Waiting to retry";
                    });
                    await PersistAsync(cancellationToken);
                    await retryPolicy.WaitAsync(retry, exception, networkPolicy,
                        () => Update(group, item, () => item.Stage = "Waiting for network"),
                        cancellationToken);
                    continue;
                }
                Update(group, item, () => FailItem(item, exception));
                errorReporter.Capture(exception, ErrorOperation.Download);
                return false;
            }
        }
    }

    private async Task<bool> InstallAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        try
        {
            if (executor.RequiresGameExit(item) && (IsTargetGameRunning?.Invoke(group) ?? isGameRunning()))
            {
                Update(group, item, () =>
                {
                    item.State = DownloadQueueItemState.WaitingForGameExit;
                    item.Stage = "Waiting for game exit";
                    item.BytesPerSecond = 0;
                });
                await PersistAsync(cancellationToken);
                while (true)
                {
                    var wake = gameExitSignal.CaptureWaitTask();
                    if (!(IsTargetGameRunning?.Invoke(group) ?? isGameRunning()))
                    {
                        break;
                    }
                    await gameExitSignal.WaitOrDelayAsync(wake, gameExitPollInterval, cancellationToken);
                }
            }
            Update(group, item, () =>
            {
                item.State = DownloadQueueItemState.Installing;
                item.Stage = "Installing";
                item.BytesPerSecond = 0;
            });
            await PersistAsync(cancellationToken);
            if (IsUserCanceled(group))
            {
                return false;
            }
            cancellationToken.ThrowIfCancellationRequested();
            await executor.InstallAsync(group, item, cancellationToken);
            lock (sync)
            {
                if (userCanceledGroups.Contains(group.Id)
                    || group.State == DownloadQueueGroupState.Canceled)
                {
                    return false;
                }
                cancellationToken.ThrowIfCancellationRequested();
                item.State = DownloadQueueItemState.Completed;
                item.CompletedAt = DateTimeOffset.UtcNow;
                item.Stage = "Completed";
                item.BytesPerSecond = 0;
                item.Error = null;
                group.Stage = item.Stage;
                UpdateGroupProgress(group);
            }
            NotifyChanged();
            await PersistAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Update(group, item, () => FailItem(item, exception));
            errorReporter.Capture(exception, ErrorOperation.Install);
            return false;
        }
    }

    private bool IsUserCanceled(DownloadQueueGroup group)
    {
        lock (sync)
        {
            return userCanceledGroups.Contains(group.Id)
                || group.State == DownloadQueueGroupState.Canceled;
        }
    }

    private void ReportProgress(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        PackageTransferProgress progress)
    {
        DownloadQueueGroup[]? snapshot = null;
        lock (sync)
        {
            var previousCompleted = item.CompletedBytes;
            var stageChanged = !string.Equals(item.Stage, progress.Stage, StringComparison.Ordinal);
            item.CompletedBytes = progress.CompletedBytes;
            item.TotalBytes = progress.TotalBytes;
            item.BytesPerSecond = progress.BytesPerSecond;
            item.Stage = progress.Stage;
            group.Stage = progress.Stage;
            UpdateGroupProgress(group);

            var now = Environment.TickCount64;
            var isTerminalProgress = progress.TotalBytes > 0 && progress.CompletedBytes >= progress.TotalBytes;
            if (stageChanged
                || previousCompleted == 0
                || isTerminalProgress
                || now - lastProgressNotifyTickMs >= ProgressNotifyIntervalMs)
            {
                lastProgressNotifyTickMs = now;
                if (QueueChanged is not null)
                {
                    snapshot = groups.Select(CloneGroup).ToArray();
                }
            }
        }
        if (snapshot is not null)
        {
            NotifyChanged(snapshot);
        }
    }

    private void Update(DownloadQueueGroup group, DownloadQueueItem? item, Action action)
    {
        DownloadQueueGroup[]? snapshot = null;
        lock (sync)
        {
            action();
            group.Stage = item?.Stage ?? group.Stage;
            UpdateGroupProgress(group);
            if (QueueChanged is not null)
            {
                snapshot = groups.Select(CloneGroup).ToArray();
            }
        }
        if (snapshot is not null)
        {
            NotifyChanged(snapshot);
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        await persistenceGate.WaitAsync(cancellationToken);
        try
        {
            DownloadQueueGroup[] snapshot;
            lock (sync)
            {
                snapshot = CreatePersistableSnapshot(groups);
            }
            if (persistOverride is not null)
            {
                await persistOverride(snapshot, cancellationToken);
            }
            else
            {
                await AtomicJsonStore.WriteAsync(storePath, snapshot, cancellationToken);
            }
        }
        finally
        {
            persistenceGate.Release();
        }
    }

    private static bool NormalizeLoadedGroup(DownloadQueueGroup group)
    {
        if (group.IsUserPaused && group.State is DownloadQueueGroupState.Pending or DownloadQueueGroupState.Running
            && group.Items.Any(SteamDownloadQueueGroupFactory.IsSteamItem))
        {
            PauseForSteamLogin(group);
            return false;
        }
        if (group.Kind == DownloadQueueGroupKind.ModDependencyRepair
            && group.State is DownloadQueueGroupState.Pending or DownloadQueueGroupState.Running
            && !group.Items.Any(item => item.State == DownloadQueueItemState.Failed))
        {
            ResetRepairItems(group);
            group.State = DownloadQueueGroupState.Pending;
            group.Stage = "Pending";
            group.CompletedAt = null;
            group.Error = null;
            UpdateGroupProgress(group);
            return true;
        }

        ResetPresetPreparationIfNoChangesApplied(group);

        for (var index = 0; index < group.Items.Count; index++)
        {
            var item = group.Items[index];
            if (item.State == DownloadQueueItemState.Failed)
            {
                BlockFollowingItems(group, index + 1, item);
                group.State = DownloadQueueGroupState.Failed;
                group.Stage = "Failed";
                group.Error = item.Error;
                group.CompletedAt ??= DateTimeOffset.UtcNow;
                UpdateGroupProgress(group);
                return false;
            }
            if (!IsTerminal(item.State))
            {
                item.State = DownloadQueueItemState.Pending;
                item.Stage = "Pending";
                item.BytesPerSecond = 0;
                item.Error = null;
            }
        }
        if (group.Items.All(item => item.State == DownloadQueueItemState.Completed))
        {
            group.State = DownloadQueueGroupState.Completed;
            group.Stage = "Completed";
            UpdateGroupProgress(group);
            return false;
        }
        group.State = DownloadQueueGroupState.Pending;
        group.Stage = "Pending";
        group.CompletedAt = null;
        group.Error = null;
        UpdateGroupProgress(group);
        return true;
    }

    private static void ValidateLoadedGroups(IReadOnlyList<DownloadQueueGroup> loaded)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in loaded)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || !ids.Add(group.Id))
            {
                throw new InvalidDataException("The persisted download queue contains an empty or duplicate group ID.");
            }
            ValidatePresetGroupStructure(group, persisted: true);
        }
    }

    private static void ValidatePresetGroupStructure(DownloadQueueGroup group, bool persisted)
    {
        if (group.Kind != DownloadQueueGroupKind.ModPresetApply)
        {
            return;
        }

        var itemIds = new HashSet<string>(StringComparer.Ordinal);
        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = !string.IsNullOrWhiteSpace(group.TargetInstanceId)
            && !string.IsNullOrWhiteSpace(group.ExpectedBuildId)
            && !string.IsNullOrWhiteSpace(group.ExpectedLoaderId)
            && group.Items.Count >= 2
            && group.Items[0].Kind == DownloadQueueItemKind.PresetPrepare
            && group.Items.Count(item => item.Kind == DownloadQueueItemKind.PresetPrepare) == 1
            && group.Items.All(item =>
                !string.IsNullOrWhiteSpace(item.Id)
                && itemIds.Add(item.Id)
                && !string.IsNullOrWhiteSpace(item.PackageId)
                && !string.IsNullOrWhiteSpace(item.LoaderId)
                && string.Equals(item.LoaderId, group.ExpectedLoaderId, StringComparison.OrdinalIgnoreCase))
            && group.Items.Skip(1).All(item =>
                item.Kind is DownloadQueueItemKind.PresetInstall
                    or DownloadQueueItemKind.PresetEnable
                    or DownloadQueueItemKind.PresetDisable
                && packageIds.Add(item.PackageId));
        if (valid)
        {
            return;
        }

        const string message = "A preset queue group must start with exactly one prepare item and contain consistent, unique change items.";
        if (persisted)
        {
            throw new InvalidDataException(message);
        }
        throw new ArgumentException(message, nameof(group));
    }

    private static void ResetInterruptedGroup(DownloadQueueGroup group)
    {
        if (group.Kind == DownloadQueueGroupKind.ModDependencyRepair)
        {
            ResetRepairItems(group);
        }
        else
        {
            ResetPresetPreparationIfNoChangesApplied(group);
            foreach (var item in group.Items.Where(item => !IsTerminal(item.State)))
            {
                item.State = DownloadQueueItemState.Pending;
                item.Stage = "Pending";
                item.BytesPerSecond = 0;
                item.Error = null;
            }
        }
        group.State = DownloadQueueGroupState.Pending;
        group.Stage = "Pending";
        group.Error = null;
        group.CompletedAt = null;
        UpdateGroupProgress(group);
    }

    private static void ResetPresetPreparationIfNoChangesApplied(DownloadQueueGroup group)
    {
        if (group.Kind != DownloadQueueGroupKind.ModPresetApply
            || group.Items.FirstOrDefault()?.Kind != DownloadQueueItemKind.PresetPrepare
            || group.Items[0].State != DownloadQueueItemState.Completed
            || group.Items.Skip(1).Any(item => item.State is
                DownloadQueueItemState.Completed or DownloadQueueItemState.Installing))
        {
            return;
        }
        var prepare = group.Items[0];
        prepare.State = DownloadQueueItemState.Pending;
        prepare.Stage = "Pending";
        prepare.CompletedBytes = 0;
        prepare.BytesPerSecond = 0;
        prepare.Error = null;
        prepare.CompletedAt = null;
    }

    private static void PauseForSteamLogin(DownloadQueueGroup group)
    {
        ResetInterruptedGroup(group);
        var stage = group.IsUserPaused ? "Paused" : "Waiting for Steam login";
        foreach (var item in group.Items.Where(item => !IsTerminal(item.State)))
        {
            item.State = DownloadQueueItemState.Pending;
            item.Stage = stage;
            item.BytesPerSecond = 0;
            item.Error = null;
        }
        group.State = DownloadQueueGroupState.Pending;
        group.Stage = stage;
        group.Error = null;
        group.CompletedAt = null;
        UpdateGroupProgress(group);
    }

    private static void PauseForNetwork(DownloadQueueGroup group)
    {
        ResetInterruptedGroup(group);
        foreach (var item in group.Items.Where(item => !IsTerminal(item.State)))
        {
            item.State = DownloadQueueItemState.WaitingForNetwork;
            item.Stage = "Waiting for network";
            item.BytesPerSecond = 0;
            item.Error = null;
        }
        group.State = DownloadQueueGroupState.WaitingForNetwork;
        group.Stage = "Waiting for network";
        group.Error = null;
        group.CompletedAt = null;
        UpdateGroupProgress(group);
    }

    private void NetworkPolicyChanged(object? sender, NetworkPolicyChangedEventArgs eventArgs) =>
        ScheduleNetworkStateUpdate();

    private void ScheduleNetworkStateUpdate()
    {
        lock (sync)
        {
            if (!initialized || shuttingDown || disposed)
            {
                return;
            }
        }
        lock (networkStateSync)
        {
            networkStateTask = networkStateTask.ContinueWith(
                static (_, state) => ((DownloadQueueService)state!).ApplyNetworkStateAsync(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ApplyNetworkStateAsync()
    {
        var notify = false;
        var resume = new List<DownloadQueueGroup>();
        try
        {
            await mutationGate.WaitAsync();
            try
            {
                lock (sync)
                {
                    if (shuttingDown || disposed || networkPolicy is null)
                    {
                        return;
                    }

                    if (networkPolicy.IsOffline)
                    {
                        foreach (var group in groups.Where(group =>
                                     group.State == DownloadQueueGroupState.Pending
                                     && !steamLoginWaitingGroups.Contains(group.Id)))
                        {
                            PauseForNetwork(group);
                            notify = true;
                        }
                    }
                    else
                    {
                        foreach (var groupId in networkWaitingGroups.ToArray())
                        {
                            var group = FindGroup(groupId);
                            if (group.State != DownloadQueueGroupState.WaitingForNetwork)
                            {
                                networkWaitingGroups.Remove(groupId);
                                continue;
                            }
                            ResetInterruptedGroup(group);
                            groupCancellations[group.Id] =
                                CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            networkWaitingGroups.Remove(group.Id);
                            if (pendingGroups++ == 0)
                            {
                                idle = NewSource();
                                idleFailure = null;
                            }
                            resume.Add(group);
                            notify = true;
                        }
                    }
                }

                if (notify)
                {
                    foreach (var group in resume)
                    {
                        Schedule(group);
                    }
                    await PersistAsync(CancellationToken.None);
                }
            }
            finally
            {
                mutationGate.Release();
            }
        }
        catch (Exception exception)
        {
            lock (sync)
            {
                backgroundFailure ??= exception;
            }
        }
        if (notify)
        {
            NotifyChanged();
        }
    }

    private static void ResetRepairItems(DownloadQueueGroup group)
    {
        foreach (var item in group.Items)
        {
            item.State = DownloadQueueItemState.Pending;
            item.Stage = "Pending";
            item.Error = null;
            item.RetryCount = 0;
            item.CompletedBytes = 0;
            item.BytesPerSecond = 0;
            item.StartedAt = null;
            item.CompletedAt = null;
        }
    }

    private static void CancelGroup(DownloadQueueGroup group)
    {
        group.IsUserPaused = false;
        foreach (var item in group.Items.Where(item => item.State != DownloadQueueItemState.Completed))
        {
            item.State = DownloadQueueItemState.Canceled;
            item.Stage = "Canceled";
            item.BytesPerSecond = 0;
            item.Error = null;
            item.CompletedAt = DateTimeOffset.UtcNow;
        }
        group.State = DownloadQueueGroupState.Canceled;
        group.Stage = "Canceled";
        group.Error = null;
        group.CompletedAt = DateTimeOffset.UtcNow;
        UpdateGroupProgress(group);
    }

    private static void FailGroup(DownloadQueueGroup group, Exception exception)
    {
        for (var index = 0; index < group.Items.Count; index++)
        {
            var item = group.Items[index];
            if (IsTerminal(item.State))
            {
                continue;
            }
            FailItem(item, exception);
            BlockFollowingItems(group, index + 1, item);
            break;
        }
        group.State = DownloadQueueGroupState.Failed;
        group.Stage = "Failed";
        group.Error = exception.Message;
        group.CompletedAt = DateTimeOffset.UtcNow;
        UpdateGroupProgress(group);
    }

    private static void FailItem(DownloadQueueItem item, Exception exception)
    {
        item.State = DownloadQueueItemState.Failed;
        item.Stage = "Failed";
        item.Error = exception.Message;
        item.BytesPerSecond = 0;
        item.CompletedAt = DateTimeOffset.UtcNow;
    }

    private static void BlockFollowingItems(
        DownloadQueueGroup group,
        int startIndex,
        DownloadQueueItem failed)
    {
        for (var index = startIndex; index < group.Items.Count; index++)
        {
            var item = group.Items[index];
            if (item.State == DownloadQueueItemState.Completed)
            {
                continue;
            }
            item.State = DownloadQueueItemState.Blocked;
            item.Stage = "Blocked";
            item.Error = $"Blocked by failed item '{failed.Name}'.";
            item.BytesPerSecond = 0;
            item.CompletedAt = DateTimeOffset.UtcNow;
        }
    }

    private static void UpdateGroupProgress(DownloadQueueGroup group)
    {
        long completed = 0;
        long total = 0;
        double speed = 0;
        var items = group.Items;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            completed += item.CompletedBytes;
            total += item.TotalBytes;
            if (item.State == DownloadQueueItemState.Transferring)
            {
                speed += item.BytesPerSecond;
            }
        }
        group.CompletedBytes = completed;
        group.TotalBytes = total;
        group.BytesPerSecond = speed;
    }

    private void CompletePendingGroup(Exception? failure = null)
    {
        idleFailure ??= failure;
        backgroundFailure ??= failure;
        if (--pendingGroups == 0)
        {
            if (idleFailure is null)
            {
                idle.TrySetResult();
            }
            else
            {
                idle.TrySetException(idleFailure);
            }
        }
    }

    private static bool IsTerminal(DownloadQueueGroup group) =>
        group.Items.Count > 0 && group.Items.All(item => IsTerminal(item.State));

    private static bool IsTerminal(DownloadQueueItemState state) => state is
        DownloadQueueItemState.Completed or DownloadQueueItemState.Failed
        or DownloadQueueItemState.Blocked or DownloadQueueItemState.Canceled;

    private DownloadQueueGroup FindGroup(string groupId) =>
        groups.FirstOrDefault(group => string.Equals(group.Id, groupId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Download group '{groupId}' was not found.");

    private DownloadQueueGroup? FindActiveDuplicate(DownloadQueueGroup group) =>
        groups.FirstOrDefault(candidate =>
            candidate.State is DownloadQueueGroupState.Pending
                or DownloadQueueGroupState.Running
                or DownloadQueueGroupState.WaitingForNetwork
            && string.Equals(candidate.DeduplicationKey, group.DeduplicationKey,
                StringComparison.OrdinalIgnoreCase));

    private void NotifyChanged()
    {
        if (QueueChanged is null)
        {
            return;
        }
        NotifyChanged(Groups);
    }

    private void NotifyChanged(IReadOnlyList<DownloadQueueGroup> snapshot)
    {
        foreach (var handler in QueueChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<IReadOnlyList<DownloadQueueGroup>>)handler)(snapshot);
            }
            catch
            {
                // Queue state must not depend on UI or logging subscribers.
            }
        }
    }

    private static DownloadQueueGroup CloneGroup(DownloadQueueGroup group) => group with
    {
        Items = group.Items.Select(item => item with { }).ToArray()
    };

    private static DownloadQueueGroup[] CreatePersistableSnapshot(
        IEnumerable<DownloadQueueGroup> source) => source
        .Where(group => group.State is not (
            DownloadQueueGroupState.Completed or DownloadQueueGroupState.Canceled))
        .Select(CloneGroup)
        .ToArray();

    private void ThrowIfNotReady()
    {
        ThrowIfDisposed();
        if (!initialized)
        {
            throw new InvalidOperationException("Download queue is not initialized.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    private static TaskCompletionSource CompletedSource()
    {
        var source = NewSource();
        source.SetResult();
        return source;
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal sealed class DuplicateDownloadException() : InvalidOperationException("This task is already in the download queue.");

internal readonly record struct DownloadQueueSummary(
    int ActiveCount,
    double TotalBytesPerSecond,
    long ActiveCompletedBytes,
    long ActiveTotalBytes,
    bool CanRetryAll,
    bool CanPauseAll,
    bool CanResumeAll,
    bool CanCancelAll,
    bool CanClearCompleted);
