using System.Security.Cryptography;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Transactions;

public static class FileTransaction
{
    private const string JournalFileName = "journal.json";

    public static Task<TransactionJournal> ApplyDirectoryAsync(
        string stagingRoot,
        string targetRoot,
        string journalRoot,
        string operation,
        CancellationToken cancellationToken = default) =>
        ReplaceDirectoryAsync(
            stagingRoot, targetRoot, journalRoot, operation, [], cancellationToken);

    public static Task<TransactionJournal> ReplaceDirectoryAsync(
        string stagingRoot,
        string targetRoot,
        string journalRoot,
        string operation,
        IEnumerable<string> removeRelativePaths,
        CancellationToken cancellationToken = default) =>
        ReplaceDirectoryCoreAsync(stagingRoot, targetRoot, journalRoot, operation, removeRelativePaths, null, cancellationToken);

    internal static Task<TransactionJournal> ApplySaveEditAsync(
        string stagingRoot, string targetRoot, string journalRoot, string slot, string expectedSha256, CancellationToken token) =>
        ReplaceDirectoryCoreAsync(stagingRoot, targetRoot, journalRoot, "edit-save", [],
            ExpectedSlot(slot, expectedSha256), token);

    internal static Task<TransactionJournal> ApplySaveImportAsync(
        string stagingRoot, string targetRoot, string journalRoot, string slot,
        string? originalSha256, string importedSha256, CancellationToken token) =>
        ReplaceDirectoryCoreAsync(stagingRoot, targetRoot, journalRoot, "import-save", [],
            ExpectedSlot(slot, originalSha256, importedSha256), token);

    private static Dictionary<string, ExpectedFile> ExpectedSlot(string slot, string? original, string? imported = null) =>
        new(StringComparer.OrdinalIgnoreCase) { [NormalizeRelativePath(slot)] = new(original, imported) };

    internal static Task<TransactionJournal> ApplyConfigurationAsync(
        string stagingRoot, string targetRoot, string journalRoot,
        IReadOnlyDictionary<string, string?> originals, CancellationToken token) =>
        ReplaceDirectoryCoreAsync(stagingRoot, targetRoot, journalRoot, "game-configuration", [],
            originals.ToDictionary(pair => NormalizeRelativePath(pair.Key),
                pair => new ExpectedFile(pair.Value, IsConfiguration: true), StringComparer.OrdinalIgnoreCase), token);

    // A null original hash means that the checked destination must still be absent.
    private sealed record ExpectedFile(string? OriginalSha256, string? ImportedSha256 = null, bool IsConfiguration = false)
    {
        public IOException Changed() => IsConfiguration ? new GameConfigurationChangedException() : new SaveChangedException();
    }

