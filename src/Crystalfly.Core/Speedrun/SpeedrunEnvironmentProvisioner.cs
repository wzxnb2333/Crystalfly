using System.IO.Compression;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Speedrun;

public sealed record SpeedrunReinstall(string InstanceId, RuntimePatchesConfiguration Configuration);

public readonly record struct SpeedrunAssetProgress(int Index, int Total, string Name);

public sealed record SpeedrunProvisioningRequest
{
    public required GameCatalog Catalog { get; init; }

    public required string TemplateId { get; init; }

    public required string InstanceRoot { get; init; }

    public required string TransactionRoot { get; init; }

    public required string PackageCacheRoot { get; init; }

    public SpeedrunSaveStatesMode SaveStatesMode { get; init; }

    public SpeedrunReinstall? Reinstall { get; init; }

    public IReadOnlyDictionary<string, string> LocalPackagePaths { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public int? LoadNormaliserSeconds { get; init; }

    public HttpClient? HttpClient { get; init; }
}

public sealed class SpeedrunRecoveryRequiredException(string message, Exception innerException)
    : IOException(message, innerException);

public sealed class SpeedrunEnvironmentProvisioner
{
    public static async Task<bool> RequiresManualRecoveryAsync(
        string transactionRoot,
        string instanceRoot,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var recoveries = await FileTransaction.RecoverPendingAsync(
                transactionRoot,
                cancellationToken);
            return recoveries.Any(recovery => recovery.State == TransactionState.NeedsAttention
                && PathEquals(recovery.RootPath, instanceRoot));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return true;
        }
    }

