using System.Security.Cryptography;
using System.Text.Json;

namespace Crystalfly.Updater;

internal sealed record PortableFileChange(string Path, string? OriginalHash, string? InstalledHash);

internal static partial class PortableUpdateInstaller
{
    private const string InventoryFileName = ".crystalfly-portable-files.json";

    // The verified release ZIP describes files, not ownership of whole directories.
    // Keep a receipt so a later release can retire only unchanged, previously installed files.
    private static IReadOnlyList<PortableFileChange> PlanFiles(
        string staging, string target, CancellationToken cancellationToken)
    {
        string receipt = ProgramFilePath(target, InventoryFileName);
        Dictionary<string, string>? previous = null;
        if (File.Exists(receipt))
        {
            try
            {
                var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(receipt))
                    ?? throw new InvalidDataException("Empty portable update inventory.");
                previous = new(stored, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Invalid portable update inventory.", exception);
            }
        }

        Dictionary<string, string> next = new(StringComparer.OrdinalIgnoreCase);
        List<PortableFileChange> changes = [];
        foreach (string source in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(staging, source).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Equals(InventoryFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A release cannot supply its own installed inventory.");
            string destination = ProgramFilePath(target, relative);
            string installedHash = FileHash(source);
            string? originalHash = File.Exists(destination) ? FileHash(destination) : null;
            if (originalHash is not null &&
                (previous is null ? !IsLegacyProgramFile(relative) :
                    !previous.TryGetValue(relative, out var expected) || originalHash != expected))
                throw new IOException($"Portable update would overwrite a modified or unmanaged file: {relative}.");
            next.Add(relative, installedHash);
            changes.Add(new(relative, originalHash, installedHash));
        }
        if (previous is not null)
        {
            foreach (var (relative, originalHash) in previous)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (next.ContainsKey(relative) || relative.Equals(InventoryFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                string original = ProgramFilePath(target, relative);
                if (File.Exists(original) && FileHash(original) == originalHash)
                    changes.Add(new(relative, originalHash, null));
            }
        }

        string newReceipt = Path.Combine(staging, InventoryFileName);
        File.WriteAllText(newReceipt, JsonSerializer.Serialize(next));
        changes.Add(new(InventoryFileName, previous is null ? null : FileHash(receipt), FileHash(newReceipt)));
        return changes;
    }

    private static readonly HashSet<string> LegacyReleaseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        PortableMarkerName, ApplicationExecutableName, "Crystalfly.Updater.exe", "createdump.exe",
        "Crystalfly.App.deps.json", "Crystalfly.App.runtimeconfig.json",
        "LICENSE", "LICENSE.txt", "ThirdPartyNotices.txt",
        "licenses/AssetRipper.TextureDecoder.txt", "licenses/AssetsTools.NET.txt", "licenses/Unity-classdata.txt"
    };

    private static bool IsLegacyProgramFile(string relative)
    {
        if (LegacyReleaseFiles.Contains(relative)) return true;
        if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;
        int separator = relative.LastIndexOf('/');
        if (separator < 0) return true;
        string directory = relative[..separator];
        if (directory.Equals("runtimes/win-x64/native", StringComparison.OrdinalIgnoreCase)) return true;
        // A DLL in a user-created directory is not a release component. Only translated
        // satellite assemblies use arbitrary culture subdirectories in the Windows publish.
        return relative.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)
            && System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.AllCultures)
                .Any(culture => directory.Equals(culture.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static string ProgramFilePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':')
            || IsPreservedDataPath(relative.Replace('/', Path.DirectorySeparatorChar))
            || relative.EndsWith(".lss", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected portable program path.");

        string path = root;
        foreach (string segment in relative.Split('/'))
        {
            if (segment is "" or "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')
                || segment.Equals(".crystalfly", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected portable program path.");
            path = Path.Combine(path, segment);
            RejectReparsePoint(path);
            if (Directory.Exists(Path.Combine(path, ".crystalfly")))
                throw new IOException($"Portable update would enter a game library: {relative}.");
        }
        if (Directory.Exists(path))
            throw new IOException($"A directory occupies the portable program file: {relative}.");
        return path;
    }

    private static string FileHash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void ApplyPreparedDirectory(
        PortableUpdateOperation operation, string staging, Action<string, string> move)
    {
        foreach (var change in operation.Changes!.Where(change => change.OriginalHash is not null))
        {
            string original = ProgramFilePath(operation.TargetDirectory, change.Path);
            string backup = ProgramFilePath(operation.BackupDirectory, change.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            move(original, backup);
            if (FileHash(backup) != change.OriginalHash)
            {
                // The file changed after preflight. Return the actual bytes without overwriting
                // anything that may have appeared in its place, and abort the whole update.
                File.Move(backup, original);
                throw new IOException($"Portable file changed during update: {change.Path}.");
            }
        }

        foreach (var change in operation.Changes!.Where(change => change.InstalledHash is not null))
        {
            string destination = ProgramFilePath(operation.TargetDirectory, change.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            move(ProgramFilePath(staging, change.Path), destination);
        }
    }

    // Earlier helpers moved *everything* except Data into backup. A healthy update may
    // still be holding the only copy of a library. Merge it back before retiring the log.
    private static void RecoverLegacyEntries(PortableUpdateOperation operation, bool rollback)
    {
        string retained = Path.Combine(Directory.GetParent(operation.TargetDirectory)!.FullName,
            ".crystalfly-update-preserved");
        string batch = Guid.NewGuid().ToString("N");
        if (rollback && operation.OriginalEntryNames is { } originals)
        {
            var names = originals.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(operation.TargetDirectory).ToArray())
            {
                string name = Path.GetFileName(file);
                if (!names.Contains(name) && IsLegacyProgramFile(name))
                    Preserve(file);
            }
        }
        if (Directory.Exists(operation.BackupDirectory))
            Merge(operation.BackupDirectory, operation.TargetDirectory);

        void Merge(string source, string destination)
        {
            foreach (string old in Directory.EnumerateFileSystemEntries(source).ToArray())
            {
                string file = Path.Combine(destination, Path.GetFileName(old));
                RejectReparsePoint(old);
                RejectReparsePoint(file);
                if (Directory.Exists(old) && Directory.Exists(file))
                {
                    if (Directory.Exists(Path.Combine(old, ".crystalfly"))
                        && Directory.Exists(Path.Combine(file, ".crystalfly")))
                        throw new IOException("Both copies contain game libraries. Retaining the recovery backup.");
                    Merge(old, file);
                    continue;
                }
                if (File.Exists(file) || Directory.Exists(file))
                {
                    string relative = Path.GetRelativePath(operation.BackupDirectory, old)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    if (!rollback || !IsLegacyProgramFile(relative))
                    {
                        Preserve(old);
                        continue;
                    }
                    Preserve(file);
                }
                Move(old, file);
            }
        }

        // An old journal cannot prove ownership of collisions. Never delete either copy.
        void Preserve(string entry)
        {
            RejectReparsePoint(retained);
            bool old = PathSafety.IsStrictDescendant(operation.BackupDirectory, entry);
            string root = old ? operation.BackupDirectory : operation.TargetDirectory;
            string copy = Path.Combine(retained, batch, old ? "previous" : "current", Path.GetRelativePath(root, entry));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            Move(entry, copy);
        }
    }

    private static void RestoreBackup(PortableUpdateOperation operation)
    {
        string staging = Path.Combine(operation.RecoveryDirectory, StagingDirectoryName);
        foreach (var change in operation.Changes!.Reverse())
        {
            string target = ProgramFilePath(operation.TargetDirectory, change.Path);
            string backup = ProgramFilePath(operation.BackupDirectory, change.Path);
            bool hasOriginal = File.Exists(backup);
            // If backup never started or this entry has already been restored, leave it alone.
            if (change.OriginalHash is not null && !hasOriginal)
                continue;
            if (hasOriginal && FileHash(backup) != change.OriginalHash)
                throw new IOException($"Portable backup changed during update: {change.Path}.");
            if (File.Exists(target))
            {
                if (!hasOriginal && File.Exists(ProgramFilePath(staging, change.Path)))
                    continue; // A newly created file blocked the move; it does not belong to us.
                if (change.InstalledHash is null || FileHash(target) != change.InstalledHash)
                    throw new IOException($"Portable file changed; retaining the recovery backup: {change.Path}.");
                File.Delete(target);
            }
            if (hasOriginal)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(backup, target);
            }
        }
    }
}
