using System.IO.Compression;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Thunderstore;

/// <summary>Stages a dependency closure and its receipts in one recoverable file transaction.</summary>
public sealed class ThunderstoreInstallService(InstanceRecord instance, ThunderstorePackageStore store,
    Func<bool>? isGameRunning = null)
{
    public const string MetadataDirectory = ".crystalfly-thunderstore";
    private const string ReceiptRelativePath = MetadataDirectory + "/installed.json";
    private const string DoorstopConfigPath = "doorstop_config.ini";
    private const string DoorstopVersionPath = ".doorstop_version";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private string Root => Path.GetFullPath(instance.RootPath);
    private string JournalRoot => Path.Combine(Directory.GetParent(Root)!.FullName, ".crystalfly", "transactions");
    private SemaphoreSlim Gate => Gates.GetOrAdd(Root, _ => new SemaphoreSlim(1, 1));

    public async Task<ThunderstoreInstallState> ReadStateAsync(CancellationToken token = default)
    {
        ValidateTarget(checkRunning: false);
        var path = Resolve(ReceiptRelativePath);
        if (!File.Exists(path) && !File.Exists(path + ".bak")) return new();
        var state = await AtomicJsonStore.ReadAsync<ThunderstoreInstallState>(path, token);
        return ValidateState(state);
    }

    private ThunderstoreInstallState ValidateState(ThunderstoreInstallState state)
    {
        if (state.Packages is null || state.Packages.Any(item => item is null)
            || state.GameId != instance.GameId || state.SchemaVersion != 1
            || state.Packages.Select(item => item.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Packages.Count)
            throw new InvalidDataException("Invalid Thunderstore installation receipt.");
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in state.Packages)
        {
            _ = ThunderstoreIdentity.SafeName(package.FullName);
            _ = ThunderstoreIdentity.Version(package.Version);
            if (package.Files is null || package.Dependencies is null || package.LoaderBackups is null
                || package.IsLoader != SilksongLoaderAdapter.IsLoader(package.FullName)
                || package.ArchiveSha256 is null || package.ArchiveSha256.Length != 64 || !package.ArchiveSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid Thunderstore package receipt.");
            foreach (var dependency in package.Dependencies) _ = ThunderstoreIdentity.Dependency(dependency);
            foreach (var file in package.Files)
            {
                ValidateOwnedPath(package, file);
                if (!owned.Add(file.Path)) throw new InvalidDataException("Duplicate file ownership in receipt.");
            }
            var backups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var backup in package.LoaderBackups)
            {
                if (!package.IsLoader || backup is null || backup.Path is null || backup.BackupPath is null || backup.Sha256 is null
                    || !IsLegacyLoaderPath(backup.Path)
                    || backup.Path.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
                    || backup.BackupPath != LoaderBackupPath(package.FullName, backup.Path)
                    || backup.Sha256.Length != 64 || !backup.Sha256.All(Uri.IsHexDigit)
                    || !backups.Add(backup.Path))
                    throw new InvalidDataException("Invalid previous loader backup receipt.");
                _ = Resolve(backup.BackupPath);
            }
        }
        return state with
        {
            Packages = state.Packages.Select(package => package with
            {
                Files = package.Files.Select(file => package.IsLoader
                    && file.Path.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
                        ? file with { IsConfiguration = true } : file).ToArray()
            }).ToArray()
        };
    }

    public async Task InstallAsync(ThunderstoreInstallPlan plan, bool offline = false,
        bool confirmUnverified = false, bool repair = false, CancellationToken token = default,
        IReadOnlyDictionary<string, ThunderstoreCachedPackage>? localArchives = null)
    {
        if (plan.GameId != instance.GameId || plan.BuildId != instance.BuildId)
            throw new InvalidDataException("The installation target changed after preview.");
        if (plan.Warnings.Count > 0 && !confirmUnverified)
            throw new InvalidOperationException("Confirm unverified game compatibility before installing.");
        // Downloads finish before acquiring the write gate; cancellation cannot leave half an installation.
        var archives = new System.Collections.Concurrent.ConcurrentDictionary<string, ThunderstoreCachedPackage>(StringComparer.OrdinalIgnoreCase);
        var packagesToFetch = plan.PackagesToFetch;
        if (packagesToFetch.Count <= 1)
        {
            foreach (var package in packagesToFetch)
            {
                token.ThrowIfCancellationRequested();
                var name = package.Package.FullName;
                archives[name] = localArchives?.TryGetValue(name, out var local) == true
                    ? local : await store.GetAsync(package, offline, token);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                packagesToFetch,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = token
                },
                async (package, ct) =>
                {
                    var name = package.Package.FullName;
                    archives[name] = localArchives?.TryGetValue(name, out var local) == true
                        ? local : await store.GetAsync(package, offline, ct);
                });
        }
        await Gate.WaitAsync(token);
        var staging = NewStaging();
        try
        {
            ValidateTarget();
            await RecoverAsync(token);
            var before = await ReadStateAsync(token);
            var existing = before.Packages.ToDictionary(item => item.FullName, StringComparer.OrdinalIgnoreCase);
            var existingFileOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkg in before.Packages)
            {
                foreach (var file in pkg.Files)
                {
                    existingFileOwners[file.Path] = pkg.FullName;
                }
            }
            var planByName = plan.Packages.ToDictionary(item => item.Package.FullName, StringComparer.OrdinalIgnoreCase);
            var requiredEnabled = new HashSet<string>(plan.RequiredEnabled, StringComparer.OrdinalIgnoreCase);
            var result = existing.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var removals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var writes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var legacyLoader = !existing.ContainsKey(SilksongLoaderAdapter.PackageName)
                && plan.Packages.Any(item => SilksongLoaderAdapter.IsLoader(item.Package.FullName))
                    ? await ReadLegacyLoaderReceiptAsync(token) : null;
            var legacyLoaderFiles = legacyLoader is null
                ? null
                : new HashSet<string>(legacyLoader.Files.Select(file => file.RelativePath), StringComparer.OrdinalIgnoreCase);
            var migrationBackups = new List<ThunderstoreLoaderBackupFile>();
            var migrationBackupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in plan.Packages)
            {
                var name = package.Package.FullName;
                existing.TryGetValue(name, out var old);
                if (old?.Pinned == true && old.Version != package.Version.VersionNumber)
                    throw new InvalidOperationException($"Version is locked: {name}");
                if (old?.Version != package.PreviousVersion && old?.Version != package.Version.VersionNumber)
                    throw new InvalidOperationException("Installed packages changed after preview. Create a new preview.");
                var enabled = package.DesiredEnabled ?? (old?.Enabled != false || requiredEnabled.Contains(name));
                // The resolver may choose a newer library than the manifest requires. Record the
                // requirement, not that particular choice, so a compatible downgrade stays valid.
                var dependencies = new string[package.Version.Dependencies.Count];
                for (var i = 0; i < dependencies.Length; i++)
                {
                    var raw = SilksongLoaderAdapter.CanonicalDependency(package.Version.Dependencies[i]);
                    var (dependency, minimum) = ThunderstoreIdentity.Dependency(raw);
                    if (!planByName.TryGetValue(dependency, out var resolved)
                        || (package.Package.IsModpack ? resolved.Version.VersionNumber != minimum
                            : ThunderstoreIdentity.Version(resolved.Version.VersionNumber) < ThunderstoreIdentity.Version(minimum)))
                        throw new InvalidDataException($"Unsatisfied dependency: {name} → {raw}");
                    dependencies[i] = resolved.Package.FullName + "-" + minimum;
                }
                if (package.KeepInstalled)
                {
                    if (old is not { Enabled: true } || old.Version != package.Version.VersionNumber
                        || !old.Dependencies.SequenceEqual(dependencies, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Installed packages changed after preview. Create a new preview.");
                    continue;
                }
                var archiveInfo = archives[name];
                var unchanged = !repair && old?.Version == package.Version.VersionNumber && old.Enabled == enabled ? old : null;
                if (unchanged is null || !unchanged.Dependencies.SequenceEqual(dependencies))
                {
                    // Refresh legacy dependency metadata only from the exact archive originally installed.
                    if ((unchanged is not null && !string.Equals(unchanged.ArchiveSha256, archiveInfo.Sha256, StringComparison.OrdinalIgnoreCase))
                        || await ThunderstorePackageStore.HashAsync(archiveInfo.Path, token) != archiveInfo.Sha256)
                        throw new InvalidDataException("Package changed after validation.");
                    await ThunderstorePackageStore.ValidateAsync(archiveInfo.Path, package, token);
                }
                if (unchanged is not null)
                {
                    result[name] = unchanged with { Pinned = package.DesiredPinned ?? unchanged.Pinned, Dependencies = dependencies };
                    continue;
                }
                if (plan.IsDependencyRepair && old is not null)
                {
                    var health = await AssessPackageHealthAsync(old, token);
                    if (health.ModifiedFiles.FirstOrDefault() is { } modified)
                        throw new InvalidDataException($"Dependency file was modified; back up your changes before repair: {modified}");
                }
                var loader = SilksongLoaderAdapter.IsLoader(name);
                if (loader && (archiveInfo.Sha256 != SilksongLoaderAdapter.Sha256 || package.Version.VersionNumber != SilksongLoaderAdapter.PackageVersion))
                    throw new InvalidDataException("Unapproved loader package.");
                var files = new List<ThunderstoreFileReceipt>();
                var loaderBackups = old?.LoaderBackups.ToList() ?? [];
                var oldFilesByPath = old is null
                    ? null
                    : old.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
                using var archive = ZipFile.OpenRead(archiveInfo.Path);
                HashSet<string>? packagePaths = null;
                if (loader && legacyLoader is not null)
                {
                    packagePaths = archive.Entries
                        .Select(entry => ThunderstorePackageStore.MapPath(name, ThunderstorePackageStore.ValidateEntry(entry), loader))
                        .Where(path => path is not null).Select(path => path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in legacyLoader.Files.Where(file => !file.RelativePath.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        var backup = new ThunderstoreLoaderBackupFile(file.RelativePath, LoaderBackupPath(name, file.RelativePath), file.Sha256);
                        await StageLoaderBackupAsync(staging, backup, token);
                        loaderBackups.Add(backup);
                        migrationBackups.Add(backup);
                        migrationBackupPaths.Add(backup.Path);
                    }
                    var markerPath = Resolve(DoorstopVersionPath);
                    if (packagePaths.Contains(DoorstopVersionPath)
                        && File.Exists(markerPath)
                        && !legacyLoaderFiles!.Contains(DoorstopVersionPath))
                    {
                        await ValidateDoorstopVersionAsync(markerPath, token);
                        var backup = new ThunderstoreLoaderBackupFile(DoorstopVersionPath,
                            LoaderBackupPath(name, DoorstopVersionPath), await ThunderstorePackageStore.HashAsync(markerPath, token));
                        await StageLoaderBackupAsync(staging, backup, token);
                        loaderBackups.Add(backup);
                        migrationBackups.Add(backup);
                        migrationBackupPaths.Add(backup.Path);
                    }
                }
                var copyBuffer = new byte[81920];
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var relative = ThunderstorePackageStore.MapPath(name, ThunderstorePackageStore.ValidateEntry(entry), loader);
                    if (relative is null) continue;
                    var configuration = relative.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
                        || relative.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase);
                    string? conflictingOwner = existingFileOwners.TryGetValue(relative, out var existingOwner)
                        && !string.Equals(existingOwner, name, StringComparison.OrdinalIgnoreCase)
                        ? existingOwner
                        : null;
                    writes.TryGetValue(relative, out var owner);
                    if (conflictingOwner is not null || owner is not null && owner != name)
                        throw new InvalidDataException($"File conflict: {relative} ({conflictingOwner ?? owner})");
                    writes[relative] = name;
                    var target = Resolve(relative);
                    if (configuration && File.Exists(target))
                    {
                        // Preserve even externally created configuration, without claiming ownership.
                        if (oldFilesByPath is not null && oldFilesByPath.TryGetValue(relative, out var oldFile)) files.Add(oldFile);
                        continue;
                    }
                    var legacyOwned = loader && legacyLoaderFiles?.Contains(relative) == true;
                    var backedUpMetadata = loader && relative.Equals(DoorstopVersionPath, StringComparison.OrdinalIgnoreCase)
                        && migrationBackupPaths.Contains(relative);
                    if (File.Exists(target) && (oldFilesByPath?.ContainsKey(relative) != true
                            || plan.IsDependencyRepair && old?.Enabled == false)
                        && !legacyOwned && !backedUpMetadata)
                        throw new InvalidDataException($"Refusing to overwrite an unmanaged file: {relative}");
                    var staged = Path.Combine(staging, enabled || configuration ? relative : DisabledPath(name, relative));
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    string stagedHash;
                    using (var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
                    {
                        await using (var input = entry.Open())
                        await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                        {
                            int read;
                            while ((read = await input.ReadAsync(copyBuffer, token)) > 0)
                            {
                                hasher.AppendData(copyBuffer, 0, read);
                                await output.WriteAsync(copyBuffer.AsMemory(0, read), token);
                            }
                        }
                        stagedHash = Convert.ToHexString(hasher.GetHashAndReset());
                    }
                    ThunderstorePackageStore.ValidateArchitecture(staged);
                    files.Add(new(relative, stagedHash, configuration));
                }
                if (old is not null)
                    foreach (var file in old.Files.Where(file => !file.IsConfiguration))
                        removals.Add(old.Enabled ? file.Path : DisabledPath(name, file.Path));
                if (loader && legacyLoader is not null)
                    foreach (var file in legacyLoader.Files.Where(file => !file.RelativePath.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
                                 && !packagePaths!.Contains(file.RelativePath)))
                        removals.Add(file.RelativePath);
                result[name] = new ThunderstoreInstalledPackage
                {
                    FullName = name, Version = package.Version.VersionNumber, ArchiveSha256 = archiveInfo.Sha256,
                    Pinned = package.DesiredPinned ?? old?.Pinned ?? package.Pinned, Enabled = enabled,
                    IsLoader = loader, RuntimeVersion = loader ? SilksongLoaderAdapter.RuntimeVersion : null,
                    LocalPackage = package.IsLocal ? package.Package with { Versions = [package.Version] } : old?.LocalPackage,
                    IsLocal = package.IsLocal || localArchives?.ContainsKey(name) == true || old?.IsLocal == true,
                    Dependencies = dependencies, Files = files, LoaderBackups = loaderBackups
                };
            }
            var after = before with { Packages = result.Values.OrderBy(item => item.FullName, StringComparer.Ordinal).ToArray() };
            foreach (var package in after.Packages.Where(item => item.Enabled))
                foreach (var dependency in package.Dependencies.Select(ThunderstoreIdentity.Dependency))
                {
                    if (!result.TryGetValue(dependency.Name, out var installed) || !installed.Enabled)
                        throw new InvalidDataException($"Enabled package requires a disabled dependency: {package.FullName} → {dependency.Name}");
                    if (ThunderstoreIdentity.Version(installed.Version) < ThunderstoreIdentity.Version(dependency.Version))
                        throw new InvalidDataException($"Outdated dependency: {package.FullName} → {dependency.Name} {installed.Version} < {dependency.Version}");
                }
            foreach (var backup in migrationBackups)
            {
                var source = Resolve(backup.Path);
                if (!File.Exists(source) || !string.Equals(await ThunderstorePackageStore.HashAsync(source, token), backup.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Existing BepInEx files changed during the upgrade; no files were installed.");
            }
            await CommitAsync(staging, after, removals, "thunderstore-install", token);
        }
        finally { CleanupStaging(staging); Gate.Release(); }
    }

    public Task SetEnabledAsync(string name, bool enabled, CancellationToken token = default) => MutateAsync(name, enabled, null, false, token);
    public Task SetPinnedAsync(string name, bool pinned, CancellationToken token = default) => MutateAsync(name, null, pinned, false, token);
    public Task UninstallAsync(string name, CancellationToken token = default) => MutateAsync(name, null, null, true, token);

    public Task SetEnabledAsync(IReadOnlyList<string> names, bool enabled, CancellationToken token = default) =>
        MutateAsync(names, enabled, null, false, token);
    public Task UninstallAsync(IReadOnlyList<string> names, CancellationToken token = default) =>
        MutateAsync(names, null, null, true, token);

    private Task MutateAsync(string name, bool? enabled, bool? pinned, bool uninstall, CancellationToken token) =>
        MutateAsync([name], enabled, pinned, uninstall, token);

    private async Task MutateAsync(IReadOnlyList<string> names, bool? enabled, bool? pinned, bool uninstall, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        var staging = NewStaging();
        try
        {
            ValidateTarget();
            await RecoverAsync(token);
            var before = await ReadStateAsync(token);
            var selectedNames = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (selectedNames.Count == 0) throw new ArgumentException("Select at least one package.", nameof(names));
            var selectedPackages = selectedNames.Select(name => before.Packages.Single(item => item.FullName == name)).ToArray();
            var removals = new List<string>();
            foreach (var selected in selectedPackages)
            {
                var name = selected.FullName;
                var removesActivePackage = uninstall || enabled == false;
                if (removesActivePackage)
                {
                    var dependants = before.Packages.Where(item => !selectedNames.Contains(item.FullName) && (uninstall || item.Enabled)
                        && item.Dependencies.Any(dependency => ThunderstoreIdentity.Dependency(dependency).Name == name)).ToArray();
                    if (dependants.Length != 0) throw new InvalidOperationException("Required by: " + string.Join(", ", dependants.Select(item => item.FullName)));
                }
                if (enabled == true)
                    foreach (var dependency in selected.Dependencies.Select(ThunderstoreIdentity.Dependency))
                        if (!before.Packages.Any(item => item.FullName == dependency.Name && (item.Enabled || selectedNames.Contains(item.FullName))
                            && ThunderstoreIdentity.Version(item.Version) >= ThunderstoreIdentity.Version(dependency.Version)))
                            throw new InvalidOperationException($"Enable the dependency first: {dependency.Name}");
                if (uninstall || enabled is not null && enabled != selected.Enabled)
                    foreach (var file in selected.Files.Where(file => !file.IsConfiguration))
                    {
                        var oldPath = selected.Enabled ? file.Path : DisabledPath(name, file.Path);
                        var source = Resolve(oldPath);
                        if (File.Exists(source))
                        {
                            if (await ThunderstorePackageStore.HashAsync(source, token) != file.Sha256)
                                throw new InvalidDataException(uninstall
                                    ? $"Managed file was changed; export it or repair before removing: {file.Path}"
                                    : $"Managed file was changed; back it up or repair it before changing the mod state: {file.Path}");
                            if (!uninstall)
                            {
                                var nextPath = enabled == true ? file.Path : DisabledPath(name, file.Path);
                                if (File.Exists(Resolve(nextPath))) throw new InvalidDataException($"File conflict: {nextPath}");
                                var target = Path.Combine(staging, nextPath);
                                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                                File.Copy(source, target);
                            }
                            removals.Add(oldPath);
                        }
                    }
                if (uninstall && selected.IsLoader)
                {
                    foreach (var backup in selected.LoaderBackups)
                    {
                        var source = Resolve(backup.BackupPath);
                        if (!File.Exists(source) || !string.Equals(await ThunderstorePackageStore.HashAsync(source, token), backup.Sha256,
                                StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Previous loader backup changed; refusing to restore: {backup.Path}");
                        var restoreTarget = Resolve(backup.Path);
                        if (File.Exists(restoreTarget) && !removals.Contains(backup.Path, StringComparer.OrdinalIgnoreCase))
                            throw new InvalidDataException($"A user file blocks previous loader restoration: {backup.Path}");
                        var target = Path.Combine(staging, backup.Path.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(source, target);
                        removals.Add(backup.BackupPath);
                    }
                }
            }
            var after = before with { Packages = before.Packages.Where(item => !selectedNames.Contains(item.FullName))
                .Concat(uninstall ? [] : selectedPackages.Select(selected => selected with { Enabled = enabled ?? selected.Enabled, Pinned = pinned ?? selected.Pinned })).ToArray() };
            await CommitAsync(staging, after, removals, "thunderstore-manage", token);
        }
        finally { CleanupStaging(staging); Gate.Release(); }
    }

    public async Task<IReadOnlyList<ModHealthReport>> AssessHealthAsync(CancellationToken token = default) =>
        await AssessHealthAsync(await ReadStateAsync(token), token);

    public async Task<IReadOnlyList<ModHealthReport>> AssessHealthAsync(ThunderstoreInstallState state,
        CancellationToken token = default, Action? packageChecked = null)
    {
        ValidateTarget(checkRunning: false);
        state = ValidateState(state);
        var packages = state.Packages.Where(item => !item.IsLoader).ToArray();
        var reports = new ModHealthReport[packages.Length];
        if (packages.Length <= 1)
        {
            for (var i = 0; i < packages.Length; i++)
            {
                reports[i] = await AssessPackageHealthAsync(packages[i], token);
                packageChecked?.Invoke();
            }
            return reports;
        }
        await Parallel.ForEachAsync(
            Enumerable.Range(0, packages.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                CancellationToken = token
            },
            async (index, ct) =>
            {
                reports[index] = await AssessPackageHealthAsync(packages[index], ct);
                packageChecked?.Invoke();
            });
        return reports;
    }

    private async Task<ModHealthReport> AssessPackageHealthAsync(ThunderstoreInstalledPackage package, CancellationToken token)
    {
        var missing = new List<string>();
        var changed = new List<string>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in package.Files)
        {
            if (file.IsConfiguration) continue;
            var path = Resolve(package.Enabled ? file.Path : DisabledPath(package.FullName, file.Path));
            if (!File.Exists(path)) { missing.Add(file.Path); continue; }
            var hash = await FileHashCache.HashFileCachedAsync(path, token);
            hashes[file.Path] = hash;
            if (hash != file.Sha256) changed.Add(file.Path);
        }
        return new ModHealthReport
        {
            ModId = package.FullName,
            MissingFiles = missing,
            ModifiedFiles = changed,
            CurrentFileSha256ByPath = hashes,
            Status = missing.Count > 0 ? ModHealthStatus.CriticalFileMissing
                : changed.Count > 0 ? ModHealthStatus.ModifiedFile : ModHealthStatus.Healthy
        };
    }

    public async Task<IReadOnlyList<string>> VerifyAsync(CancellationToken token = default)
    {
        var state = await ReadStateAsync(token);
        var errors = new List<string>();
        foreach (var package in state.Packages)
            foreach (var file in package.Files.Where(file => !file.IsConfiguration))
            {
                var path = Resolve(package.Enabled ? file.Path : DisabledPath(package.FullName, file.Path));
                if (!File.Exists(path) || await ThunderstorePackageStore.HashAsync(path, token) != file.Sha256)
                    errors.Add(package.FullName + ": " + file.Path);
            }
        return errors;
    }

    public async Task<ThunderstorePreset> CreatePresetAsync(string name, CancellationToken token = default) =>
        new(name, instance.GameId, instance.BuildId, (await ReadStateAsync(token)).Packages
            .Select(item => new ThunderstorePresetEntry(item.FullName, item.Version, item.Enabled, item.Pinned)).ToArray());

    private async Task CommitAsync(string staging, ThunderstoreInstallState state, IEnumerable<string> removals,
        string operation, CancellationToken token)
    {
        ValidateTarget();
        await AtomicJsonStore.WriteAsync(Path.Combine(staging, ReceiptRelativePath), state, token);
        await FileTransaction.ReplaceDirectoryAsync(staging, Root, JournalRoot, operation, removals, token);
    }
    private async Task RecoverAsync(CancellationToken token)
    {
        var recovered = await FileTransaction.RecoverPendingAsync(JournalRoot, token);
        if (recovered.Any(item => item.State == TransactionState.NeedsAttention))
            throw new InvalidOperationException("A previous file transaction needs recovery.");
    }
    private string NewStaging() => Path.Combine(store.Root, "staging", Guid.NewGuid().ToString("N"));
    private static void CleanupStaging(string staging)
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }
    private static string DisabledPath(string name, string path) => $"{MetadataDirectory}/disabled/{name}/{path}";
    private static string LoaderBackupPath(string name, string path) => $"{MetadataDirectory}/loader-backup/{name}/{path}";
    private string Resolve(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(Root, relative));
        if (!path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Path leaves the instance.");
        InstanceDirectory.RejectReparseAncestors(path);
        return path;
    }
    private void ValidateTarget(bool checkRunning = true)
    {
        if (instance.GameId != GameId.Silksong) throw new InvalidDataException("Silksong package cannot be installed into another game.");
        InstanceDirectory.RejectReparseAncestors(Root);
        if (checkRunning && (isGameRunning?.Invoke() ?? new SystemHollowKnightProcessProbe(GameDefinition.Silksong.ProcessName).IsRunning()))
            throw new InvalidOperationException("Close Silksong before changing its mods.");
    }
    private async Task<InstalledPackageReceipt?> ReadLegacyLoaderReceiptAsync(CancellationToken token)
    {
        var stateRoot = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(Root, instance.Id))!;
        var path = Path.Combine(stateRoot, "loader.json");
        InstanceDirectory.RejectReparseAncestors(path);
        InstanceDirectory.RejectReparseAncestors(path + ".bak");
        if (!File.Exists(path) && !File.Exists(path + ".bak")) return null;
        var receipt = await AtomicJsonStore.ReadAsync<InstalledPackageReceipt>(path, token);
        LoaderStateDetector.ValidateReceipt(receipt);
        const string prefix = "bepinex-";
        if (receipt.LoaderState != LoaderState.BepInEx || receipt.IsVerified || !string.IsNullOrEmpty(receipt.BackupRoot)
            || receipt.GameId is not (GameId.Silksong or GameId.HollowKnight)
            || !receipt.PackageId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !Version.TryParse(receipt.PackageId[prefix.Length..], out var version) || version.Build < 0
            || version.Major != 5 || version.Minor != 4
            || version > Version.Parse(SilksongLoaderAdapter.RuntimeVersion)
            || receipt.SupportedBuildIds.Count != 0 || receipt.Files.Count == 0
            || receipt.Files.Any(file => file.OriginalSha256 is not null || file.BackupRelativePath is not null
                || !IsLegacyLoaderPath(file.RelativePath)))
            throw new InvalidOperationException("Only a clean externally adopted BepInEx installation can be upgraded by Thunderstore.");
        var requiredFiles = new[]
        {
            "BepInEx/core/BepInEx.dll",
            "BepInEx/core/BepInEx.Preloader.dll",
            "winhttp.dll",
            DoorstopConfigPath
        };
        if (requiredFiles.Any(required => !receipt.Files.Any(file =>
                file.RelativePath.Equals(required, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("The external BepInEx receipt is incomplete; refusing to transfer ownership.");
        foreach (var file in receipt.Files)
        {
            var source = Resolve(file.RelativePath);
            if (!File.Exists(source) || !string.Equals(await ThunderstorePackageStore.HashAsync(source, token), file.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Existing BepInEx files changed; refusing to upgrade the loader.");
            if (file.RelativePath.Equals(DoorstopVersionPath, StringComparison.OrdinalIgnoreCase))
                await ValidateDoorstopVersionAsync(source, token);
        }
        return receipt;
    }
    private async Task StageLoaderBackupAsync(string staging, ThunderstoreLoaderBackupFile backup, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = Resolve(backup.Path);
        var existingBackup = Resolve(backup.BackupPath);
        if (File.Exists(existingBackup) || Directory.Exists(existingBackup))
            throw new InvalidDataException($"An unreceipted loader backup already exists: {backup.BackupPath}");
        if (!File.Exists(source) || !string.Equals(await ThunderstorePackageStore.HashAsync(source, token), backup.Sha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Existing BepInEx file changed; refusing to transfer ownership: {backup.Path}");
        var target = Path.Combine(staging, backup.BackupPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
        if (!string.Equals(await ThunderstorePackageStore.HashAsync(target, token), backup.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Loader backup verification failed: {backup.Path}");
    }
    private async Task ValidateDoorstopVersionAsync(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > 64)
            throw new InvalidDataException("Existing .doorstop_version metadata is too large to migrate.");
        var text = await File.ReadAllTextAsync(path, token);
        if (text.Length > 64 || !Version.TryParse(text.Trim(), out var version) || version.Build < 0)
            throw new InvalidDataException("Existing .doorstop_version metadata is invalid.");
    }
    private static bool IsLegacyLoaderPath(string path) =>
        IsSafeRelativePath(path)
        && (path.StartsWith("BepInEx/core/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
            || path.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DoorstopVersionPath, StringComparison.OrdinalIgnoreCase));
    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains('\\')
        && !path.Split('/').Any(part => part is "" or "." or ".." || part.Contains(':'));
    private void ValidateOwnedPath(ThunderstoreInstalledPackage package, ThunderstoreFileReceipt file)
    {
        if (file is null || string.IsNullOrEmpty(file.Path) || file.Sha256 is null)
            throw new InvalidDataException("Invalid managed file path.");
        if (file.Path.Contains('\\') || file.Path.Split('/').Any(part => part is "" or "." or ".." || part.Contains(':')))
            throw new InvalidDataException("Invalid managed file path.");
        _ = Resolve(file.Path);
        var allowed = file.IsConfiguration && (file.Path.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase)
            || package.IsLoader && file.Path.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase));
        if (package.IsLoader && package.FullName == SilksongLoaderAdapter.PackageName)
            allowed |= file.Path.StartsWith("BepInEx/core/", StringComparison.OrdinalIgnoreCase)
                || file.Path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
                || file.Path.Equals(DoorstopConfigPath, StringComparison.OrdinalIgnoreCase)
                || file.Path.Equals(DoorstopVersionPath, StringComparison.OrdinalIgnoreCase);
        else
            allowed |= new[] { "plugins", "patchers", "monomod", "core" }.Any(route =>
                file.Path.StartsWith($"BepInEx/{route}/{package.FullName}/", StringComparison.OrdinalIgnoreCase));
        if (!allowed || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid managed file ownership.");
    }
}
