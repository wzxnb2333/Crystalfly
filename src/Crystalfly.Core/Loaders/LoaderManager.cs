using System.Security.Cryptography;
using Crystalfly.Core.Models;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Loaders;

public sealed class LoaderManager
{
    internal const string ModdingApiRoot = "hollow_knight_Data/Managed";

    private readonly string _instanceRoot;
    private readonly string _transactionRoot;
    private readonly string _receiptPath;
    private readonly string _backupRoot;
    private readonly string? _packageCacheRoot;
    private readonly HttpClient? _httpClient;

    public LoaderManager(
        string instanceRoot,
        string transactionRoot,
        string receiptPath,
        string? packageCacheRoot = null,
        HttpClient? httpClient = null)
    {
        _instanceRoot = Path.GetFullPath(instanceRoot);
        _transactionRoot = Path.GetFullPath(transactionRoot);
        _receiptPath = Path.GetFullPath(receiptPath);
        _backupRoot = Path.Combine(Path.GetDirectoryName(_receiptPath)!, "loader-backups");
        _packageCacheRoot = packageCacheRoot is null ? null : Path.GetFullPath(packageCacheRoot);
        _httpClient = httpClient;
    }

    public async Task<LoaderState> GetStateAsync(CancellationToken cancellationToken = default) =>
        (await InspectAsync(cancellationToken)).State;

    public async Task<LoaderInspection> InspectAsync(CancellationToken cancellationToken = default) =>
        await LoaderStateDetector.InspectAsync(
            _instanceRoot, await GetReceiptAsync(cancellationToken), cancellationToken);

    public async Task<InstalledPackageReceipt?> GetReceiptAsync(CancellationToken cancellationToken = default,
        Crystalfly.Core.Thunderstore.ThunderstoreInstallState? thunderstoreState = null)
    {
        var thunderstoreReceipt = thunderstoreState is null
            ? await Crystalfly.Core.Thunderstore.ThunderstoreReceiptProjection.ReadLoaderAsync(_instanceRoot, cancellationToken)
            : Crystalfly.Core.Thunderstore.ThunderstoreReceiptProjection.Loader(thunderstoreState);
        if (thunderstoreReceipt is not null) return thunderstoreReceipt;
        if (!File.Exists(_receiptPath) && !File.Exists(_receiptPath + ".bak"))
        {
            return null;
        }
        var receipt = await AtomicJsonStore.ReadAsync<InstalledPackageReceipt>(_receiptPath, cancellationToken);
        LoaderStateDetector.ValidateReceipt(receipt);
        return receipt;
    }

    public async Task<InstalledPackageReceipt> InstallFromFileAsync(
        LoaderManifest manifest,
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        if (await GetStateAsync(cancellationToken) != LoaderState.Vanilla)
        {
            throw new InvalidOperationException("Loader installation requires a vanilla instance.");
        }
        return await ApplyPackageAsync(manifest, packagePath, null, null, "install-loader", cancellationToken);
    }

    public async Task<InstalledPackageReceipt> InstallFromUriAsync(
        LoaderManifest manifest,
        CancellationToken cancellationToken = default)
        => await InstallFromUriAsync(manifest, progress: null, cancellationToken);

    public async Task<InstalledPackageReceipt> InstallFromUriAsync(
        LoaderManifest manifest,
        IProgress<PackageTransferProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        if (await GetStateAsync(cancellationToken) != LoaderState.Vanilla)
        {
            throw new InvalidOperationException("Loader installation requires a vanilla instance.");
        }
        return await ApplyPackageAsync(
            manifest, null, new Uri(manifest.DownloadUrl), null, "install-loader", cancellationToken,
            progress: progress);
    }

