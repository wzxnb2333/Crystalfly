using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Mods;

internal static class InstalledModReceiptStore
{
    public static async Task<IReadOnlyList<InstalledModReceipt>> ReadAllAsync(
        string instanceRoot,
        string receiptsRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(receiptsRoot))
        {
            return [];
        }
        var receiptPaths = Directory.EnumerateFiles(receiptsRoot, "*.json", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(receiptsRoot, "*.json.bak", SearchOption.TopDirectoryOnly)
                .Select(path => path[..^4]))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var receipts = new (string Path, InstalledModReceipt Receipt, bool Migrated)[receiptPaths.Length];
        if (receiptPaths.Length <= 2)
        {
            for (var i = 0; i < receiptPaths.Length; i++)
            {
                receipts[i] = await ReadSingleReceiptAsync(receiptPaths[i], cancellationToken);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, receiptPaths.Length),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    receipts[index] = await ReadSingleReceiptAsync(receiptPaths[index], token);
                });
        }
        // Older relinks removed the old primary but left its backup behind.
        // Retain the bytes outside the receipt namespace when a current primary
        // already owns the exact same taken-over files. Ambiguous overlaps still fail validation.
        var relinkedBackups = receipts.Where(item => !File.Exists(item.Path)
            && receipts.Any(current => File.Exists(current.Path)
                && RepresentsRelinkedFiles(item.Receipt, current.Receipt))).ToArray();
        foreach (var item in relinkedBackups)
        {
            ValidateAll(instanceRoot, [item.Receipt]);
        }
        var active = receipts.Except(relinkedBackups).ToArray();
        var validated = ValidateAll(instanceRoot, active.Select(item => item.Receipt).ToArray());
        foreach (var item in relinkedBackups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(item.Path + ".bak", item.Path + $".relinked-{Guid.NewGuid():N}.bak");
        }
        foreach (var item in active.Where(item => item.Migrated))
        {
            await AtomicJsonStore.WriteAsync(item.Path, item.Receipt, cancellationToken);
        }
        return validated.OrderBy(receipt => receipt.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<(string Path, InstalledModReceipt Receipt, bool Migrated)> ReadSingleReceiptAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var receipt = await AtomicJsonStore.ReadAsync<InstalledModReceipt>(path, cancellationToken);
        if (receipt.SchemaVersion > InstalledModReceipt.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Mod receipt '{receipt.Id}' uses unsupported schema version {receipt.SchemaVersion}.");
        }
        if (receipt.SchemaVersion < InstalledModReceipt.CurrentSchemaVersion)
        {
            return (path, Migrate(receipt), true);
        }
        return (path, receipt, false);
    }

    private static bool RepresentsRelinkedFiles(InstalledModReceipt backup, InstalledModReceipt current) =>
        backup.Ownership == ModOwnership.LocalTakenOver
        && current.Ownership == ModOwnership.LocalTakenOver
        && !string.Equals(backup.Id, current.Id, StringComparison.OrdinalIgnoreCase)
        && backup.Enabled == current.Enabled
        && string.Equals(backup.InstallRoot, current.InstallRoot, StringComparison.OrdinalIgnoreCase)
        && backup.Files is { Count: > 0 } && current.Files is not null
        && backup.Files.Count == current.Files.Count
        && backup.Files.All(file => file is not null && current.Files.Any(candidate => candidate is not null
            && string.Equals(file.RelativePath, candidate.RelativePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(file.Sha256, candidate.Sha256, StringComparison.OrdinalIgnoreCase)));

    internal static IReadOnlyList<InstalledModReceipt> ValidateAll(
        string instanceRoot,
        IReadOnlyList<InstalledModReceipt> receipts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceRoot);
        ArgumentNullException.ThrowIfNull(receipts);
        var pathPolicy = new ModPathPolicy(instanceRoot);
        var verifiedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var receipt in receipts)
        {
            if (receipt is null)
            {
                throw new InvalidDataException("Mod receipt collection contains a null entry.");
            }
            Required(receipt.Id, "ID");
            Required(receipt.Name, $"Mod receipt '{receipt.Id}' name");
            Required(receipt.Version, $"Mod receipt '{receipt.Id}' version");
            Required(receipt.LoaderId, $"Mod receipt '{receipt.Id}' loader ID");
            Required(receipt.InstallRoot, $"Mod receipt '{receipt.Id}' install root");
            if (!ids.Add(receipt.Id))
            {
                throw new InvalidDataException($"Duplicate mod receipt ID '{receipt.Id}'.");
            }
            if (receipt.Ownership == ModOwnership.External
                || receipt.IsLocal != (receipt.Ownership == ModOwnership.LocalTakenOver))
            {
                throw new InvalidDataException($"Mod receipt '{receipt.Id}' has invalid ownership metadata.");
            }
            var installRoot = pathPolicy.ResolveRecognized(receipt.InstallRoot);
            pathPolicy.EnsureNoReparsePoints(installRoot.FullPath, verifiedDirectories);
            if (receipt.Files is null || receipt.EntryFiles is null || receipt.Dependencies is null)
            {
                throw new InvalidDataException($"Mod receipt '{receipt.Id}' contains a null collection.");
            }

            var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in receipt.Files)
            {
                if (file is null)
                {
                    throw new InvalidDataException($"Mod receipt '{receipt.Id}' contains a null file entry.");
                }
                var resolved = pathPolicy.ResolveUnderOwnedRoot(file.RelativePath, installRoot);
                pathPolicy.EnsureNoReparsePoints(resolved.FullPath, verifiedDirectories);
                if (!filePaths.Add(resolved.RelativePath))
                {
                    throw new InvalidDataException(
                        $"Mod receipt '{receipt.Id}' contains duplicate file '{resolved.RelativePath}'.");
                }
                ValidateSha256(file.Sha256, $"Mod receipt '{receipt.Id}' file '{resolved.RelativePath}'");
                if (ownedPaths.TryGetValue(resolved.RelativePath, out var owner))
                {
                    throw new InvalidDataException(
                        $"Mod receipt '{receipt.Id}' file '{resolved.RelativePath}' is already owned by '{owner}'.");
                }
                ownedPaths.Add(resolved.RelativePath, receipt.Id);
            }

            var entryFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entryFile in receipt.EntryFiles)
            {
                var resolved = pathPolicy.ResolveUnderOwnedRoot(entryFile, installRoot);
                if (!entryFiles.Add(resolved.RelativePath) || !filePaths.Contains(resolved.RelativePath))
                {
                    throw new InvalidDataException(
                        $"Mod receipt '{receipt.Id}' entry file '{resolved.RelativePath}' is invalid.");
                }
            }
            var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependency in receipt.Dependencies)
            {
                Required(dependency, $"Mod receipt '{receipt.Id}' dependency");
                if (!dependencies.Add(dependency)
                    || string.Equals(dependency, receipt.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Mod receipt '{receipt.Id}' contains invalid dependency '{dependency}'.");
                }
            }
        }
        return receipts;
    }

    private static void ValidateSha256(string? value, string description)
    {
        if (value is null || value.Length != 64)
        {
            throw new InvalidDataException($"{description} SHA-256 is invalid.");
        }
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiHexDigit(value[i]))
            {
                throw new InvalidDataException($"{description} SHA-256 is invalid.");
            }
        }
    }

    private static void Required(string? value, string description)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"{description} is required.");
        }
    }

    private static InstalledModReceipt Migrate(InstalledModReceipt receipt)
    {
        if (receipt.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"Mod receipt '{receipt.Id}' uses unsupported schema version {receipt.SchemaVersion}.");
        }
        if (receipt.Files is null || receipt.Files.Any(file => file is null))
        {
            throw new InvalidDataException($"Mod receipt '{receipt.Id}' contains an invalid legacy file list.");
        }
        return receipt with
        {
            SchemaVersion = InstalledModReceipt.CurrentSchemaVersion,
            Ownership = receipt.IsLocal ? ModOwnership.LocalTakenOver : ModOwnership.Managed,
            EntryFiles = receipt.Files
                .Where(file => string.Equals(
                    Path.GetExtension(file.RelativePath), ".dll", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.RelativePath)
                .ToArray()
        };
    }
}