    public async Task<TransactionJournal> ProvisionAsync(
        SpeedrunProvisioningRequest request,
        CancellationToken cancellationToken = default,
        IProgress<SpeedrunAssetProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var template = SingleById(request.Catalog.SpeedrunTemplates, request.TemplateId, "speedrun template");
        var manifest = SingleById(
            request.Catalog.SpeedrunFileManifests,
            RuntimePatchesPolicy.GetFileManifestId(
                template.BuildId,
                request.SaveStatesMode,
                template.FileManifestId),
            "speedrun file manifest");
        ValidateTemplate(template, manifest, request.LoadNormaliserSeconds);

        var instanceRoot = Path.TrimEndingDirectorySeparator(ExistingDirectory(request.InstanceRoot, nameof(request.InstanceRoot)));
        var transactionRoot = Path.GetFullPath(request.TransactionRoot);
        var cacheRoot = Path.GetFullPath(request.PackageCacheRoot);
        Directory.CreateDirectory(transactionRoot);
        Directory.CreateDirectory(cacheRoot);
        // Mode switches replace the game DLL and the profile under .crystalfly together.
        // Stage outside their common parent so FileTransaction can journal both trees.
        var targetRoot = request.Reinstall is null ? instanceRoot : Path.GetDirectoryName(instanceRoot)
            ?? throw new InvalidDataException("A speedrun instance must have a parent library.");
        var workspace = request.Reinstall is null
            ? Path.Combine(transactionRoot, $".speedrun-{Guid.NewGuid():N}")
            : Directory.CreateTempSubdirectory("Crystalfly-speedrun-").FullName;
        var staging = Path.Combine(workspace, "staging");
        try
        {
            var gameStage = request.Reinstall is null ? staging :
                InstanceDirectory.ResolveUnderRoot(staging, Path.GetFileName(instanceRoot));
            Directory.CreateDirectory(gameStage);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var requiredAssets = RuntimePatchesPolicy.GetRequiredAssetIds(
                template.BuildId, template.RequiredAssetIds, request.SaveStatesMode);
            for (var i = 0; i < requiredAssets.Count; i++)
            {
                var assetId = requiredAssets[i];
                cancellationToken.ThrowIfCancellationRequested();
                var asset = SingleById(request.Catalog.SpeedrunAssets, assetId, "speedrun asset");
                if (!asset.SupportedBuildIds.Contains(template.BuildId, StringComparer.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Speedrun asset '{asset.Id}' does not support build '{template.BuildId}'.");
                }
                var rules = manifest.Files.Where(rule =>
                    string.Equals(rule.AssetId, asset.Id, StringComparison.Ordinal)).ToArray();
                if (rules.Length == 0)
                {
                    throw new InvalidDataException(
                        $"Speedrun file manifest has no targets for required asset '{asset.Id}'.");
                }
                if (rules.Any(rule => !string.Equals(rule.AssetVersion, asset.Version, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException(
                        $"Speedrun file manifest version does not match asset '{asset.Id}'.");
                }

                progress?.Report(new(i + 1, requiredAssets.Count, asset.Name));
                string packagePath = await AcquireAsync(
                    asset,
                    request,
                    transactionRoot,
                    cacheRoot,
                    cancellationToken);
                foreach (var rule in rules)
                {
                    string relativePath = NormalizeRelativePath(instanceRoot, rule.RelativePath);
                    if (!targets.Add(relativePath))
                    {
                        throw new InvalidDataException($"Duplicate speedrun target: '{relativePath}'.");
                    }
                    string target = ResolveUnderRoot(gameStage, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await CopyAssetAsync(
                        asset,
                        template.BuildId,
                        request.SaveStatesMode,
                        rule.Sha256,
                        packagePath,
                        target,
                        cancellationToken);
                }
            }

            if (request.Reinstall is { } reinstall)
                await StageReinstallAsync(instanceRoot, gameStage, template, request.SaveStatesMode, reinstall, cancellationToken);

            try
            {
                return await FileTransaction.ApplyDirectoryAsync(
                    staging,
                    targetRoot,
                    transactionRoot,
                    "provision-speedrun-environment",
                    cancellationToken);
            }
            catch (Exception failure)
            {
                await ThrowIfRecoveryRequiredAsync(
                    transactionRoot,
                    targetRoot,
                    failure);
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    private static async Task StageReinstallAsync(string instanceRoot, string gameStage,
        SpeedrunTemplate template, SpeedrunSaveStatesMode mode, SpeedrunReinstall reinstall, CancellationToken token)
    {
        var current = await InstanceSidecar.LoadStoredAsync(instanceRoot, token);
        if (current is not { GameId: GameId.HollowKnight, Purpose: InstancePurpose.OfficialSpeedrun }
            || current.Id != reinstall.InstanceId || !PathEquals(current.RootPath, instanceRoot)
            || current.BuildId != template.BuildId || !RuntimePatchesPolicy.IsCurrentTemplate(current.SpeedrunTemplateId)
            || OfficialSpeedrunTemplatePolicy.GetViolation(template, mode) is not null)
            throw new InvalidDataException("The selected speedrun instance no longer matches its template.");

        var metadata = InstanceSidecar.GetMetadataPath(gameStage, current.Id);
        await AtomicJsonStore.WriteAsync(metadata + ".bak", current, token);
        await AtomicJsonStore.WriteAsync(metadata, current with
        {
            SpeedrunTemplateId = template.Id,
            SpeedrunRulesRevision = template.RulesRevision,
            SpeedrunSaveStatesMode = mode
        }, token);

        static string ConfigPath(string metadataPath) =>
            Path.Combine(Path.GetDirectoryName(metadataPath)!, "local-low", RuntimePatchesConfiguration.FileName);

        var live = ConfigPath(InstanceSidecar.GetMetadataPath(instanceRoot, current.Id));
        var staged = ConfigPath(metadata);
        InstanceDirectory.RejectReparseAncestors(live);
        if (File.Exists(live))
        {
            try
            {
                var previous = await RuntimePatchesConfiguration.ReadCurrentAsync(live, token);
                await RuntimePatchesConfiguration.WriteAsync(staged + ".bak", previous, token);
            }
            catch (InvalidDataException)
            {
                // A reinstall can repair a corrupt primary. Keep any existing good backup.
            }
        }
        await RuntimePatchesConfiguration.WriteAsync(staged,
            RuntimePatchesPolicy.Normalize(current.BuildId, mode, reinstall.Configuration), token);
    }

    private static async Task ThrowIfRecoveryRequiredAsync(
        string transactionRoot,
        string instanceRoot,
        Exception failure)
    {
        if (await RequiresManualRecoveryAsync(
            transactionRoot,
            instanceRoot,
            CancellationToken.None))
        {
            throw new SpeedrunRecoveryRequiredException(
                "Speedrun deployment needs manual recovery; preserve the instance and transaction journal.",
                failure);
        }
    }

    private static async Task<string> AcquireAsync(
        SpeedrunAsset asset,
        SpeedrunProvisioningRequest request,
        string transactionRoot,
        string cacheRoot,
        CancellationToken cancellationToken)
    {
        if (request.LocalPackagePaths.TryGetValue(asset.Id, out string? localPath))
        {
            return await PackageInstaller.AcquireVerifiedFileFromFileAsync(
                localPath,
                transactionRoot,
                asset.SizeBytes,
                asset.Sha256,
                cacheRoot,
                cancellationToken);
        }
        return await PackageInstaller.AcquireVerifiedFileFromUriAsync(
            new Uri(asset.DownloadUrl),
            transactionRoot,
            asset.SizeBytes,
            asset.Sha256,
            cacheRoot,
            request.HttpClient,
            cancellationToken: cancellationToken);
    }

    private static async Task CopyAssetAsync(
        SpeedrunAsset asset,
        string buildId,
        SpeedrunSaveStatesMode saveStatesMode,
        string expectedSha256,
        string packagePath,
        string targetPath,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                asset.Id,
                RuntimePatchesPolicy.GetAssetId(buildId, saveStatesMode),
                StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported speedrun asset: '{asset.Id}'.");
        }

        if (asset.DownloadUrl.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            await using Stream source = new FileStream(
                packagePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var destination = new FileStream(
                targetPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await source.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }
        else
        {
            using var archive = ZipFile.OpenRead(packagePath);
            string? expectedEntryPath = asset.ArchiveEntryPath?.Replace('\\', '/');
            var entries = archive.Entries.Where(entry =>
                string.Equals(Path.GetFileName(entry.FullName), "Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (entries.Length != 1 || entries[0].Length <= 0)
            {
                throw new InvalidDataException(
                    "RuntimePatches package must contain exactly one Assembly-CSharp.dll entry.");
            }
            if (expectedEntryPath is not null
                ? !string.Equals(entries[0].FullName.Replace('\\', '/'), expectedEntryPath, StringComparison.Ordinal)
                : !string.Equals(entries[0].FullName.Replace('\\', '/'), "Assembly-CSharp.dll", StringComparison.Ordinal))
            {
                throw new InvalidDataException("RuntimePatches Assembly-CSharp.dll must be at the archive root.");
            }

            await using Stream source = entries[0].Open();
            await using var destination = new FileStream(
                targetPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await source.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }

        await using FileStream written = new(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(
            written,
            cancellationToken));
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("RuntimePatches DLL SHA-256 does not match the manifest.");
        }
    }

    private static void ValidateTemplate(
        SpeedrunTemplate template,
        SpeedrunFileManifest manifest,
        int? loadNormaliserSeconds)
    {
        if (!string.Equals(template.BuildId, manifest.BuildId, StringComparison.Ordinal)
            || !string.Equals(template.RulesRevision, manifest.RulesRevision, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Speedrun template and file manifest do not match.");
        }
        if (loadNormaliserSeconds is not null)
        {
            throw new InvalidDataException("RuntimePatches templates do not support LoadNormaliser.");
        }
    }

    private static T SingleById<T>(IEnumerable<T> items, string id, string description)
        where T : class
    {
        var matches = items.Where(item => string.Equals(
            item switch
            {
                SpeedrunTemplate template => template.Id,
                SpeedrunAsset asset => asset.Id,
                SpeedrunFileManifest manifest => manifest.Id,
                _ => throw new InvalidOperationException($"Unsupported catalog type: {typeof(T).Name}.")
            },
            id,
            StringComparison.Ordinal)).ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new InvalidDataException(
                $"Catalog must contain exactly one {description} with ID '{id}'.");
    }

    private static string ExistingDirectory(string path, string parameterName)
    {
        string fullPath = Path.GetFullPath(path);
        return Directory.Exists(fullPath)
            ? fullPath
            : throw new DirectoryNotFoundException($"{parameterName} does not exist: '{fullPath}'.");
    }

    private static string NormalizeRelativePath(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathFullyQualified(relativePath) || relativePath.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Speedrun target must be relative: '{relativePath}'.");
        }
        string fullPath = ResolveUnderRoot(root, relativePath.Replace('\\', '/'));
        return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        string fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(
            fullRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes its root: '{relativePath}'.");
        }
        return fullPath;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
