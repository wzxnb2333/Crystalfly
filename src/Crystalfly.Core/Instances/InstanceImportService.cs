using System.Collections.Concurrent;
using System.Text.Json;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Instances;

public static class InstanceImportService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> discoveryGates = new(StringComparer.OrdinalIgnoreCase);

    public static Task<IReadOnlyList<InstanceRecord>> DiscoverAsync(
        string versionRoot,
        GameCatalog catalog,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(versionRoot, catalog, gameId: null, cancellationToken);

    public static async Task<IReadOnlyList<InstanceRecord>> DiscoverAsync(
        string versionRoot,
        GameCatalog catalog,
        GameId? gameId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionRoot));
        var gate = discoveryGates.GetOrAdd(root, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await DiscoverCoreAsync(root, catalog, gameId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<IReadOnlyList<InstanceRecord>> DiscoverCoreAsync(
        string versionRoot, GameCatalog catalog, GameId? gameId, CancellationToken cancellationToken)
    {
        var scannedPaths = VersionDirectoryScanner.Scan(versionRoot).ToArray();
        var inspected = new ScannedInstance[scannedPaths.Length];
        var parallelism = Math.Clamp(Environment.ProcessorCount, 2, 4);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, scannedPaths.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            },
            async (index, token) =>
            {
                var path = scannedPaths[index];
                inspected[index] = await InspectCandidateAsync(path, catalog, gameId, token);
            });

        var instances = new List<InstanceRecord>(scannedPaths.Length);
        var issues = new List<InstanceDiscoveryIssue>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < inspected.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = inspected[i];
            if (item.Skipped)
            {
                continue;
            }
            if (item.Error is not null)
            {
                issues.Add(new InstanceDiscoveryIssue(item.Path, item.Error));
                continue;
            }

            try
            {
                var existing = item.Sidecar;
                if (existing is null)
                {
                    existing = await RecreateFromMarkerAsync(
                        item.Path, catalog, item.Fingerprint, item.DeclaredVersion, cancellationToken);
                }
                else if (identities.Contains(existing.Id)
                    || await HasDifferentOwnerAsync(existing, item.Path, cancellationToken))
                {
                    existing = await RegisterAsync(
                        item.Path, instanceId: null, catalog, item.Fingerprint, item.DeclaredVersion, cancellationToken);
                }
                else
                {
                    existing = await RefreshBuildIdentityAsync(
                        existing with { RootPath = item.Path },
                        catalog,
                        item.DetectedGameId,
                        item.Fingerprint,
                        item.DeclaredVersion,
                        cancellationToken);
                }
                instances.Add(existing);
                identities.Add(existing.Id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentException or JsonException)
            {
                issues.Add(new InstanceDiscoveryIssue(item.Path, exception));
            }
        }
        return new InstanceDiscoveryResult(instances, issues);
    }

    private static async Task<ScannedInstance> InspectCandidateAsync(
        string path, GameCatalog catalog, GameId? gameId, CancellationToken cancellationToken)
    {
        try
        {
            InstanceDirectory.RejectReparseAncestors(path);
            var detected = GameDefinition.Detect(path)?.Id;
            if (gameId is not null && detected != gameId)
            {
                return ScannedInstance.Skip(path);
            }
            if (!GameDirectoryIntegrityChecker.Inspect(path).IsValid)
            {
                return ScannedInstance.Skip(path);
            }

            var sidecar = await InstanceSidecar.LoadStoredAsync(path, cancellationToken);
            var effectiveGameId = detected ?? sidecar?.GameId ?? GameId.HollowKnight;
            var declaredVersion = BuildFingerprintService.ReadDeclaredVersion(path, effectiveGameId);
            BuildFingerprint? fingerprint = null;
            if (sidecar is null || catalog.Builds.Count > 0)
            {
                fingerprint = await BuildFingerprintService.CalculateAsync(path, effectiveGameId, cancellationToken);
            }
            return new ScannedInstance(path, false, sidecar, detected, fingerprint, declaredVersion, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or JsonException)
        {
            return new ScannedInstance(path, false, null, null, null, null, exception);
        }
    }

    internal static async Task<bool> HasDifferentOwnerAsync(
        InstanceRecord record,
        string scannedPath,
        CancellationToken cancellationToken)
    {
        var recordedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.RootPath));
        if (string.Equals(recordedPath, scannedPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(recordedPath), Path.GetDirectoryName(scannedPath), StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(recordedPath))
        {
            return false;
        }
        return string.Equals(
            await InstanceSidecar.ReadMarkerInstanceIdAsync(recordedPath, cancellationToken),
            record.Id,
            StringComparison.Ordinal);
    }

    private static async Task<InstanceRecord> RecreateFromMarkerAsync(
        string path,
        GameCatalog catalog,
        BuildFingerprint? fingerprint,
        string? declaredVersion,
        CancellationToken cancellationToken)
    {
        string? instanceId;
        try
        {
            instanceId = await InstanceSidecar.ReadMarkerInstanceIdAsync(path, cancellationToken);
        }
        catch (JsonException)
        {
            instanceId = null;
        }
        return await RegisterAsync(path, instanceId, catalog, fingerprint, declaredVersion, cancellationToken);
    }

    private static async Task<InstanceRecord> RegisterAsync(
        string path,
        string? instanceId,
        GameCatalog catalog,
        BuildFingerprint? precomputedFingerprint,
        string? precomputedDeclaredVersion,
        CancellationToken cancellationToken)
    {
        var fingerprint = precomputedFingerprint ?? await BuildFingerprintService.CalculateAsync(path, cancellationToken);
        var build = BuildFingerprintService.FindBuild(catalog.Builds, fingerprint);
        var record = new InstanceRecord
        {
            GameId = fingerprint.GameId,
            Id = instanceId ?? Guid.NewGuid().ToString("N"),
            Name = Path.GetFileName(path),
            RootPath = path,
            BuildId = build?.Id ?? "unknown",
            DeclaredVersion = precomputedFingerprint is not null
                ? precomputedDeclaredVersion
                : BuildFingerprintService.ReadDeclaredVersion(path, fingerprint.GameId),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record, cancellationToken);
        return record;
    }

    private static async Task<InstanceRecord> RefreshBuildIdentityAsync(
        InstanceRecord record,
        GameCatalog catalog,
        GameId? detectedGameId,
        BuildFingerprint? precomputedFingerprint,
        string? precomputedDeclaredVersion,
        CancellationToken cancellationToken)
    {
        var gameId = detectedGameId ?? GameDefinition.Detect(record.RootPath)?.Id ?? record.GameId;
        var declaredVersion = precomputedDeclaredVersion ?? BuildFingerprintService.ReadDeclaredVersion(record.RootPath, gameId);
        var buildId = record.BuildId;
        if (catalog.Builds.Count > 0)
        {
            var fingerprint = precomputedFingerprint ?? await BuildFingerprintService.CalculateAsync(record.RootPath, gameId, cancellationToken);
            buildId = BuildFingerprintService.FindBuild(catalog.Builds, fingerprint)?.Id
                ?? (BuildIdentity.TryGetSteamManifestId(record.BuildId, out _) ? record.BuildId : "unknown");
        }
        if (record.GameId == gameId && string.Equals(record.BuildId, buildId, StringComparison.Ordinal)
            && string.Equals(record.DeclaredVersion, declaredVersion, StringComparison.Ordinal))
        {
            return record;
        }

        var upgraded = record with { BuildId = buildId, GameId = gameId, DeclaredVersion = declaredVersion };
        await InstanceSidecar.SaveAsync(upgraded, cancellationToken);
        return upgraded;
    }

    private readonly record struct ScannedInstance(
        string Path,
        bool Skipped,
        InstanceRecord? Sidecar,
        GameId? DetectedGameId,
        BuildFingerprint? Fingerprint,
        string? DeclaredVersion,
        Exception? Error)
    {
        public static ScannedInstance Skip(string path) => new(path, true, null, null, null, null, null);
    }
}