    private static async Task<TransactionJournal> ReplaceDirectoryCoreAsync(
        string stagingRoot, string targetRoot, string journalRoot, string operation, IEnumerable<string> removeRelativePaths,
        IReadOnlyDictionary<string, ExpectedFile>? expectedFiles, CancellationToken cancellationToken)
    {
        var staging = ExistingDirectory(stagingRoot, nameof(stagingRoot));
        var target = Path.GetFullPath(targetRoot);
        var journals = Path.GetFullPath(journalRoot);
        EnsureSeparateRoots(staging, target);
        RejectExistingReparsePointAncestors(target, nameof(targetRoot));
        RejectExistingReparsePointAncestors(journals, nameof(journalRoot));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(journals);

        var files = EnumerateFilesSafely(staging)
            .Select(path => new StagedFile(path, NormalizeRelativePath(Path.GetRelativePath(staging, path))))
            .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var directories = EnumerateDirectoriesSafely(staging)
            .Where(path => !PathEquals(path, staging))
            .Select(path => NormalizeRelativePath(Path.GetRelativePath(staging, path)))
            .OrderBy(path => path.Length)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var stagedPaths = files.Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (expectedFiles is not null)
        {
            if (expectedFiles.Keys.Any(path => !stagedPaths.Contains(path))
                || operation == "game-configuration" && files.Length != expectedFiles.Count)
                throw new InvalidDataException("Staged files do not match the expected transaction.");
            foreach (var (path, expected) in expectedFiles)
                if (Directory.Exists(ResolveUnderRoot(target, path))) throw expected.Changed();
        }
        var removals = removeRelativePaths
            .Select(NormalizeRelativePath)
            .Where(path => !stagedPaths.Contains(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var removalSet = removals.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ValidateDestinations(target, files, removalSet);
        ValidateDirectoryDestinations(target, directories, removalSet);
        ValidateRemovals(target, removals, removalSet);
        removals = removals
            .OrderBy(path => Directory.Exists(ResolveUnderRoot(target, path)))
            .ThenByDescending(path => Directory.Exists(ResolveUnderRoot(target, path))
                ? path.Count(character => character == '/')
                : -1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var id = Guid.NewGuid().ToString("N");
        var restorePoint = Path.Combine(journals, id);
        var journalPath = Path.Combine(restorePoint, JournalFileName);
        Directory.CreateDirectory(restorePoint);
        var journal = new TransactionJournal
        {
            Id = id,
            Operation = operation,
            State = TransactionState.Prepared,
            CreatedAt = DateTimeOffset.UtcNow,
            RootPath = target,
            RestorePointPath = restorePoint
        };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);

        try
        {
            journal = journal with { State = TransactionState.Applying };
            await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
            foreach (var relativePath in removals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                journal = await DeletePathAsync(relativePath, target, journal, journalPath, cancellationToken);
            }
            journal = await RemoveBlockingDirectoriesAsync(
                files,
                target,
                journal,
                journalPath,
                cancellationToken);
            journal = await ApplyDirectoriesAsync(
                directories,
                target,
                journal,
                journalPath,
                cancellationToken);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var expected = expectedFiles?.GetValueOrDefault(file.RelativePath);
                journal = await ApplyFileAsync(file, target, journal, journalPath, expected, cancellationToken);
            }

            journal = journal with { State = TransactionState.Committed };
            await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
        }
        catch (Exception failure)
        {
            try
            {
                journal = await RollBackLatestAsync(journalPath, CancellationToken.None);
                if (journal.State == TransactionState.RolledBack)
                {
                    TryDeleteRestorePoint(restorePoint);
                }
            }
            catch (Exception rollbackFailure)
            {
                failure.Data["FileTransactionRollbackFailure"] = rollbackFailure;
            }
            throw;
        }
        TryDeleteRestorePoint(restorePoint);
        return journal;
    }

    public static async Task<IReadOnlyList<TransactionJournal>> RecoverPendingAsync(
        string journalRoot,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(journalRoot);
        RejectExistingReparsePointAncestors(root, nameof(journalRoot));
        if (!Directory.Exists(root))
        {
            return [];
        }

        var results = new List<TransactionJournal>();
        foreach (var restorePoint in Directory.EnumerateDirectories(root).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var journalPath = Path.Combine(restorePoint, JournalFileName);
            RejectExistingReparsePointAncestors(journalPath, "transaction journal");
            RejectExistingReparsePointAncestors(journalPath + ".bak", "transaction journal backup");
            if (!File.Exists(journalPath) && !File.Exists(journalPath + ".bak"))
            {
                continue;
            }
            var journal = await AtomicJsonStore.ReadAsync<TransactionJournal>(journalPath, cancellationToken);
            try
            {
                ValidateJournal(journal, journalPath);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                or UnauthorizedAccessException)
            {
                journal = journal with { State = TransactionState.NeedsAttention, Error = exception.Message };
                await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
                results.Add(journal);
                continue;
            }
            switch (journal.State)
            {
                case TransactionState.Prepared:
                case TransactionState.Applying:
                case TransactionState.RollingBack:
                    journal = await RollBackAsync(journal, journalPath, CancellationToken.None);
                    if (journal.State == TransactionState.RolledBack)
                    {
                        TryDeleteRestorePoint(journal.RestorePointPath);
                    }
                    break;
                case TransactionState.Committed:
                case TransactionState.RolledBack:
                    TryDeleteRestorePoint(journal.RestorePointPath);
                    break;
                case TransactionState.NeedsAttention:
                    break;
                default:
                    throw new InvalidDataException($"Unknown transaction state: {journal.State}.");
            }
            results.Add(journal);
        }
        return results;
    }

    internal static async Task<TransactionJournal> RollBackLatestAsync(
        string journalPath,
        CancellationToken cancellationToken = default)
    {
        RejectExistingReparsePointAncestors(journalPath, "transaction journal");
        RejectExistingReparsePointAncestors(journalPath + ".bak", "transaction journal backup");
        var persistedJournal = await AtomicJsonStore.ReadAsync<TransactionJournal>(
            journalPath,
            cancellationToken);
        return await RollBackAsync(persistedJournal, journalPath, cancellationToken);
    }

    private static async Task<TransactionJournal> ApplyFileAsync(
        StagedFile file,
        string targetRoot,
        TransactionJournal journal,
        string journalPath,
        ExpectedFile? expected,
        CancellationToken cancellationToken)
    {
        var targetPath = ResolveUnderRoot(targetRoot, file.RelativePath);
        var appliedHash = await HashFileAsync(file.SourcePath, cancellationToken);
        if (expected?.ImportedSha256 is { } imported && !StringComparer.OrdinalIgnoreCase.Equals(appliedHash, imported))
            throw new InvalidDataException("The staged save differs from the verified import.");
        var expectedHash = expected?.OriginalSha256;
        var beforeWrite = journal;
        if (expected is { OriginalSha256: null } && File.Exists(targetPath))
            throw expected.Changed();
        var createdPaths = journal.CreatedPaths.ToList();
        var createdDirectories = journal.CreatedDirectories.ToList();
        var backupPaths = new Dictionary<string, string>(journal.BackupPaths, StringComparer.OrdinalIgnoreCase);
        var changes = journal.Changes.ToList();

        var parent = Path.GetDirectoryName(targetPath)!;
        foreach (var directory in GetMissingDirectories(targetRoot, parent))
        {
            createdPaths.Add(directory);
            createdDirectories.Add(directory);
        }

        string? backupRelativePath = null;
        string? originalHash = null;
        if (expectedHash is not null || (expected is null && File.Exists(targetPath)))
        {
            originalHash = expectedHash ?? await HashFileAsync(targetPath, cancellationToken);
            backupRelativePath = NormalizeRelativePath(Path.Combine("backup", file.RelativePath));
            var backupPath = ResolveUnderRoot(journal.RestorePointPath, backupRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            if (expectedHash is null)
            {
                File.Copy(targetPath, backupPath, overwrite: false);
                if (!StringComparer.OrdinalIgnoreCase.Equals(originalHash, await HashFileAsync(backupPath, cancellationToken)))
                    throw new IOException($"Backup verification failed for '{file.RelativePath}'.");
            }
            backupPaths[targetPath] = backupPath;
        }
        else
        {
            createdPaths.Add(targetPath);
        }

        changes.Add(new TransactionFileChange
        {
            RelativePath = file.RelativePath,
            BackupRelativePath = backupRelativePath,
            MovedOriginal = expectedHash is not null,
            OriginalSha256 = originalHash,
            AppliedSha256 = appliedHash
        });
        journal = journal with
        {
            CreatedPaths = createdPaths,
            CreatedDirectories = createdDirectories,
            BackupPaths = backupPaths,
            Changes = changes
        };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);

        foreach (var directory in createdDirectories.Where(directory => !Directory.Exists(directory)))
        {
            Directory.CreateDirectory(directory);
        }
        if (expected is not null)
        {
            var staged = file.SourcePath;
            // Configuration staging can be on the OS temp drive. Complete any cross-volume
            // transfer before displacing an original, leaving only a same-volume rename.
            if (expected.IsConfiguration)
            {
                staged = Path.Combine(journal.RestorePointPath, "pending");
                File.Move(file.SourcePath, staged);
            }
            if (expectedHash is not null)
            {
                // Verify the actual displaced file, including edits made after the initial check.
                var backup = backupPaths[targetPath];
                try { File.Move(targetPath, backup); }
                catch (FileNotFoundException) { throw expected.Changed(); }
            }
            using var original = expectedHash is null ? null : File.OpenRead(backupPaths[targetPath]);
            if (original is not null && !StringComparer.OrdinalIgnoreCase.Equals(
                Convert.ToHexString(await SHA256.HashDataAsync(original, cancellationToken)), expectedHash))
                throw expected.Changed();
            try { File.Move(staged, targetPath, overwrite: false); }
            catch (IOException) when (File.Exists(targetPath))
            {
                // A newly arrived file was never ours, even if its bytes match the staged file.
                if (expectedHash is null)
                    await AtomicJsonStore.WriteAsync(journalPath, beforeWrite, CancellationToken.None);
                throw expected.Changed();
            }
        }
        else
        {
            if (originalHash is not null) File.Delete(targetPath);
            File.Copy(file.SourcePath, targetPath, overwrite: false);
        }
        if (!StringComparer.OrdinalIgnoreCase.Equals(appliedHash, await HashFileAsync(targetPath, cancellationToken)))
        {
            throw new IOException($"Write verification failed for '{file.RelativePath}'.");
        }
        return journal;
    }

    private static async Task<TransactionJournal> ApplyDirectoriesAsync(
        IReadOnlyList<string> relativePaths,
        string targetRoot,
        TransactionJournal journal,
        string journalPath,
        CancellationToken cancellationToken)
    {
        var createdDirectories = relativePaths
            .Select(path => ResolveUnderRoot(targetRoot, path))
            .SelectMany(path => GetMissingDirectories(targetRoot, path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (createdDirectories.Length == 0)
        {
            return journal;
        }

        journal = journal with
        {
            CreatedPaths = journal.CreatedPaths
                .Concat(createdDirectories)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CreatedDirectories = journal.CreatedDirectories
                .Concat(createdDirectories)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
        foreach (var directory in createdDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
        }
        return journal;
    }

    private static async Task<TransactionJournal> DeletePathAsync(
        string relativePath,
        string targetRoot,
        TransactionJournal journal,
        string journalPath,
        CancellationToken cancellationToken)
    {
        var targetPath = ResolveUnderRoot(targetRoot, relativePath);
        if (Directory.Exists(targetPath))
        {
            if (Directory.EnumerateFileSystemEntries(targetPath).Any())
            {
                throw new IOException($"Declared removal directory is not empty: '{relativePath}'.");
            }
            journal = journal with
            {
                RemovedDirectories = journal.RemovedDirectories
                    .Append(targetPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            };
            await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
            Directory.Delete(targetPath);
            if (Directory.Exists(targetPath))
            {
                throw new IOException($"Delete verification failed for directory '{relativePath}'.");
            }
            return journal;
        }

        var originalHash = await HashFileAsync(targetPath, cancellationToken);
        var backupRelativePath = NormalizeRelativePath(Path.Combine("backup", relativePath));
        var backupPath = ResolveUnderRoot(journal.RestorePointPath, backupRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        File.Copy(targetPath, backupPath, overwrite: false);
        if (!StringComparer.OrdinalIgnoreCase.Equals(originalHash, await HashFileAsync(backupPath, cancellationToken)))
        {
            throw new IOException($"Backup verification failed for '{relativePath}'.");
        }

        var backupPaths = new Dictionary<string, string>(journal.BackupPaths, StringComparer.OrdinalIgnoreCase)
        {
            [targetPath] = backupPath
        };
        var changes = journal.Changes.Append(new TransactionFileChange
        {
            RelativePath = relativePath,
            IsDeletion = true,
            BackupRelativePath = backupRelativePath,
            OriginalSha256 = originalHash,
            AppliedSha256 = originalHash
        }).ToArray();
        journal = journal with { BackupPaths = backupPaths, Changes = changes };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);

        File.Delete(targetPath);
        if (File.Exists(targetPath))
        {
            throw new IOException($"Delete verification failed for '{relativePath}'.");
        }
        return journal;
    }

    private static async Task<TransactionJournal> RemoveBlockingDirectoriesAsync(
        IReadOnlyList<StagedFile> files,
        string targetRoot,
        TransactionJournal journal,
        string journalPath,
        CancellationToken cancellationToken)
    {
        var directories = files
            .Select(file => ResolveUnderRoot(targetRoot, file.RelativePath))
            .Where(Directory.Exists)
            .SelectMany(EnumerateDirectoriesSafely)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(path => path.Length)
            .ToArray();
        if (directories.Length == 0)
        {
            return journal;
        }
        if (directories.Any(directory => Directory.EnumerateFiles(directory).Any()))
        {
            throw new IOException("A directory blocking a file target is not empty after declared removals.");
        }

        journal = journal with
        {
            RemovedDirectories = journal.RemovedDirectories
                .Concat(directories)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(directory))
            {
                continue;
            }
            if (Directory.EnumerateFileSystemEntries(directory).Any())
            {
                throw new IOException($"Directory changed while removing blocker '{directory}'.");
            }
            Directory.Delete(directory);
        }
        return journal;
    }

    private static async Task<TransactionJournal> RollBackAsync(
        TransactionJournal journal,
        string journalPath,
        CancellationToken cancellationToken)
    {
        journal = journal with { State = TransactionState.RollingBack, Error = null };
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
        try
        {
            ValidateJournal(journal, journalPath);
            foreach (var change in journal.Changes
                .Where(change => change.OriginalSha256 is null)
                .Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetPath = ResolveUnderRoot(journal.RootPath, change.RelativePath);
                if (File.Exists(targetPath))
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(
                        change.AppliedSha256,
                        await HashFileAsync(targetPath, cancellationToken)))
                    {
                        throw new InvalidDataException($"New file changed outside the transaction: '{change.RelativePath}'.");
                    }
                    File.Delete(targetPath);
                }
                else if (Directory.Exists(targetPath))
                {
                    throw new InvalidDataException($"Expected a new file but found a directory: '{change.RelativePath}'.");
                }
            }

            foreach (var directory in journal.CreatedDirectories
                .OrderByDescending(path => path.Length))
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }
                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    throw new InvalidDataException($"Created directory is not empty: '{directory}'.");
                }
                Directory.Delete(directory);
            }

            foreach (var change in journal.Changes
                .Where(change => change.OriginalSha256 is not null)
                .Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetPath = ResolveUnderRoot(journal.RootPath, change.RelativePath);
                if (change.MovedOriginal)
                {
                    var backup = ResolveUnderRoot(journal.RestorePointPath, change.BackupRelativePath!);
                    // No backup means the move never happened, or an earlier recovery already restored it.
                    if (File.Exists(backup))
                    {
                        if (!File.Exists(targetPath)) File.Move(backup, targetPath);
                        else if (StringComparer.OrdinalIgnoreCase.Equals(change.AppliedSha256, await HashFileAsync(targetPath, cancellationToken)))
                            File.Replace(backup, targetPath, null);
                        else throw new IOException($"The file changed during recovery. Its original is preserved at '{backup}'.");
                    }
                    continue;
                }
                if (!File.Exists(targetPath)
                    || !StringComparer.OrdinalIgnoreCase.Equals(
                        change.OriginalSha256,
                        await HashFileAsync(targetPath, cancellationToken)))
                {
                    if (change.BackupRelativePath is null)
                    {
                        throw new InvalidDataException($"Missing backup record for '{change.RelativePath}'.");
                    }
                    var backupPath = ResolveUnderRoot(journal.RestorePointPath, change.BackupRelativePath);
                    if (!File.Exists(backupPath)
                        || !StringComparer.OrdinalIgnoreCase.Equals(
                            change.OriginalSha256,
                            await HashFileAsync(backupPath, cancellationToken)))
                    {
                        throw new InvalidDataException($"Backup is missing or invalid for '{change.RelativePath}'.");
                    }
                    if (Directory.Exists(targetPath))
                    {
                        if (Directory.EnumerateFileSystemEntries(targetPath).Any())
                        {
                            throw new InvalidDataException(
                                $"A non-empty directory blocks restore for '{change.RelativePath}'.");
                        }
                        Directory.Delete(targetPath);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.Copy(backupPath, targetPath, overwrite: true);
                }
                if (!StringComparer.OrdinalIgnoreCase.Equals(
                    change.OriginalSha256,
                    await HashFileAsync(targetPath, cancellationToken)))
                {
                    throw new IOException($"Restore verification failed for '{change.RelativePath}'.");
                }
            }

            foreach (var directory in journal.RemovedDirectories
                .OrderBy(path => path.Length))
            {
                Directory.CreateDirectory(directory);
            }

            journal = journal with { State = TransactionState.RolledBack };
        }
        catch (Exception exception)
        {
            journal = journal with
            {
                State = TransactionState.NeedsAttention,
                Error = exception.Message
            };
        }
        await AtomicJsonStore.WriteAsync(journalPath, journal, cancellationToken);
        return journal;
    }