    public async Task<InstalledPackageReceipt> InstallLocalFromFileAsync(
        LocalLoaderPackage package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.IsVerified)
        {
            throw new InvalidDataException("Local loader packages must remain unverified.");
        }
        if (await GetStateAsync(cancellationToken) != LoaderState.Vanilla)
        {
            throw new InvalidOperationException("Local loader installation requires a vanilla instance.");
        }
        return await ApplyPackageAsync(
            package.Manifest,
            package.PackagePath,
            null,
            null,
            "install-local-loader",
            cancellationToken,
            package.LoaderState,
            isVerified: false);
    }

    public async Task<InstalledPackageReceipt> SwitchFromFileAsync(
        LoaderManifest manifest,
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        var receipt = await RequireVerifiedReceiptAsync(cancellationToken);
        return await ApplyPackageAsync(manifest, packagePath, null, receipt, "switch-loader", cancellationToken);
    }

    public async Task<InstalledPackageReceipt> SwitchFromUriAsync(
        LoaderManifest manifest,
        CancellationToken cancellationToken = default)
    {
        var receipt = await RequireVerifiedReceiptAsync(cancellationToken);
        return await ApplyPackageAsync(
            manifest, null, new Uri(manifest.DownloadUrl), receipt, "switch-loader", cancellationToken);
    }

    public async Task<InstalledPackageReceipt> RepairFromFileAsync(
        LoaderManifest manifest,
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        var receipt = await GetRepairReceiptAsync(manifest, cancellationToken);
        return await ApplyPackageAsync(manifest, packagePath, null, receipt, "repair-loader", cancellationToken);
    }

    public async Task<InstalledPackageReceipt> RepairFromUriAsync(
        LoaderManifest manifest,
        CancellationToken cancellationToken = default)
    {
        var receipt = await GetRepairReceiptAsync(manifest, cancellationToken);
        return await ApplyPackageAsync(
            manifest, null, new Uri(manifest.DownloadUrl), receipt, "repair-loader", cancellationToken);
    }
    public async Task<InstalledPackageReceipt> RecoverFromUriAsync(
        LoaderManifest manifest,
        CancellationToken cancellationToken = default)
    {
        if (await GetReceiptAsync(cancellationToken) is not null)
        {
            throw new InvalidOperationException("Loader recovery requires a missing receipt.");
        }

        var loaderState = GetLoaderState(manifest.Id);
        var inspection = await InspectAsync(cancellationToken);
        if (inspection.State != LoaderState.Drifted || !CanRecoverOrphanedLoader(loaderState))
        {
            throw new InvalidOperationException(
                "Only an orphaned loader with matching dependent files can be recovered.");
        }

        return await ApplyPackageAsync(
            manifest, null, new Uri(manifest.DownloadUrl), null, "recover-loader", cancellationToken);
    }

    public async Task<InstalledPackageReceipt> AdoptExternalAsync(CancellationToken cancellationToken = default)
    {
        if (await GetReceiptAsync(cancellationToken) is not null)
        {
            throw new InvalidOperationException("Loader adoption requires a missing receipt.");
        }

        var inspection = await InspectAsync(cancellationToken);
        var files = new List<InstalledFileReceipt>();
        string? packageId = null;
        var loaderState = inspection.State;
        if (inspection.Ownership == LoaderOwnership.External
            && inspection.State == LoaderState.BepInEx
            && !string.IsNullOrWhiteSpace(inspection.Version))
        {
            packageId = $"bepinex-{inspection.Version}";
            await AddFilesFromDirectoryAsync(
                Path.Combine(_instanceRoot, "BepInEx", "core"),
                "BepInEx/core",
                files,
                cancellationToken);
            await AddFileIfExistsAsync(
                Path.Combine(_instanceRoot, "doorstop_config.ini"),
                "doorstop_config.ini",
                files,
                cancellationToken);
            await AddFileIfExistsAsync(
                Path.Combine(_instanceRoot, "winhttp.dll"),
                "winhttp.dll",
                files,
                cancellationToken);
        }
        else if (inspection.State == LoaderState.Drifted && HasModdingApiArtifacts())
        {
            packageId = "modding-api-external";
            loaderState = LoaderState.ModdingApi;
            var managed = Path.Combine(_instanceRoot, "hollow_knight_Data", "Managed");
            await AddFileIfExistsAsync(
                Path.Combine(managed, "Assembly-CSharp.dll"),
                "hollow_knight_Data/Managed/Assembly-CSharp.dll",
                files,
                cancellationToken);
            await AddFileIfExistsAsync(
                Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"),
                "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                files,
                cancellationToken);
            if (Directory.Exists(managed))
            {
                foreach (var file in Directory.EnumerateFiles(
                    managed,
                    "MMHOOK_TeamCherry*.dll",
                    SearchOption.TopDirectoryOnly))
                {
                    files.Add(new InstalledFileReceipt
                    {
                        RelativePath = Normalize(Path.GetRelativePath(_instanceRoot, file)),
                        Sha256 = await HashFileAsync(file, cancellationToken)
                    });
                }
            }
        }

        if (packageId is null || files.Count == 0)
        {
            throw new InvalidOperationException(
                "Only an external loader that can be identified can be adopted.");
        }

        var receipt = new InstalledPackageReceipt
        {
            PackageId = packageId,
            LoaderState = loaderState,
            IsVerified = false,
            BackupRoot = string.Empty,
            Files = files
                .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        await AtomicJsonStore.WriteAsync(_receiptPath, receipt, cancellationToken);
        return receipt;
    }

    public async Task UninstallAsync(CancellationToken cancellationToken = default)
    {
        var receipt = await RequireVerifiedReceiptAsync(cancellationToken);
        EnsureRollbackMetadata(receipt);
        EnsureNoDependentFiles(receipt);
        var targetRoot = GetCommonDirectory(_instanceRoot, Path.GetDirectoryName(_receiptPath)!);
        using var workspace = CreateStateWorkspace(targetRoot, ".crystalfly-loader-uninstall-");
        var staging = workspace.CreateDirectory("staging");
        var stagedInstanceRoot = ResolveAtOrUnderRoot(
            staging,
            Normalize(Path.GetRelativePath(targetRoot, _instanceRoot)));
        var removals = (await RestoreOriginalsAsync(receipt, stagedInstanceRoot, cancellationToken))
            .Select(path => Normalize(Path.GetRelativePath(
                targetRoot,
                ResolveUnderRoot(_instanceRoot, path))))
            .ToList();
        AddStateRemovals(receipt, targetRoot, removals);
        await FileTransaction.ReplaceDirectoryAsync(
            staging, targetRoot, _transactionRoot, "uninstall-loader", removals, cancellationToken);
        DeleteDirectory(receipt.BackupRoot);
        RemoveEmptyLoaderDirectories();
        if (await GetStateAsync(cancellationToken) != LoaderState.Vanilla)
        {
            throw new InvalidOperationException(
                "Loader uninstall requires manual cleanup because unmanaged loader files remain.");
        }
    }

    private async Task<InstalledPackageReceipt> ApplyPackageAsync(
        LoaderManifest manifest,
        string? packagePath,
        Uri? packageUri,
        InstalledPackageReceipt? previousReceipt,
        string operation,
        CancellationToken cancellationToken,
        LoaderState? loaderStateOverride = null,
        bool isVerified = true,
        IProgress<PackageTransferProgress>? progress = null)
    {
        var targetGame = GameDefinition.Detect(_instanceRoot);
        if (targetGame is not null && targetGame.Id != manifest.GameId)
            throw new InvalidDataException("Loader package belongs to another game.");
        if (targetGame?.Id == GameId.Silksong)
            throw new InvalidDataException("Use the approved Silksong Thunderstore loader adapter.");
        var size = manifest.SizeBytes;
        if (previousReceipt is not null)
        {
            EnsureRollbackMetadata(previousReceipt);
        }
        var loaderState = loaderStateOverride ?? GetLoaderState(manifest.Id);
        if (loaderState is not (LoaderState.ModdingApi or LoaderState.BepInEx))
        {
            throw new InvalidDataException("Loader state must be ModdingApi or BepInEx.");
        }
        using var workspace = new TemporaryDirectory(_transactionRoot, ".loader-install-");
        var extracted = workspace.CreateDirectory("extracted");
        var packageTransactions = workspace.CreateDirectory("package-transactions");
        if (packagePath is not null)
        {
            await PackageInstaller.InstallFromFileAsync(
                packagePath, extracted, packageTransactions, size, manifest.Sha256, cancellationToken);
        }
        else if (packageUri is not null)
        {
            await PackageInstaller.InstallFromUriAsync(
                packageUri, extracted, packageTransactions, size, manifest.Sha256,
                _packageCacheRoot, _httpClient,
                progress,
                cancellationToken: cancellationToken);
        }
        else
        {
            throw new ArgumentException("A loader package path or URI is required.");
        }

        var packageStaging = workspace.CreateDirectory("staging");
        var prefix = loaderState == LoaderState.ModdingApi
            ? ModdingApiRoot
            : string.Empty;
        var packageContentRoot = GetPackageContentRoot(extracted, loaderState);
        CopyTree(packageContentRoot, ResolveAtOrUnderRoot(packageStaging, prefix));
        var stagedFiles = Directory.EnumerateFiles(packageStaging, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => Normalize(Path.GetRelativePath(packageStaging, path)),
                StringComparer.OrdinalIgnoreCase);
        if (stagedFiles.Count == 0)
        {
            throw new InvalidDataException("Loader package does not contain files.");
        }

        var newBackupRoot = Path.Combine(_backupRoot, Guid.NewGuid().ToString("N"));
        EnsureBackupRoot(newBackupRoot);
        var targetRoot = GetCommonDirectory(_instanceRoot, Path.GetDirectoryName(_receiptPath)!);
        using var stateWorkspace = CreateStateWorkspace(targetRoot, ".crystalfly-loader-state-");
        var stateStaging = stateWorkspace.CreateDirectory("staging");
        var stagedInstanceRoot = ResolveAtOrUnderRoot(
            stateStaging,
            Normalize(Path.GetRelativePath(targetRoot, _instanceRoot)));
        CopyTree(packageStaging, stagedInstanceRoot);
        var stagedBackupRoot = ResolveAtOrUnderRoot(
            stateStaging,
            Normalize(Path.GetRelativePath(targetRoot, newBackupRoot)));
        var newFiles = await BuildReceiptFilesAsync(
            stagedFiles, previousReceipt, stagedBackupRoot, cancellationToken);
        List<string> removals = previousReceipt is null
            ? []
            : (await RestoreOriginalsAsync(previousReceipt, stagedInstanceRoot, cancellationToken, stagedFiles))
                .Select(path => Normalize(Path.GetRelativePath(
                    targetRoot,
                    ResolveUnderRoot(_instanceRoot, path))))
                .ToList();
        if (previousReceipt is not null)
        {
            AddBackupRemovals(previousReceipt, targetRoot, removals);
        }
        AddObsoleteLoaderDirectoryRemovals(loaderState, targetRoot, removals);

        var receipt = new InstalledPackageReceipt
        {
            GameId = manifest.GameId,
            PackageId = manifest.Id,
            LoaderState = loaderState,
            IsVerified = isVerified,
            SupportedBuildIds = manifest.SupportedBuildIds,
            BackupRoot = newBackupRoot,
            Files = newFiles
        };
        var stagedReceipt = ResolveAtOrUnderRoot(
            stateStaging,
            Normalize(Path.GetRelativePath(targetRoot, _receiptPath)));
        await AtomicJsonStore.WriteAsync(stagedReceipt, receipt, cancellationToken);
        File.Copy(stagedReceipt, stagedReceipt + ".bak", overwrite: false);
        await FileTransaction.ReplaceDirectoryAsync(
            stateStaging, targetRoot, _transactionRoot, operation, removals, cancellationToken);
        if (previousReceipt is not null
            && !PathEquals(previousReceipt.BackupRoot, newBackupRoot))
        {
            DeleteDirectory(previousReceipt.BackupRoot);
        }
        return receipt;
    }

    private async Task<IReadOnlyList<InstalledFileReceipt>> BuildReceiptFilesAsync(
        IReadOnlyDictionary<string, string> stagedFiles,
        InstalledPackageReceipt? previousReceipt,
        string stagedBackupRoot,
        CancellationToken cancellationToken)
    {
        var previous = previousReceipt?.Files.ToDictionary(
            file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, InstalledFileReceipt>(StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledFileReceipt>(stagedFiles.Count);
        foreach (var staged in stagedFiles)
        {
            var appliedHash = await HashFileAsync(staged.Value, cancellationToken);
            string? originalHash;
            string? backupRelativePath;
            if (previous.TryGetValue(staged.Key, out var old))
            {
                originalHash = old.OriginalSha256;
                backupRelativePath = old.BackupRelativePath;
                if (backupRelativePath is not null)
                {
                    await CopyOriginalAsync(
                        ResolveBackup(previousReceipt!, backupRelativePath),
                        ResolveUnderRoot(stagedBackupRoot, backupRelativePath),
                        originalHash!, backupRelativePath, cancellationToken);
                }
            }
            else
            {
                var targetPath = ResolveUnderRoot(_instanceRoot, staged.Key);
                if (File.Exists(targetPath))
                {
                    originalHash = await HashFileAsync(targetPath, cancellationToken);
                    backupRelativePath = staged.Key;
                    await CopyOriginalAsync(targetPath, ResolveUnderRoot(stagedBackupRoot, backupRelativePath),
                        originalHash, backupRelativePath, cancellationToken);
                }
                else
                {
                    originalHash = null;
                    backupRelativePath = null;
                }
            }
            result.Add(new InstalledFileReceipt
            {
                RelativePath = staged.Key,
                Sha256 = appliedHash,
                OriginalSha256 = originalHash,
                BackupRelativePath = backupRelativePath
            });
        }
        return result;
    }

    private static async Task CopyOriginalAsync(
        string source, string target, string expectedHash, string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CopyFile(source, target);
        // Verify the staged bytes before the transaction replaces or retires the only rollback copy.
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedHash, await HashFileAsync(target, cancellationToken)))
        {
            throw new InvalidDataException($"Loader backup SHA-256 mismatch: '{relativePath}'.");
        }
    }

    private async Task<IReadOnlyList<string>> RestoreOriginalsAsync(
        InstalledPackageReceipt receipt,
        string stagingRoot,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? replacementFiles = null)
    {
        var removals = new List<string>();
        foreach (var file in receipt.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (replacementFiles?.ContainsKey(file.RelativePath) == true)
            {
                continue;
            }
            if (file.BackupRelativePath is not null)
            {
                await CopyOriginalAsync(
                    ResolveBackup(receipt, file.BackupRelativePath),
                    ResolveUnderRoot(stagingRoot, file.RelativePath),
                    file.OriginalSha256!, file.RelativePath, cancellationToken);
            }
            else if (replacementFiles is null || File.Exists(ResolveUnderRoot(_instanceRoot, file.RelativePath)))
            {
                removals.Add(file.RelativePath);
            }
        }
        return removals;
    }

    private async Task<InstalledPackageReceipt> RequireVerifiedReceiptAsync(CancellationToken cancellationToken)
    {
        var receipt = await GetReceiptAsync(cancellationToken)
            ?? throw new InvalidOperationException("There is no installed loader receipt.");
        var state = await LoaderStateDetector.DetectAsync(_instanceRoot, receipt, cancellationToken);
        if (state != receipt.LoaderState)
        {
            throw new InvalidOperationException($"Loader files are {state}; repair the instance before changing them.");
        }
        return receipt;
    }

    private async Task<InstalledPackageReceipt> GetRepairReceiptAsync(
        LoaderManifest manifest,
        CancellationToken cancellationToken)
    {
        var receipt = await GetReceiptAsync(cancellationToken)
            ?? throw new InvalidOperationException("There is no loader receipt to repair.");
        var state = await LoaderStateDetector.DetectAsync(_instanceRoot, receipt, cancellationToken);
        if (state == LoaderState.Conflict || !string.Equals(receipt.PackageId, manifest.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only the receipted loader can be repaired, and conflicts must be resolved first.");
        }
        return receipt;
    }

    private void EnsureNoDependentFiles(InstalledPackageReceipt receipt)
    {
        // Same-family extras do not make the installed receipt drift, but would leave a
        // non-vanilla instance after the transaction has already discarded that receipt.
        var owned = receipt.Files.Select(file => Normalize(file.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var managed = Path.Combine(_instanceRoot, ModdingApiRoot);
        var isBepInEx = receipt.LoaderState == LoaderState.BepInEx;
        var markers = isBepInEx
            ? new[] { Path.Combine(_instanceRoot, "doorstop_config.ini"), Path.Combine(_instanceRoot, "winhttp.dll") }
            : Directory.EnumerateFiles(managed, "MMHOOK_TeamCherry*.dll", SearchOption.TopDirectoryOnly)
                .Append(Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"));
        foreach (var marker in markers.Where(File.Exists))
        {
            EnsureOwned(marker);
        }
        var roots = isBepInEx
            ? new[]
            {
                Path.Combine(_instanceRoot, "BepInEx", "core"),
                Path.Combine(_instanceRoot, "BepInEx", "plugins"),
                Path.Combine(_instanceRoot, "BepInEx", "patchers")
            }
            : new[] { Path.Combine(managed, "Mods") };
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"Remove loader-dependent files before changing the loader: '{Normalize(Path.GetRelativePath(_instanceRoot, root))}'.");
            }
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                EnsureOwned(file);
            }
        }

        void EnsureOwned(string file)
        {
            var relative = Normalize(Path.GetRelativePath(_instanceRoot, file));
            if (!owned.Contains(relative))
            {
                throw new InvalidOperationException(
                    $"Remove loader-dependent files before changing the loader: '{relative}'.");
            }
        }
    }

    private bool CanRecoverOrphanedLoader(LoaderState loaderState)
    {
        if (loaderState == LoaderState.BepInEx)
        {
            var root = Path.Combine(_instanceRoot, "BepInEx");
            return !File.Exists(Path.Combine(root, "core", "BepInEx.dll"))
                && !HasFiles(Path.Combine(root, "core"))
                && !File.Exists(Path.Combine(_instanceRoot, "doorstop_config.ini"))
                && !File.Exists(Path.Combine(_instanceRoot, "winhttp.dll"))
                && (HasFiles(Path.Combine(root, "plugins"))
                    || HasFiles(Path.Combine(root, "patchers")));
        }

        var managed = Path.Combine(_instanceRoot, "hollow_knight_Data", "Managed");
        return !File.Exists(Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"))
            && (!Directory.Exists(managed)
                || !Directory.EnumerateFiles(
                    managed,
                    "MMHOOK_TeamCherry*.dll",
                    SearchOption.TopDirectoryOnly).Any())
            && HasFiles(Path.Combine(managed, "Mods"));
    }

    private static bool HasFiles(string path) =>
        Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();

    private bool HasModdingApiArtifacts()
    {
        var managed = Path.Combine(_instanceRoot, "hollow_knight_Data", "Managed");
        return File.Exists(Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"))
            || (Directory.Exists(managed) && Directory.EnumerateFiles(
                managed,
                "MMHOOK_TeamCherry*.dll",
                SearchOption.TopDirectoryOnly).Any());
    }

    private async Task AddFileIfExistsAsync(
        string path,
        string relativePath,
        ICollection<InstalledFileReceipt> files,
        CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            files.Add(new InstalledFileReceipt
            {
                RelativePath = relativePath,
                Sha256 = await HashFileAsync(path, cancellationToken)
            });
        }
    }

    private async Task AddFilesFromDirectoryAsync(
        string directory,
        string relativeRoot,
        ICollection<InstalledFileReceipt> files,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            files.Add(new InstalledFileReceipt
            {
                RelativePath = Normalize(Path.Combine(relativeRoot, Path.GetRelativePath(directory, file))),
                Sha256 = await HashFileAsync(file, cancellationToken)
            });
        }
    }

    private string ResolveBackup(InstalledPackageReceipt receipt, string relativePath)
    {
        EnsureBackupRoot(receipt.BackupRoot);
        var path = ResolveUnderRoot(receipt.BackupRoot, relativePath);
        if (!File.Exists(path))
        {
            throw new InvalidDataException($"Loader backup is missing: '{relativePath}'.");
        }
        return path;
    }

    private void AddStateRemovals(
        InstalledPackageReceipt receipt,
        string targetRoot,
        ICollection<string> removals)
    {
        if (File.Exists(_receiptPath))
        {
            removals.Add(Normalize(Path.GetRelativePath(targetRoot, _receiptPath)));
        }
        if (File.Exists(_receiptPath + ".bak"))
        {
            removals.Add(Normalize(Path.GetRelativePath(targetRoot, _receiptPath + ".bak")));
        }
        AddBackupRemovals(receipt, targetRoot, removals);
    }

    private void AddBackupRemovals(
        InstalledPackageReceipt receipt,
        string targetRoot,
        ICollection<string> removals)
    {
        EnsureBackupRoot(receipt.BackupRoot);
        if (!Directory.Exists(receipt.BackupRoot))
        {
            return;
        }
        foreach (var path in Directory.EnumerateFiles(receipt.BackupRoot, "*", SearchOption.AllDirectories))
        {
            removals.Add(Normalize(Path.GetRelativePath(targetRoot, path)));
        }
    }

    private TemporaryDirectory CreateStateWorkspace(string targetRoot, string prefix)
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        if (IsAtOrUnder(temporaryRoot, targetRoot))
        {
            throw new InvalidOperationException(
                "The system temporary directory must be outside the loader state transaction root.");
        }
        return new TemporaryDirectory(temporaryRoot, prefix);
    }

    private void EnsureRollbackMetadata(InstalledPackageReceipt receipt)
    {
        if (string.IsNullOrWhiteSpace(receipt.BackupRoot))
        {
            throw new InvalidOperationException("This loader has no rollback metadata; its original files cannot be restored.");
        }
        EnsureBackupRoot(receipt.BackupRoot);
        foreach (var file in receipt.Files)
        {
            if ((file.OriginalSha256 is null) != (file.BackupRelativePath is null))
            {
                throw new InvalidDataException($"Incomplete loader backup metadata: '{file.RelativePath}'.");
            }
        }
    }

    private void EnsureBackupRoot(string path)
    {
        var fullRoot = Path.GetFullPath(_backupRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Loader receipt backup path escapes the state directory.");
        }
    }

    private void RemoveEmptyLoaderDirectories()
    {
        RemoveEmptyTree(Path.Combine(_instanceRoot, "BepInEx"));
        RemoveEmptyTree(Path.Combine(_instanceRoot, "hollow_knight_Data", "Managed", "Mods"));
    }

    private void AddObsoleteLoaderDirectoryRemovals(
        LoaderState installedState,
        string targetRoot,
        ICollection<string> removals)
    {
        var obsolete = installedState == LoaderState.BepInEx
            ? Path.Combine(_instanceRoot, "hollow_knight_Data", "Managed", "Mods")
            : Path.Combine(_instanceRoot, "BepInEx");
        if (!Directory.Exists(obsolete)
            || (File.GetAttributes(obsolete) & FileAttributes.ReparsePoint) != 0)
        {
            return;
        }

        var removalSet = removals.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(obsolete);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            directories.Add(Normalize(Path.GetRelativePath(targetRoot, directory)));
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    continue;
                }
                if (!removalSet.Contains(Normalize(Path.GetRelativePath(targetRoot, path))))
                {
                    return;
                }
            }
        }

        foreach (var directory in directories)
        {
            removals.Add(directory);
        }
    }

    private static void RemoveEmptyTree(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .OrderByDescending(path => path.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        if (!Directory.EnumerateFileSystemEntries(root).Any())
        {
            Directory.Delete(root);
        }
    }

    private static LoaderState GetLoaderState(string id) =>
        id.StartsWith("modding-api-", StringComparison.OrdinalIgnoreCase)
            ? LoaderState.ModdingApi
            : id.StartsWith("bepinex-", StringComparison.OrdinalIgnoreCase)
                ? LoaderState.BepInEx
                : throw new InvalidDataException($"Unknown loader family: '{id}'.");

    private static string GetPackageContentRoot(string extractedRoot, LoaderState loaderState)
    {
        if (loaderState != LoaderState.ModdingApi)
        {
            return extractedRoot;
        }

        var managedRoot = Path.Combine(extractedRoot, ModdingApiRoot);
        return Directory.Exists(managedRoot) ? managedRoot : extractedRoot;
    }

    private static void CopyTree(string sourceRoot, string targetRoot)
    {
        Directory.CreateDirectory(targetRoot);
        foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(targetRoot, Path.GetRelativePath(sourceRoot, directory)));
        }
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            CopyFile(file, Path.Combine(targetRoot, Path.GetRelativePath(sourceRoot, file)));
        }
    }

    private static void CopyFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: false);
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (relativePath.Length == 0)
        {
            return fullRoot;
        }
        var path = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes its root: '{relativePath}'.");
        }
        return path;
    }

    private static string ResolveAtOrUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!PathEquals(path, fullRoot)
            && !path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes its root: '{relativePath}'.");
        }
        return path;
    }

    private static string GetCommonDirectory(string left, string right)
    {
        var leftPath = Path.GetFullPath(left);
        var rightPath = Path.GetFullPath(right);
        if (!string.Equals(Path.GetPathRoot(leftPath), Path.GetPathRoot(rightPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Instance files and loader receipts must be stored on the same volume.");
        }

        var candidate = new DirectoryInfo(leftPath);
        while (candidate.Parent is not null && !IsAtOrUnder(rightPath, candidate.FullName))
        {
            candidate = candidate.Parent;
        }
        if (!IsAtOrUnder(rightPath, candidate.FullName)
            || PathEquals(candidate.FullName, Path.GetPathRoot(candidate.FullName)!))
        {
            throw new InvalidOperationException(
                "Instance files and loader receipts must share a directory below the volume root.");
        }
        return candidate.FullName;
    }

    private static bool IsAtOrUnder(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return PathEquals(fullPath, fullRoot)
            || fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory(string root, string prefix)
        {
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, $"{prefix}{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateDirectory(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose() => DeleteDirectory(Path);
    }
}
