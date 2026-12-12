using System.Globalization;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Downloads;

public static class SteamDownloadQueueGroupFactory
{
    internal const string PackagePrefix = "steam:";
    internal const string RepairPackagePrefix = "steam-repair:";
    internal const string LoaderId = "steam-depot";
    internal const string CustomManifestBuildId = "manifest";

    public static DownloadQueueGroup Create(
        string buildId,
        string displayName,
        ulong? manifestId,
        string versionRoot,
        string instanceName,
        DateTimeOffset? createdAt = null, GameId gameId = GameId.HollowKnight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buildId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);

        string fullVersionRoot = Path.GetFullPath(versionRoot);
        string targetRoot = InstanceDirectory.ResolveUnderRoot(fullVersionRoot, instanceName);
        string id = Guid.NewGuid().ToString("N");
        string manifest = manifestId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return new DownloadQueueGroup
        {
            Id = id,
            GameId = gameId,
            DeduplicationKey = $"steam-instance:{gameId}:{targetRoot}",
            Kind = DownloadQueueGroupKind.AssetInstall,
            Name = displayName,
            TargetInstanceId = Guid.NewGuid().ToString("N"),
            TargetInstanceName = instanceName,
            TargetInstanceRoot = targetRoot,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            State = DownloadQueueGroupState.Pending,
            Stage = "Pending",
            Items =
            [
                new DownloadQueueItem
                {
                    Id = $"{id}:game",
                    Kind = DownloadQueueItemKind.Asset,
                    PackageId = PackagePrefix + buildId,
                    Name = displayName,
                    Version = displayName,
                    LoaderId = LoaderId,
                    PackagePath = manifest,
                    State = DownloadQueueItemState.Pending,
                    Stage = "Pending"
                }
            ]
        };
    }

    public static DownloadQueueGroup CreateCustomManifest(
        ulong manifestId,
        string displayName,
        string versionRoot,
        string instanceName,
        DateTimeOffset? createdAt = null, GameId gameId = GameId.HollowKnight)
    {
        if (manifestId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(manifestId));
        }
        string targetRoot = InstanceDirectory.ResolveUnderRoot(Path.GetFullPath(versionRoot), instanceName);
        if (File.Exists(targetRoot) || Directory.Exists(targetRoot))
        {
            throw new IOException($"Instance destination already exists: {targetRoot}");
        }
        return Create(
            CustomManifestBuildId,
            displayName,
            manifestId,
            versionRoot,
            instanceName,
            createdAt, gameId);
    }

    public static DownloadQueueGroup CreateRepair(
        InstanceRecord instance,
        GameBuild build,
        LoaderManifest? loader = null,
        DateTimeOffset? createdAt = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(build);
        if (build.GameId != instance.GameId)
            throw new InvalidDataException("Cross-game repair is not allowed.");
        if (!ulong.TryParse(build.ManifestId, NumberStyles.None, CultureInfo.InvariantCulture, out var manifestId)
            || manifestId == 0)
        {
            throw new InvalidDataException($"Build '{build.Id}' has no valid Steam manifest ID.");
        }
        if (build.Id != instance.BuildId) throw new InvalidDataException("Repair build does not match the instance.");
        return CreateRepairCore(instance, build.Id, build.DisplayVersion, manifestId, loader, createdAt);
    }

    public static DownloadQueueGroup CreateManifestRepair(InstanceRecord instance, ulong manifestId)
    {
        if (manifestId == 0 || instance.BuildId != $"steam-manifest-{manifestId}" && instance.BuildId != $"steam-public-{manifestId}")
            throw new InvalidDataException("The manifest must be recorded on the instance.");
        return CreateRepairCore(instance, instance.BuildId, instance.BuildId, manifestId, null, null);
    }

    private static DownloadQueueGroup CreateRepairCore(InstanceRecord instance, string buildId, string version,
        ulong manifestId, LoaderManifest? loader, DateTimeOffset? createdAt)
    {
        var target = Path.GetFullPath(instance.RootPath);
        var id = Guid.NewGuid().ToString("N");
        var items = new List<DownloadQueueItem>
        {
            new()
            {
                Id = $"{id}:game-repair",
                Kind = DownloadQueueItemKind.Asset,
                PackageId = RepairPackagePrefix + buildId,
                Name = version,
                Version = version,
                LoaderId = LoaderId,
                PackagePath = manifestId.ToString(CultureInfo.InvariantCulture),
                State = DownloadQueueItemState.Pending,
                Stage = "Pending"
            }
        };
        if (loader is not null)
        {
            items.Add(new DownloadQueueItem
            {
                Id = $"{id}:loader-repair",
                Kind = DownloadQueueItemKind.LoaderRepair,
                PackageId = loader.Id,
                Name = loader.Name,
                Version = loader.Version,
                LoaderId = loader.Id,
                DownloadUrl = loader.DownloadUrl,
                SizeBytes = loader.SizeBytes,
                Sha256 = loader.Sha256,
                State = DownloadQueueItemState.Pending,
                Stage = "Pending"
            });
        }
        return new DownloadQueueGroup
        {
            Id = id,
            GameId = instance.GameId,
            DeduplicationKey = $"steam-repair:{instance.Id}",
            Kind = DownloadQueueGroupKind.InstanceRepair,
            Name = instance.Name,
            TargetInstanceId = instance.Id,
            TargetInstanceName = instance.Name,
            TargetInstanceRoot = target,
            ExpectedBuildId = buildId,
            ExpectedLoaderId = loader?.Id ?? string.Empty,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            State = DownloadQueueGroupState.Pending,
            Stage = "Pending",
            Items = items
        };
    }

    public static string GetStagingDirectory(DownloadQueueGroup group)
    {
        string versionRoot = GetVersionRoot(group);
        return Path.Combine(versionRoot, ".crystalfly", "downloads", $"steam-{group.Id}");
    }

    public static string GetChunkCacheDirectory(DownloadQueueGroup group) =>
        Path.Combine(GetVersionRoot(group), ".crystalfly", "steam-chunks", group.Id);

    internal static string? GetOwnedChunkCacheDirectory(DownloadQueueGroup group)
    {
        if (group.Items.Count == 0 || string.IsNullOrEmpty(group.Items[0].PackageId)
            || !IsSteamItem(group.Items[0]) || string.IsNullOrWhiteSpace(group.TargetInstanceId)
            || !Path.IsPathFullyQualified(group.TargetInstanceRoot)
            || Path.GetFullPath(group.TargetInstanceRoot) != group.TargetInstanceRoot
            || !Guid.TryParseExact(group.Id, "N", out var id) || id.ToString("N") != group.Id)
            return null;

        var item = group.Items[0];
        var matches = IsSteamRepairItem(item)
            ? group.Kind == DownloadQueueGroupKind.InstanceRepair && item.Id == $"{group.Id}:game-repair"
                && group.DeduplicationKey == $"steam-repair:{group.TargetInstanceId}"
            : group.Kind == DownloadQueueGroupKind.AssetInstall && item.Id == $"{group.Id}:game"
                && group.DeduplicationKey == $"steam-instance:{group.GameId}:{group.TargetInstanceRoot}";
        return matches ? GetChunkCacheDirectory(group) : null;
    }

    private static string GetVersionRoot(DownloadQueueGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!Guid.TryParseExact(group.Id, "N", out _))
        {
            throw new InvalidDataException("Steam download group ID must be a GUID in N format.");
        }
        string targetRoot = Path.GetFullPath(group.TargetInstanceRoot);
        string versionRoot = Directory.GetParent(targetRoot)?.FullName
            ?? throw new InvalidDataException("Steam download target must have a version root.");
        if (!string.Equals(
                InstanceDirectory.ResolveUnderRoot(versionRoot, group.TargetInstanceName),
                targetRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Steam download target does not match its instance name.");
        }
        return versionRoot;
    }

    internal static bool IsSteamItem(DownloadQueueItem item) =>
        item.Kind == DownloadQueueItemKind.Asset
        && string.Equals(item.LoaderId, LoaderId, StringComparison.Ordinal)
        && (item.PackageId.StartsWith(PackagePrefix, StringComparison.Ordinal)
            || item.PackageId.StartsWith(RepairPackagePrefix, StringComparison.Ordinal));

    internal static bool IsSteamRepairItem(DownloadQueueItem item) =>
        IsSteamItem(item)
        && item.PackageId.StartsWith(RepairPackagePrefix, StringComparison.Ordinal);
}