    private static void ValidateJournal(TransactionJournal journal, string journalPath)
    {
        if (!Path.IsPathFullyQualified(journal.RootPath)
            || !Path.IsPathFullyQualified(journal.RestorePointPath)
            || !PathEquals(journal.RestorePointPath, Path.GetDirectoryName(Path.GetFullPath(journalPath))!))
        {
            throw new InvalidDataException("Transaction journal paths are invalid.");
        }
        RejectExistingReparsePointAncestors(journal.RootPath, "transaction target");
        RejectExistingReparsePointAncestors(journal.RestorePointPath, "transaction restore point");

        foreach (var path in journal.CreatedPaths)
        {
            EnsureUnderRoot(journal.RootPath, path, "created path");
        }
        foreach (var directory in journal.CreatedDirectories)
        {
            EnsureUnderRoot(journal.RootPath, directory, "created directory");
        }
        foreach (var directory in journal.RemovedDirectories)
        {
            EnsureUnderRoot(journal.RootPath, directory, "removed directory");
        }
        foreach (var backup in journal.BackupPaths)
        {
            EnsureUnderRoot(journal.RootPath, backup.Key, "backup target");
            EnsureUnderRoot(journal.RestorePointPath, backup.Value, "backup path");
        }
        foreach (var change in journal.Changes)
        {
            RejectExistingReparsePointAncestors(
                ResolveUnderRoot(journal.RootPath, change.RelativePath), "transaction target");
            if (change.BackupRelativePath is not null)
            {
                RejectExistingReparsePointAncestors(
                    ResolveUnderRoot(journal.RestorePointPath, change.BackupRelativePath), "transaction backup");
            }
        }
    }

