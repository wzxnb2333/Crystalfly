using Crystalfly.Core.Configuration;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Instances;

public static class InstanceCloneService
{
    public static async Task<InstanceRecord> CloneAsync(
        string sourceRoot,
        string name,
        string instanceId,
        CancellationToken cancellationToken = default,
        bool shareContent = true,
        bool customSpeedrun = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        sourceRoot = Path.GetFullPath(sourceRoot);
        InstanceDirectory.RejectReparseAncestors(sourceRoot);
        _ = InstanceSidecar.GetMetadataPath(sourceRoot, instanceId);
        var versionRoot = Directory.GetParent(sourceRoot)?.FullName
            ?? throw new ArgumentException("Source root must have a parent directory.", nameof(sourceRoot));
        var destinationRoot = InstanceDirectory.ResolveUnderRoot(versionRoot, name);
        if (Directory.Exists(destinationRoot) || File.Exists(destinationRoot))
        {
            throw new IOException($"Destination '{destinationRoot}' already exists.");
        }

        var sourceRecord = await InstanceSidecar.LoadStoredAsync(sourceRoot, cancellationToken)
            ?? throw new InvalidDataException(
                $"Instance sidecar metadata is missing; expected '{InstanceSidecar.GetMarkerPath(sourceRoot)}'. "
                + "The instance may be corrupted.");
        if (await InstanceImportService.HasDifferentOwnerAsync(sourceRecord, sourceRoot, cancellationToken))
            throw new InvalidDataException("The source marker belongs to another instance.");
        sourceRecord = sourceRecord with { RootPath = sourceRoot };
        if (customSpeedrun && (sourceRecord.GameId != GameId.Silksong || sourceRecord.Purpose != InstancePurpose.General))
            throw new InvalidOperationException("A custom Silksong speedrun instance requires a general Silksong source.");
        var stagingRoot = Path.Combine(versionRoot, ".crystalfly", "staging", $"clone-{Guid.NewGuid():N}");
        var gameDataRoot = new CrystalflyPaths(versionRoot, false).GetVersionDataRoot(versionRoot, sourceRecord.GameId);
        var sourceState = InstanceDirectory.ResolveUnderRoot(Path.Combine(gameDataRoot, "instances"), sourceRecord.Id);
        var clonedState = InstanceDirectory.ResolveUnderRoot(Path.Combine(gameDataRoot, "instances"), instanceId);
        var metadataRoot = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destinationRoot, instanceId))!;
        var stagingState = stagingRoot + "-state";
        var stagingMetadata = stagingRoot + "-metadata";
        InstanceDirectory.RejectReparseAncestors(stagingRoot);
        InstanceDirectory.RejectReparseAncestors(metadataRoot);
        InstanceDirectory.RejectReparseAncestors(clonedState);
        if (Directory.Exists(metadataRoot) || File.Exists(metadataRoot))
            throw new IOException("Clone instance identity already exists.");
        if (sourceRecord.GameId == GameId.Silksong)
        {
            InstanceDirectory.RejectReparseAncestors(sourceState);
            if (await LocalLowIsolationService.HasPendingSaveOperationAsync(gameDataRoot, sourceRecord.Id, cancellationToken))
                throw new InvalidOperationException("Resolve the pending save operation before cloning the instance.");
        }
        var copyGameState = sourceRecord.GameId == GameId.Silksong && Directory.Exists(sourceState);
        if (sourceRecord.GameId == GameId.Silksong && (Directory.Exists(clonedState) || File.Exists(clonedState)))
            throw new IOException("Clone save state already exists.");
        shareContent &= SharedGameContentStore.IsSupported(sourceRoot);
        if (shareContent && !SharedGameContentStore.IsSteamDirectory(sourceRoot))
            sourceRecord = await new SharedGameContentStore(versionRoot).OptimizeAsync(sourceRecord, cancellationToken);
        var gamePublished = false;
        var metadataOwned = false;
        string? metadataHash = null;
        string? stateHash = null;
        var stateOwned = false;
        try
        {
            var sharedFiles = await CopyDirectoryAsync(sourceRoot, stagingRoot, cancellationToken, shareContent ? sourceRecord.GameId : null);
            if (copyGameState)
            {
                await CopyDirectoryAsync(sourceState, stagingState, cancellationToken);
                var snapshots = Path.Combine(stagingState, "snapshots");
                if (Directory.Exists(snapshots))
                    foreach (var directory in Directory.EnumerateDirectories(snapshots))
                    {
                        var metadata = Path.Combine(directory, "snapshot.json");
                        var snapshot = await AtomicJsonStore.ReadAsync<NamedSnapshot>(metadata, cancellationToken);
                        if (snapshot.GameId != sourceRecord.GameId || snapshot.Id != Path.GetFileName(directory))
                            throw new InvalidDataException("Invalid snapshot in clone source.");
                        var copied = snapshot with { SourcePath = Path.Combine(clonedState, "local-low"),
                            SnapshotPath = Path.Combine(clonedState, "snapshots", snapshot.Id, "data") };
                        await AtomicJsonStore.WriteAsync(metadata, copied, cancellationToken);
                        await AtomicJsonStore.WriteAsync(metadata, copied, cancellationToken);
                    }
            }
            if (sourceRecord.GameId == GameId.Silksong && !File.Exists(Path.Combine(stagingRoot, "steam_appid.txt")))
                await File.WriteAllTextAsync(Path.Combine(stagingRoot, "steam_appid.txt"), GameDefinition.Silksong.SteamAppId.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);
            var clone = sourceRecord with
            {
                Id = instanceId,
                Name = name,
                RootPath = destinationRoot,
                SpeedrunLiveSplitPath = GameDirectoryMigrationService.RelocateBoundFile(sourceRecord.SpeedrunLiveSplitPath, sourceRoot, destinationRoot),
                ParentInstanceId = sourceRecord.Id,
                ParentInstanceName = sourceRecord.Name,
                UsesSharedContent = sharedFiles,
                CreatedAt = DateTimeOffset.UtcNow
            };
            if (customSpeedrun)
                clone = clone with
                {
                    Purpose = InstancePurpose.CustomSpeedrun,
                    ProvisioningMode = InstanceProvisioningMode.FullCopy,
                    SpeedrunTemplateId = null,
                    SpeedrunRulesRevision = null,
                    SpeedrunSaveStatesMode = SpeedrunSaveStatesMode.None,
                    LoadNormaliserSeconds = null,
                    SpeedrunLiveSplitPath = null
                };
            await InstanceSidecar.SaveAtAsync(clone, stagingRoot, Path.Combine(stagingMetadata, "instance.json"), cancellationToken);
            metadataHash = await LocalLowDirectory.HashAsync(stagingMetadata, true, cancellationToken);
            if (copyGameState) stateHash = await LocalLowDirectory.HashAsync(stagingState, true, cancellationToken);

            // The game rename is the commit point: discovery must never see a game without its
            // own primary + backup marker, registration and (if applicable) isolated saves.
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stagingMetadata, metadataRoot);
            metadataOwned = true;
            if (copyGameState)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(clonedState)!);
                Directory.Move(stagingState, clonedState);
                stateOwned = true;
            }
            Directory.Move(stagingRoot, destinationRoot);
            gamePublished = true;
            return shareContent && !clone.UsesSharedContent && !SharedGameContentStore.IsSteamDirectory(destinationRoot)
                ? await new SharedGameContentStore(versionRoot).OptimizeAsync(clone, cancellationToken)
                : clone;
        }
        catch when (!gamePublished)
        {
            // Once published, the clone may already be in use. A failed optimization must not
            // remove it. Before publication, roll back only unchanged data installed by this call.
            if (Directory.Exists(stagingRoot))
            {
                if (stateOwned && await LocalLowDirectory.HashAsync(clonedState, true, CancellationToken.None) == stateHash)
                    Directory.Move(clonedState, stagingState);
                if (metadataOwned && await LocalLowDirectory.HashAsync(metadataRoot, true, CancellationToken.None) == metadataHash)
                    Directory.Move(metadataRoot, stagingMetadata);
                Directory.Delete(stagingRoot, recursive: true);
            }
            if (Directory.Exists(stagingMetadata)) Directory.Delete(stagingMetadata, recursive: true);
            if (Directory.Exists(stagingState)) Directory.Delete(stagingState, recursive: true);
            throw;
        }
    }

    private static async Task<bool> CopyDirectoryAsync(
        string sourceRoot,
        string destinationRoot,
        CancellationToken cancellationToken,
        GameId? sharedGame = null)
    {
        Directory.CreateDirectory(destinationRoot);
        foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectReparsePoint(directory);
            Directory.CreateDirectory(Path.Combine(destinationRoot, Path.GetRelativePath(sourceRoot, directory)));
        }

        var sharedFiles = false;
        var marker = InstanceSidecar.GetMarkerPath(sourceRoot);
        var pool = sharedGame is { } id && OperatingSystem.IsWindows()
            ? new SharedGameContentStore(Directory.GetParent(sourceRoot)!.FullName).ReadPoolIdentities(cancellationToken, id)
            : null;
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectReparsePoint(file);
            if (string.Equals(file, marker, StringComparison.OrdinalIgnoreCase)
                || string.Equals(file, marker + ".bak", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destination = Path.Combine(destinationRoot, Path.GetRelativePath(sourceRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (sharedGame is { } game && pool is not null && SharedGameContentStore.TryCloneFile(file, destination,
                    Path.GetRelativePath(sourceRoot, file), game, pool))
            {
                sharedFiles = true;
                continue;
            }
            await using var input = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
        }
        return sharedFiles;
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Cannot clone reparse point '{path}'.");
        }
    }
}
