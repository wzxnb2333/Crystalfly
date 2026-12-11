using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Crystalfly.App.Services;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Transactions;
using Crystalfly.Steam.Downloads;

namespace Crystalfly.App.Downloads;

public delegate Task<SteamDownloadResult> SteamQueueDownloadAsync(
    SteamDownloadRequest request,
    Action<SteamDownloadProgress> progress,
    CancellationToken cancellationToken);

public sealed class SteamDownloadQueueExecutor(
    IDownloadQueueExecutor fallback,
    SteamQueueDownloadAsync download,
    Func<ulong, string?> resolveBuildId,
    Func<bool>? isLoggedOn = null,
    TimeSpan? loginPollInterval = null,
    InstanceOperationCoordinator? operationCoordinator = null,
    INetworkPolicy? networkPolicy = null,
    Func<string, IReadOnlyDictionary<string, string>?>? resolveRepairHashes = null,
    Func<GameId, ulong, string?>? resolveGameBuildId = null,
    Func<GameId, string, IReadOnlyDictionary<string, string>?>? resolveGameRepairHashes = null) : IDownloadQueueExecutor
{
    private readonly SemaphoreSlim steamDownloadGate = new(1, 1);
    private readonly Func<bool> isLoggedOn = isLoggedOn ?? (static () => true);
    private readonly TimeSpan loginPollInterval = loginPollInterval ?? TimeSpan.FromMilliseconds(500);
    private readonly AsyncWakeSignal loginStateSignal = new();
    private readonly InstanceOperationCoordinator operationCoordinator = operationCoordinator ?? new();
    private readonly Func<string, IReadOnlyDictionary<string, string>?> resolveRepairHashes =
        resolveRepairHashes ?? (static _ => null);

    public void NotifyLoginStateChanged() => loginStateSignal.Signal();

    public bool RequiresGameExit(DownloadQueueItem item) =>
        SteamDownloadQueueGroupFactory.IsSteamRepairItem(item)
            ? true
            : SteamDownloadQueueGroupFactory.IsSteamItem(item)
            ? false
            : fallback.RequiresGameExit(item);

    public bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is TimeoutException or TaskCanceledException or SocketException
            || exception is HttpRequestException requestException
                && (requestException.StatusCode is null
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    || (int)requestException.StatusCode is >= 500 and <= 599)
            || fallback.IsTransient(exception);
    }

    public async Task TransferAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        IProgress<PackageTransferProgress> progress,
        SemaphoreSlim networkGate,
        CancellationToken cancellationToken)
    {
        if (!SteamDownloadQueueGroupFactory.IsSteamItem(item))
        {
            await fallback.TransferAsync(group, item, progress, networkGate, cancellationToken);
            return;
        }

        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(networkGate);
        CancellationToken onlineCancellation = networkPolicy?.GetOnlineCancellationToken() ?? default;
        using var linkedCancellation = onlineCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onlineCancellation)
            : null;
        CancellationToken transferCancellation = linkedCancellation?.Token ?? cancellationToken;
        ulong? requestedManifest = ParseManifestId(item.PackagePath);
        string staging = SteamDownloadQueueGroupFactory.GetStagingDirectory(group);
        while (true)
        {
            var wake = loginStateSignal.CaptureWaitTask();
            if (isLoggedOn())
            {
                break;
            }
            progress.Report(new PackageTransferProgress(0, 0, 0, "Waiting for Steam login"));
            await loginStateSignal.WaitOrDelayAsync(wake, loginPollInterval, transferCancellation);
        }
        var steamGateTaken = false;
        Exception? failure = null;
        try
        {
            await steamDownloadGate.WaitAsync(transferCancellation);
            steamGateTaken = true;
            while (true)
            {
                var wake = loginStateSignal.CaptureWaitTask();
                if (isLoggedOn())
                {
                    break;
                }
                progress.Report(new PackageTransferProgress(0, 0, 0, "Waiting for Steam login"));
                await loginStateSignal.WaitOrDelayAsync(wake, loginPollInterval, transferCancellation);
            }
            DeleteDirectory(staging);
            SteamDownloadResult result;
            await networkGate.WaitAsync(transferCancellation);
            try
            {
                var repair = SteamDownloadQueueGroupFactory.IsSteamRepairItem(item);
                var repairHashes = repair
                    ? (resolveGameRepairHashes is not null ? resolveGameRepairHashes(group.GameId, group.ExpectedBuildId)
                        : group.GameId == GameId.HollowKnight ? resolveRepairHashes(group.ExpectedBuildId) : null)
                        ?? (group.ExpectedBuildId.StartsWith("steam-manifest-", StringComparison.Ordinal) || group.ExpectedBuildId.StartsWith("steam-public-", StringComparison.Ordinal)
                            ? new Dictionary<string, string>() : throw new InvalidDataException("Repair build hashes are unavailable."))
                    : null;
                result = await download(
                    new SteamDownloadRequest(
                        staging,
                        requestedManifest,
                        RepairSourceDirectory: repair ? group.TargetInstanceRoot : null,
                        RepairSha256: repairHashes,
                        ChunkCacheDirectory: SteamDownloadQueueGroupFactory.GetChunkCacheDirectory(group),
                        AppId: GameDefinition.Get(group.GameId).SteamAppId,
                        DepotId: GameDefinition.Get(group.GameId).WindowsDepotId),
                    value => progress.Report(new PackageTransferProgress(
                        value.CompletedBytes,
                        value.TotalBytes,
                        value.BytesPerSecond,
                        value.CurrentFile)),
                    transferCancellation);
            }
            finally
            {
                networkGate.Release();
            }
            ValidateResult(result, staging, requestedManifest, group.GameId);
            await AtomicJsonStore.WriteAsync(
                Path.Combine(staging, InstanceDirectory.PendingDownloadMarkerFileName),
                new SteamQueueTransferState
                {
                    GameId = group.GameId,
                    ManifestId = result.ManifestId,
                    InstanceId = group.TargetInstanceId
                },
                transferCancellation);
        }
        catch (OperationCanceledException exception) when (
            onlineCancellation.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            failure = new OfflineTransitionException(exception, onlineCancellation);
            throw failure;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (failure is not null)
            {
                TryDeleteDirectory(staging, failure, "Crystalfly.SteamStagingCleanupError");
            }
            if (steamGateTaken)
            {
                steamDownloadGate.Release();
            }
        }
    }

    public async Task InstallAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        if (!SteamDownloadQueueGroupFactory.IsSteamItem(item))
        {
            await fallback.InstallAsync(group, item, cancellationToken);
            return;
        }

        await operationCoordinator.RunAsync(
            group.TargetInstanceId,
            token => SteamDownloadQueueGroupFactory.IsSteamRepairItem(item)
                ? PublishRepairAsync(group, item, token)
                : PublishAsync(group, item, token),
            cancellationToken);
    }

    private static async Task PublishRepairAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        var staging = SteamDownloadQueueGroupFactory.GetStagingDirectory(group);
        var destination = Path.GetFullPath(group.TargetInstanceRoot);
        var statePath = Path.Combine(staging, InstanceDirectory.PendingDownloadMarkerFileName);
        _ = await ReadTransferStateAsync(statePath, group, item, cancellationToken);
        var instance = await InstanceSidecar.LoadAsync(destination, cancellationToken)
            ?? throw new InvalidDataException(
                $"Repair target sidecar metadata is missing; expected '{InstanceSidecar.GetMarkerPath(destination)}'. "
                + "The instance may be corrupted.");
        if (instance.GameId != group.GameId || !string.Equals(instance.Id, group.TargetInstanceId, StringComparison.Ordinal)
            || !string.Equals(instance.BuildId, group.ExpectedBuildId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Repair target no longer matches the queued instance.");
        }
        File.Delete(statePath);
        var versionRoot = Directory.GetParent(destination)?.FullName
            ?? throw new InvalidDataException("Repair target must have a version root.");
        await FileTransaction.ApplyDirectoryAsync(
            staging,
            destination,
            Path.Combine(versionRoot, ".crystalfly", "transactions"),
            "repair-game-files",
            cancellationToken);
        DeleteDirectory(staging);
    }

    private async Task PublishAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        string staging = SteamDownloadQueueGroupFactory.GetStagingDirectory(group);
        string destination = Path.GetFullPath(group.TargetInstanceRoot);
        var moved = false;
        Exception? failure = null;
        try
        {
            string statePath = Path.Combine(staging, InstanceDirectory.PendingDownloadMarkerFileName);
            SteamQueueTransferState state = await ReadTransferStateAsync(
                statePath, group, item, cancellationToken);
            string buildId = ResolveBuildId(group.GameId, item, state.ManifestId);
            if (File.Exists(destination))
            {
                throw new IOException($"Instance destination already exists: {destination}");
            }
            if (Directory.Exists(destination))
            {
                await RecoverExistingDestinationAsync(
                    group, item, state, buildId, staging, destination, cancellationToken);
                return;
            }

            Directory.Move(staging, destination);
            moved = true;
            await InstanceSidecar.SaveAsync(CreateInstanceRecord(group, destination, buildId), cancellationToken);
            File.Delete(Path.Combine(destination, InstanceDirectory.PendingDownloadMarkerFileName));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (failure is not null)
            {
                if (!moved)
                {
                    TryDeleteDirectory(staging, failure, "Crystalfly.SteamPublishCleanupError");
                }
            }
        }
    }

    private async Task RecoverExistingDestinationAsync(
        DownloadQueueGroup group,
        DownloadQueueItem item,
        SteamQueueTransferState stagedState,
        string buildId,
        string staging,
        string destination,
        CancellationToken cancellationToken)
    {
        if (File.Exists(InstanceSidecar.GetMarkerPath(destination)))
        {
            InstanceRecord existing = await InstanceSidecar.LoadAsync(destination, cancellationToken)
                ?? throw new InvalidDataException(
                    $"Existing Steam instance sidecar metadata is missing; expected '{InstanceSidecar.GetMarkerPath(destination)}'. "
                    + "The instance may be corrupted.");
            if (!IsMatchingInstance(existing, group, destination, buildId))
            {
                throw new InvalidDataException("Existing Steam instance target does not match the queue request.");
            }
            File.Delete(Path.Combine(destination, InstanceDirectory.PendingDownloadMarkerFileName));
            DeleteDirectory(staging);
            return;
        }

        string destinationStatePath = Path.Combine(
            destination,
            InstanceDirectory.PendingDownloadMarkerFileName);
        if (!File.Exists(destinationStatePath))
        {
            throw new IOException($"Instance destination already exists: {destination}");
        }
        SteamQueueTransferState destinationState = await ReadTransferStateAsync(
            destinationStatePath, group, item, cancellationToken);
        if (destinationState.ManifestId != stagedState.ManifestId)
        {
            throw new InvalidDataException("Existing Steam destination manifest does not match the new download.");
        }

        await InstanceSidecar.SaveAsync(CreateInstanceRecord(group, destination, buildId), cancellationToken);
        File.Delete(destinationStatePath);
        DeleteDirectory(staging);
    }

    private static InstanceRecord CreateInstanceRecord(
        DownloadQueueGroup group,
        string destination,
        string buildId) => new()
    {
        GameId = group.GameId,
        Id = group.TargetInstanceId,
        Name = group.TargetInstanceName,
        RootPath = destination,
        BuildId = buildId,
        ProvisioningMode = InstanceProvisioningMode.Downloaded,
        CreatedAt = group.CreatedAt
    };

    private static bool IsMatchingInstance(
        InstanceRecord instance,
        DownloadQueueGroup group,
        string destination,
        string buildId) =>
        instance.GameId == group.GameId
        && string.Equals(instance.Id, group.TargetInstanceId, StringComparison.Ordinal)
        && string.Equals(instance.Name, group.TargetInstanceName, StringComparison.Ordinal)
        && string.Equals(instance.BuildId, buildId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(
            Path.GetFullPath(instance.RootPath),
            destination,
            StringComparison.OrdinalIgnoreCase)
        && instance.ProvisioningMode == InstanceProvisioningMode.Downloaded;

    private static async Task<SteamQueueTransferState> ReadTransferStateAsync(
        string statePath,
        DownloadQueueGroup group,
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        SteamQueueTransferState state = await AtomicJsonStore.ReadAsync<SteamQueueTransferState>(
            statePath,
            cancellationToken);
        if (state.GameId != group.GameId || !string.Equals(state.InstanceId, group.TargetInstanceId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Downloaded Steam target does not match the queue request.");
        }
        ulong? requestedManifest = ParseManifestId(item.PackagePath);
        if (requestedManifest is not null && requestedManifest != state.ManifestId)
        {
            throw new InvalidDataException("Downloaded Steam manifest does not match the queue request.");
        }
        return state;
    }

    private string ResolveBuildId(GameId gameId, DownloadQueueItem item, ulong manifestId)
    {
        string requestedBuildId = item.PackageId[SteamDownloadQueueGroupFactory.PackagePrefix.Length..];
        string? resolvedBuildId = resolveGameBuildId is not null
            ? resolveGameBuildId(gameId, manifestId)
            : gameId == GameId.HollowKnight ? resolveBuildId(manifestId) : null;
        if (string.Equals(requestedBuildId, "public", StringComparison.Ordinal))
        {
            return resolvedBuildId
                ?? $"steam-public-{manifestId.ToString(CultureInfo.InvariantCulture)}";
        }
        if (string.Equals(
                requestedBuildId,
                SteamDownloadQueueGroupFactory.CustomManifestBuildId,
                StringComparison.Ordinal))
        {
            return resolvedBuildId
                ?? $"steam-manifest-{manifestId.ToString(CultureInfo.InvariantCulture)}";
        }
        if (string.IsNullOrWhiteSpace(requestedBuildId)
            || !string.Equals(requestedBuildId, resolvedBuildId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Requested build '{requestedBuildId}' does not match Steam manifest {manifestId}.");
        }
        return requestedBuildId;
    }

    private static ulong? ParseManifestId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong manifest)
            ? manifest
            : throw new InvalidDataException("Steam download item contains an invalid manifest ID.");
    }

    private static void ValidateResult(
        SteamDownloadResult result,
        string staging,
        ulong? requestedManifest, GameId gameId)
    {
        if (result.AppId != GameDefinition.Get(gameId).SteamAppId
            || result.DepotId != GameDefinition.Get(gameId).WindowsDepotId
            || !string.Equals(
                Path.GetFullPath(result.StagingDirectory),
                Path.GetFullPath(staging),
                StringComparison.OrdinalIgnoreCase)
            || requestedManifest is not null && requestedManifest != result.ManifestId
            || !Directory.Exists(staging))
        {
            throw new InvalidDataException("Steam downloader returned a result that does not match the queue request.");
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void TryDeleteDirectory(string path, Exception failure, string dataKey)
    {
        try
        {
            DeleteDirectory(path);
        }
        catch (Exception cleanupException)
        {
            failure.Data[dataKey] = cleanupException;
        }
    }

    private sealed record SteamQueueTransferState
    {
        public GameId GameId { get; init; } = GameId.HollowKnight;

        public required ulong ManifestId { get; init; }

        public required string InstanceId { get; init; }
    }
}
