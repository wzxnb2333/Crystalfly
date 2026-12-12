using System.Security.Cryptography;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Instances;

public enum GameDirectoryMigrationStage
{
    CheckingSource, CopyingGame, VerifyingGame, MigratingState, Publishing, CleaningUp
}

public sealed class GameDirectoryMigrationService
{
    private readonly Func<string, string, bool> isSameVolume;
    private readonly Func<string>? operationIdFactory;
    private readonly Action<string, string> moveDirectory;
    private readonly Action<string> deleteDirectory;

    public GameDirectoryMigrationService()
        : this(
            (source, destination) => string.Equals(
                Path.GetPathRoot(source),
                Path.GetPathRoot(destination),
                StringComparison.OrdinalIgnoreCase),
            null,
            Directory.Move,
            path => Directory.Delete(path, recursive: true))
    {
    }

    internal GameDirectoryMigrationService(
        Func<string, string, bool> isSameVolume,
        Func<string>? operationIdFactory,
        Action<string, string> moveDirectory,
        Action<string> deleteDirectory)
    {
        ArgumentNullException.ThrowIfNull(isSameVolume);
        ArgumentNullException.ThrowIfNull(moveDirectory);
        ArgumentNullException.ThrowIfNull(deleteDirectory);
        this.isSameVolume = isSameVolume;
        this.operationIdFactory = operationIdFactory;
        this.moveDirectory = moveDirectory;
        this.deleteDirectory = deleteDirectory;
    }