    private static void EnsureUnderRoot(string root, string path, string description)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException($"Transaction {description} is not an absolute path: '{path}'.");
        }
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Transaction {description} escapes its root: '{path}'.");
        }
        RejectExistingReparsePointAncestors(fullPath, description);
    }

    private static void ValidateDestinations(
        string targetRoot,
        IReadOnlyList<StagedFile> files,
        IReadOnlySet<string> removals)
    {
        foreach (var file in files)
        {
            var targetPath = ResolveUnderRoot(targetRoot, file.RelativePath);
            if (Directory.Exists(targetPath))
            {
                _ = EnumerateDirectoriesSafely(targetPath);
                var undeclaredFile = Directory
                    .EnumerateFiles(targetPath, "*", SearchOption.AllDirectories)
                    .Select(path => NormalizeRelativePath(Path.GetRelativePath(targetRoot, path)))
                    .FirstOrDefault(path => !removals.Contains(path));
                if (undeclaredFile is not null)
                {
                    throw new IOException(
                        $"Directory target '{file.RelativePath}' contains undeclared file '{undeclaredFile}'.");
                }
            }
            if (File.Exists(targetPath) && IsReparsePoint(targetPath))
            {
                throw new IOException($"A symbolic link exists at file target '{file.RelativePath}'.");
            }
            var parent = Path.GetDirectoryName(targetPath);
            while (parent is not null)
            {
                if (File.Exists(parent))
                {
                    var relativeParent = NormalizeRelativePath(Path.GetRelativePath(targetRoot, parent));
                    if (!removals.Contains(relativeParent))
                    {
                        throw new IOException($"A file blocks target directory '{parent}'.");
                    }
                }
                if (Directory.Exists(parent) && IsReparsePoint(parent))
                {
                    throw new IOException($"A symbolic link blocks target directory '{parent}'.");
                }
                if (PathEquals(parent, targetRoot))
                {
                    break;
                }
                parent = Path.GetDirectoryName(parent);
            }
        }
    }

    private static void ValidateDirectoryDestinations(
        string targetRoot,
        IReadOnlyList<string> directories,
        IReadOnlySet<string> removals)
    {
        foreach (var relativePath in directories)
        {
            var targetPath = ResolveUnderRoot(targetRoot, relativePath);
            if (File.Exists(targetPath) && !removals.Contains(relativePath))
            {
                throw new IOException($"A file blocks target directory '{relativePath}'.");
            }
            for (var parent = targetPath;
                 parent is not null && !PathEquals(parent, targetRoot);
                 parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent))
                {
                    var relativeParent = NormalizeRelativePath(Path.GetRelativePath(targetRoot, parent));
                    if (!removals.Contains(relativeParent))
                    {
                        throw new IOException($"A file blocks target directory '{relativeParent}'.");
                    }
                }
                if (Directory.Exists(parent) && IsReparsePoint(parent))
                {
                    throw new IOException($"A symbolic link blocks target directory '{relativePath}'.");
                }
            }
        }
    }

    private static void ValidateRemovals(
        string targetRoot,
        IReadOnlyList<string> relativePaths,
        IReadOnlySet<string> removalSet)
    {
        foreach (var relativePath in relativePaths)
        {
            var path = ResolveUnderRoot(targetRoot, relativePath);
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                throw new IOException($"Declared removal does not exist: '{relativePath}'.");
            }
            if (IsReparsePoint(path))
            {
                throw new IOException($"Declared removal is a reparse point: '{relativePath}'.");
            }
            if (Directory.Exists(path))
            {
                ValidateDeclaredDirectoryTree(targetRoot, path, removalSet);
            }
            for (var parent = Path.GetDirectoryName(path);
                 parent is not null && !PathEquals(parent, targetRoot);
                 parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent) && IsReparsePoint(parent))
                {
                    throw new IOException($"A symbolic link blocks removal path '{relativePath}'.");
                }
            }
        }
    }

    private static IEnumerable<string> GetMissingDirectories(string root, string directory)
    {
        var missing = new Stack<string>();
        for (var current = directory;
             !PathEquals(current, root) && !Directory.Exists(current);
             current = Path.GetDirectoryName(current)!)
        {
            missing.Push(current);
        }
        return missing;
    }

    private static IReadOnlyList<string> EnumerateDirectoriesSafely(string root)
    {
        var directories = new List<string> { root };
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (IsReparsePoint(path))
                {
                    throw new IOException($"A symbolic link blocks file target '{path}'.");
                }
                if (Directory.Exists(path))
                {
                    directories.Add(path);
                    pending.Push(path);
                }
            }
        }
        return directories;
    }

    private static IReadOnlyList<string> EnumerateFilesSafely(string root)
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"Staging data cannot contain reparse point '{path}'.");
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                }
                else
                {
                    files.Add(path);
                }
            }
        }
        return files;
    }

    private static string ExistingDirectory(string path, string parameterName)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"{parameterName} does not exist: '{fullPath}'.");
        }
        if (IsReparsePoint(fullPath))
        {
            throw new IOException($"{parameterName} cannot be a reparse point: '{fullPath}'.");
        }
        return fullPath;
    }

    private static void RejectExistingReparsePointAncestors(string path, string parameterName)
    {
        for (var current = Path.GetFullPath(path);
             current is not null;
             current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePoint(current))
            {
                throw new IOException($"{parameterName} cannot be below a reparse point: '{current}'.");
            }
        }
    }

    private static void ValidateDeclaredDirectoryTree(
        string targetRoot,
        string root,
        IReadOnlySet<string> removalSet)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes = File.GetAttributes(path);
                var relativePath = NormalizeRelativePath(Path.GetRelativePath(targetRoot, path));
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException(
                        $"Declared removal directory tree contains reparse point '{relativePath}'.");
                }
                if (!removalSet.Contains(relativePath))
                {
                    throw new IOException(
                        $"Declared removal directory is not empty because path is not explicitly declared: '{relativePath}'.");
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                }
            }
        }
    }

    private static void EnsureSeparateRoots(string left, string right)
    {
        var separator = Path.DirectorySeparatorChar.ToString();
        var leftPrefix = left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + separator;
        var rightPrefix = right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + separator;
        if (PathEquals(left, right)
            || leftPrefix.StartsWith(rightPrefix, StringComparison.OrdinalIgnoreCase)
            || rightPrefix.StartsWith(leftPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Staging and target directories must not overlap.");
        }
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes its root: '{relativePath}'.");
        }
        return path;
    }

    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryDeleteRestorePoint(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record StagedFile(string SourcePath, string RelativePath);
}