    public async Task<GameDirectoryMigrationResult> MigrateAsync(
        string sourceRoot,
        string destinationRoot,
        CancellationToken cancellationToken = default,
        IProgress<GameDirectoryMigrationStage>? progress = null)
    {
        progress?.Report(GameDirectoryMigrationStage.CheckingSource);
        var source = Normalize(sourceRoot, nameof(sourceRoot));
        var destination = Normalize(destinationRoot, nameof(destinationRoot));
        var sourceLibrary = Path.GetDirectoryName(source) ?? throw new ArgumentException("Source must have a parent directory.", nameof(source));
        var library = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Destination must have a parent directory.", nameof(destination));
        var sameLibrary = PathEquals(sourceLibrary, library);
        var key = operationIdFactory?.Invoke() ?? Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(destination.ToUpperInvariant())));
        if (sameLibrary && !Directory.Exists(source) && Directory.Exists(destination))
            return await FinishInterruptedRenameAsync(source, destination, key, cancellationToken);
        ValidatePaths(source, destination);
        cancellationToken.ThrowIfCancellationRequested();
        var record = await InstanceSidecar.LoadStoredAsync(source, cancellationToken);
        var id = record?.Id ?? await InstanceSidecar.ReadMarkerInstanceIdAsync(source, cancellationToken);
        var game = GameDefinition.Detect(source) ?? throw new InvalidDataException("Unknown game installation.");
        if (record is not null && (record.GameId != game.Id
            || await InstanceImportService.HasDifferentOwnerAsync(record, source, cancellationToken)))
            throw new InvalidDataException("The instance metadata belongs to a different game or installation.");
        var paths = new CrystalflyPaths(library, false);
        if (id is not null && await LocalLowIsolationService.HasPendingSaveOperationAsync(
            paths.GetVersionDataRoot(sourceLibrary, game.Id), id, cancellationToken))
            throw new InvalidOperationException("An unfinished save operation needs to be resolved in the original library before migration.");

        var oldStore = new SharedGameContentStore(sourceLibrary);
        var copyGame = !isSameVolume(source, destination) || (!sameLibrary &&
            (record?.UsesSharedContent == true || oldStore.HasManagedLinks(source, cancellationToken)));
        var targetRecord = record is null ? null : record with
        {
            RootPath = destination,
            UsesSharedContent = !copyGame && record.UsesSharedContent,
            SpeedrunLiveSplitPath = RelocateBoundFile(record.SpeedrunLiveSplitPath, source, destination)
        };
        var states = new List<StateDirectory>();
        if (id is not null && !sameLibrary)
        {
            AddState("instance-state", Path.Combine(sourceLibrary, ".crystalfly"), Path.Combine(library, ".crystalfly"));
            if (game.Id == GameId.Silksong)
            {
                AddState("game-state", paths.GetVersionDataRoot(sourceLibrary, game.Id), paths.GetVersionDataRoot(library, game.Id));
            }
        }

        var staging = Path.Combine(library, ".crystalfly", "staging");
        InstanceDirectory.RejectReparseAncestors(staging);
        Directory.CreateDirectory(staging);
        var operation = InstanceDirectory.ResolveUnderRoot(staging, $"migration-{key}");
        var lockPath = operation + ".lock";
        InstanceDirectory.RejectReparseAncestors(operation);
        InstanceDirectory.RejectReparseAncestors(lockPath);
        using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var checkpointPath = Path.Combine(operation, "migration.json");
        var retry = File.Exists(checkpointPath) || File.Exists(checkpointPath + ".bak");
        if (!retry && Directory.Exists(operation) && Directory.EnumerateFileSystemEntries(operation)
            .Except(Directory.EnumerateFiles(operation, ".migration.json.*.tmp"), StringComparer.OrdinalIgnoreCase).Any())
            throw new IOException($"Unrecognized migration staging at '{operation}'.");
        var checkpoint = new MigrationCheckpoint(source, destination, id, new());
        if (retry)
        {
            InstanceDirectory.RejectReparseAncestors(checkpointPath);
            InstanceDirectory.RejectReparseAncestors(checkpointPath + ".bak");
            checkpoint = await AtomicJsonStore.ReadAsync<MigrationCheckpoint>(checkpointPath, cancellationToken);
            if (!PathEquals(checkpoint.Source, source) || !PathEquals(checkpoint.Destination, destination)
                || checkpoint.InstanceId != id || checkpoint.StateHashes is null)
                throw new IOException($"A different migration is pending in '{operation}'.");
        }
        foreach (var state in states)
        {
            if (File.Exists(state.Destination) || Directory.Exists(state.Destination) && !checkpoint.StateHashes.ContainsKey(state.Name))
                throw new IOException($"Destination instance state '{state.Destination}' already exists.");
        }
        if (!retry) await AtomicJsonStore.WriteAsync(checkpointPath, checkpoint, cancellationToken);
        var work = Path.Combine(operation, "work");
        var stagedGame = Path.Combine(work, "game");
        var copiedSources = new List<CopiedDirectory>();
        var published = new List<StateDirectory>();
        var reusableStates = new HashSet<string>(StringComparer.Ordinal);
        var gamePublished = false;
        var committed = false;
        try
        {
            LocalLowDirectory.DeleteIfExists(work);
            if (copyGame)
            {
                var hash = await CopyAndVerifyAsync(source, stagedGame, cancellationToken, progress);
                copiedSources.Add(new("game", source, destination, hash, hash));
            }
            else
            {
                // A directory rename would otherwise carry mod junctions into managed storage.
                _ = LocalLowDirectory.EnumerateRelativeFiles(source);
            }
            if (states.Count > 0) progress?.Report(GameDirectoryMigrationStage.MigratingState);
            foreach (var state in states)
            {
                var staged = Path.Combine(work, state.Name);
                var hash = await CopyAndVerifyAsync(state.Source, staged, cancellationToken);
                if (state.Name == "instance-state")
                    await WriteStagedMetadataAsync(Path.Combine(staged, "instance.json"), targetRecord!, cancellationToken);
                await RelocateStateMetadataAsync(staged, state.Source, state.Destination, game.Id, cancellationToken);
                var preparedHash = await LocalLowDirectory.HashAsync(staged, true, cancellationToken);
                copiedSources.Add(new(state.Name, state.Source, state.Destination, hash, preparedHash));
                if (Directory.Exists(state.Destination))
                {
                    // A prior process may have stopped after moving this state but before publishing the game.
                    if (checkpoint.StateHashes.GetValueOrDefault(state.Name) != preparedHash ||
                        await LocalLowDirectory.HashAsync(state.Destination, true, cancellationToken) != preparedHash)
                        throw new IOException($"Migration state at '{state.Destination}' has changed. It was kept intact.");
                    reusableStates.Add(state.Name);
                }
                checkpoint.StateHashes[state.Name] = preparedHash;
            }
            progress?.Report(GameDirectoryMigrationStage.Publishing);
            if (sameLibrary && !copyGame) checkpoint = checkpoint with { PendingRename = record };
            await AtomicJsonStore.WriteAsync(checkpointPath, checkpoint, cancellationToken);
            foreach (var state in states)
            {
                if (Directory.Exists(state.Destination))
                {
                    if (!reusableStates.Contains(state.Name) ||
                        await LocalLowDirectory.HashAsync(state.Destination, true, cancellationToken) != checkpoint.StateHashes[state.Name])
                        throw new IOException($"Destination instance state '{state.Destination}' already exists.");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(state.Destination)!);
                moveDirectory(Path.Combine(work, state.Name), state.Destination);
                published.Add(state);
            }
            foreach (var state in copiedSources.Where(copy => copy.Name != "game"))
            {
                if (await LocalLowDirectory.HashAsync(state.Source, true, cancellationToken) != state.OriginalHash)
                    throw new IOException($"Instance data changed before the game was moved: '{state.Source}'.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            moveDirectory(copyGame ? stagedGame : source, destination);
            gamePublished = true;
            InstanceDirectory.PrepareRegistration(destination);
            if (sameLibrary && targetRecord is not null) await InstanceSidecar.SaveAsync(targetRecord, CancellationToken.None);
            committed = true;
        }
        catch
        {
            // If game rollback fails, its state must remain with the published directory.
            if (gamePublished)
            {
                if (copyGame) moveDirectory(destination, stagedGame);
                else moveDirectory(destination, source);
            }
            foreach (var state in published.AsEnumerable().Reverse())
            {
                if (await LocalLowDirectory.HashAsync(state.Destination, true, CancellationToken.None) == checkpoint.StateHashes[state.Name])
                    moveDirectory(state.Destination, Path.Combine(work, state.Name));
            }
            throw;
        }
        finally
        {
            if (!committed && !states.Any(state => Directory.Exists(state.Destination))) TryDeleteStaging(operation);
        }

        progress?.Report(GameDirectoryMigrationStage.CleaningUp);
        var cleanupError = await CleanupVerifiedSourcesAsync(copiedSources, sourceLibrary, key);
        TryDeleteStaging(operation);
        if (!sameLibrary && copyGame && cleanupError is null)
        {
            // Only collect after verifying both sides and removing the old links. A busy
            // pool must not invalidate an already committed migration.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await oldStore.CollectUnusedAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new GameDirectoryMigrationResult(source, destination, cleanupError is null, cleanupError);

        void AddState(string name, string sourceData, string targetData)
        {
            var from = InstanceDirectory.ResolveUnderRoot(Path.Combine(sourceData, "instances"), id!);
            var to = InstanceDirectory.ResolveUnderRoot(Path.Combine(targetData, "instances"), id!);
            InstanceDirectory.RejectReparseAncestors(from);
            InstanceDirectory.RejectReparseAncestors(to);
            if (!Directory.Exists(from))
            {
                if (File.Exists(from) || Directory.Exists(to) || File.Exists(to))
                    throw new IOException($"Conflicting instance state at '{from}' or '{to}'.");
                return;
            }
            if (record is null) throw new InvalidDataException($"Instance state exists without readable metadata: '{from}'.");
            states.Add(new(name, from, to));
        }
    }

    private static async Task<GameDirectoryMigrationResult> FinishInterruptedRenameAsync(
        string source, string destination, string key, CancellationToken token)
    {
        // A process can stop after Directory.Move but before the shared sidecar is updated.
        // Validate the existing game and absent old path; never move or delete either on retry.
        ValidatePaths(destination, source);
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, ".crystalfly", "staging");
        var operation = InstanceDirectory.ResolveUnderRoot(staging, $"migration-{key}");
        var path = Path.Combine(operation, "migration.json");
        InstanceDirectory.RejectReparseAncestors(path);
        InstanceDirectory.RejectReparseAncestors(path + ".bak");
        InstanceDirectory.RejectReparseAncestors(operation + ".lock");
        if (!File.Exists(path)) throw new DirectoryNotFoundException($"Source game directory '{source}' was not found.");
        using var lease = new FileStream(operation + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var checkpoint = await AtomicJsonStore.ReadAsync<MigrationCheckpoint>(path, token);
        if (checkpoint.PendingRename is not { } original || checkpoint.InstanceId != original.Id
            || !PathEquals(checkpoint.Source, source) || !PathEquals(checkpoint.Destination, destination)
            || !PathEquals(original.RootPath, source) || GameDefinition.Detect(destination)?.Id != original.GameId)
            throw new IOException($"No matching interrupted rename at '{destination}'.");
        var expected = original with
        {
            RootPath = destination,
            SpeedrunLiveSplitPath = RelocateBoundFile(original.SpeedrunLiveSplitPath, source, destination)
        };
        var current = await InstanceSidecar.LoadStoredAsync(destination, token);
        if ((current != original && current != expected) || Directory.Exists(source) || File.Exists(source))
            throw new IOException("The renamed instance has changed. It was kept intact.");
        if (current == original)
            await AtomicJsonStore.WriteAsync(InstanceSidecar.GetMetadataPath(destination, original.Id), expected, token);
        try
        {
            File.Delete(path + ".bak");
            File.Delete(path);
            Directory.Delete(operation, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new GameDirectoryMigrationResult(source, destination, true, null);
    }

    private async Task<string?> CleanupVerifiedSourcesAsync(List<CopiedDirectory> sources, string sourceLibrary, string key)
    {
        if (sources.Count == 0) return null;
        var metadata = Path.Combine(sourceLibrary, ".crystalfly");
        var staging = Path.Combine(metadata, "staging");
        var holding = Path.Combine(staging, $"migration-cleanup-{key}");
        var existingMetadata = Directory.Exists(metadata);
        var existingStaging = Directory.Exists(staging);
        var claimed = new List<(CopiedDirectory Copy, string Held)>();
        var receipt = Path.Combine(holding, "originals.json");
        var owned = false;
        try
        {
            InstanceDirectory.RejectReparseAncestors(holding);
            if (Directory.Exists(holding) || File.Exists(holding)) throw new IOException($"Check the previous migration backup at '{holding}'.");
            Directory.CreateDirectory(holding);
            owned = true;
            await AtomicJsonStore.WriteAsync(receipt, sources, CancellationToken.None);
            foreach (var copy in sources)
            {
                InstanceDirectory.RejectReparseAncestors(copy.Source);
                var held = Path.Combine(holding, copy.Name);
                moveDirectory(copy.Source, held);
                claimed.Add((copy, held));
            }
            foreach (var item in claimed)
            {
                if (await LocalLowDirectory.HashAsync(item.Held, true, CancellationToken.None) != item.Copy.OriginalHash
                    || await LocalLowDirectory.HashAsync(item.Copy.Destination, true, CancellationToken.None) != item.Copy.PublishedHash)
                    throw new IOException($"Files changed during migration: '{item.Copy.Source}'.");
            }
            foreach (var item in claimed) deleteDirectory(item.Held);
            return claimed.Any(item => Directory.Exists(item.Copy.Source) || File.Exists(item.Copy.Source))
                ? "New files appeared at the original location and were preserved." : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var retained = false;
            foreach (var item in claimed.AsEnumerable().Reverse())
            {
                if (!Directory.Exists(item.Held)) continue;
                try { moveDirectory(item.Held, item.Copy.Source); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                { retained = true; }
            }
            return retained ? $"{error.Message} Retained source files: '{holding}'." : error.Message;
        }
        finally
        {
            if (owned)
            {
                // An occupied holding directory may contain newer user data. Never remove it recursively.
                try
                {
                    if (!claimed.Any(item => Directory.Exists(item.Held))) File.Delete(receipt);
                    Directory.Delete(holding, recursive: false);
                    if (!existingStaging) Directory.Delete(staging, recursive: false);
                    if (!existingMetadata) Directory.Delete(metadata, recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static string? RelocateBoundFile(string? path, string source, string destination) =>
        path is not null && Path.IsPathFullyQualified(path) && IsSameOrDescendant(Path.GetFullPath(path), source)
            ? Path.Combine(destination, Path.GetRelativePath(source, path)) : path;

    private sealed record StateDirectory(string Name, string Source, string Destination);
    private sealed record CopiedDirectory(string Name, string Source, string Destination, string OriginalHash, string PublishedHash);
    private sealed record MigrationCheckpoint(string Source, string Destination, string? InstanceId, Dictionary<string, string> StateHashes,
        InstanceRecord? PendingRename = null);

    private static async Task RelocateStateMetadataAsync(
        string staging, string sourceState, string destinationState,
        GameId gameId, CancellationToken cancellationToken)
    {
        var loaderPath = Path.Combine(staging, "loader.json");
        if (File.Exists(loaderPath) || File.Exists(loaderPath + ".bak"))
        {
            var receipt = await AtomicJsonStore.ReadAsync<InstalledPackageReceipt>(loaderPath, cancellationToken);
            if (receipt.SchemaVersion != InstalledPackageReceipt.CurrentSchemaVersion)
            {
                throw new InvalidDataException("Unsupported loader receipt schema version.");
            }
            if (!string.IsNullOrEmpty(receipt.BackupRoot))
            {
                var backupRoot = Normalize(receipt.BackupRoot, nameof(receipt.BackupRoot));
                var expectedRoot = Path.Combine(sourceState, "loader-backups");
                if (!Path.IsPathFullyQualified(receipt.BackupRoot)
                    || !backupRoot.StartsWith(expectedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Loader backup path escapes the source instance state.");
                }
                receipt = receipt with
                {
                    BackupRoot = Path.Combine(destinationState, Path.GetRelativePath(sourceState, backupRoot))
                };
            }
            else if (receipt.IsVerified)
            {
                throw new InvalidDataException("Verified loader receipt has no backup root.");
            }
            await WriteStagedMetadataAsync(loaderPath, receipt, cancellationToken);
        }

        var snapshotsRoot = Path.Combine(staging, "snapshots");
        if (!Directory.Exists(snapshotsRoot))
        {
            return;
        }
        foreach (var directory in Directory.EnumerateDirectories(snapshotsRoot)
                     .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadataPath = Path.Combine(directory, "snapshot.json");
            var snapshot = await AtomicJsonStore.ReadAsync<NamedSnapshot>(metadataPath, cancellationToken);
            var snapshotId = Path.GetFileName(directory);
            if (snapshot.SchemaVersion != NamedSnapshot.CurrentSchemaVersion
                || snapshot.GameId != gameId
                || !string.Equals(snapshot.Id, snapshotId, StringComparison.Ordinal)
                || !PathEquals(snapshot.SourcePath, Path.Combine(sourceState, "local-low"))
                || !PathEquals(snapshot.SnapshotPath, Path.Combine(sourceState, "snapshots", snapshotId, "data")))
            {
                throw new InvalidDataException("Named snapshot metadata does not belong to the source instance.");
            }
            await WriteStagedMetadataAsync(metadataPath, snapshot with
            {
                SourcePath = Path.Combine(destinationState, "local-low"),
                SnapshotPath = Path.Combine(destinationState, "snapshots", snapshotId, "data")
            }, cancellationToken);
        }
    }

    private static bool PathEquals(string path, string expected) =>
        Path.IsPathFullyQualified(path)
        && string.Equals(Normalize(path, nameof(path)), expected, StringComparison.OrdinalIgnoreCase);

    private static async Task WriteStagedMetadataAsync<T>(
        string path, T value, CancellationToken cancellationToken)
    {
        // Only the private staging copy is modified. Keep recovery metadata consistent
        // with the copied data, rather than retaining backups that reference the old root.
        var json = CrystalflyJson.Serialize(value);
        await File.WriteAllTextAsync(path, json, cancellationToken);
        if (File.Exists(path + ".bak"))
        {
            await File.WriteAllTextAsync(path + ".bak", json, cancellationToken);
        }
    }

    private static void ValidatePaths(string source, string destination)
    {
        if (Path.GetDirectoryName(source) is null)
            throw new ArgumentException("Choose the game installation directory inside the drive.", nameof(source));
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"Source game directory '{source}' was not found.");
        }
        InstanceDirectory.RejectReparseAncestors(source);

        var destinationParent = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Destination must have a parent directory.", nameof(destination));
        if (!Directory.Exists(destinationParent))
        {
            throw new DirectoryNotFoundException($"Destination parent '{destinationParent}' was not found.");
        }
        InstanceDirectory.RejectReparseAncestors(destinationParent);
        _ = InstanceDirectory.ResolveUnderRoot(destinationParent, Path.GetFileName(destination));
        if (SharedGameContentStore.IsSteamDirectory(destinationParent))
            throw new InvalidOperationException("Choose a destination outside Steam's library.");
        if (destinationParent.Split(Path.DirectorySeparatorChar).Contains(".crystalfly", StringComparer.OrdinalIgnoreCase)
            || InstanceDirectory.IsNestedInVersionRoot(destinationParent))
            throw new ArgumentException("Choose a version library outside managed instance data.", nameof(destination));

        if (IsSameOrDescendant(source, destination) || IsSameOrDescendant(destination, source))
        {
            throw new ArgumentException("Source and destination game directories cannot be equal or nested.", nameof(destination));
        }
        for (var parent = destinationParent; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (GameDefinition.All.Any(game => File.Exists(Path.Combine(parent, game.ExecutableName))
                && Directory.Exists(Path.Combine(parent, game.DataDirectoryName))))
                throw new ArgumentException("Choose a version library outside existing games.", nameof(destination));
        }
        if (Directory.Exists(destination) || File.Exists(destination))
        {
            throw new IOException($"Destination '{destination}' already exists.");
        }

        var integrity = GameDirectoryIntegrityChecker.Inspect(source);
        if (!integrity.IsValid)
        {
            throw new InvalidDataException("Source is not a complete game directory or has a pending download.");
        }
    }

    private static async Task<string> CopyAndVerifyAsync(string source, string destination, CancellationToken token,
        IProgress<GameDirectoryMigrationStage>? gameProgress = null)
    {
        var hash = await LocalLowDirectory.HashAsync(source, includeLogs: true, token);
        gameProgress?.Report(GameDirectoryMigrationStage.CopyingGame);
        await LocalLowDirectory.CopyAsync(source, destination, includeLogs: true, token);
        gameProgress?.Report(GameDirectoryMigrationStage.VerifyingGame);
        if (await LocalLowDirectory.HashAsync(destination, includeLogs: true, token) != hash)
            throw new InvalidDataException("Migrated directory failed file-list or SHA-256 verification.");
        return hash;
    }

    private static string Normalize(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool IsSameOrDescendant(string path, string parent)
    {
        if (string.Equals(path, parent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteStaging(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                InstanceDirectory.RejectReparseAncestors(path);
                LocalLowDirectory.DeleteIfExists(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

}
