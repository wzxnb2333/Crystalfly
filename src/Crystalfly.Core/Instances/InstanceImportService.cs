using System.Collections.Concurrent;
using System.Text.Json;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Instances;

public sealed class InstanceOwnershipConflictException() : InvalidOperationException(
    "Several folders use the same instance marker. The affected instances were hidden to protect saves. "
    + "Back up the saves and check which folder is the original.");

public sealed class InstanceOwnershipPendingException() : InvalidOperationException(
    "Some instance markers could not be read. Refresh after access is restored to confirm save ownership.");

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
        CancellationToken cancellationToken = default,
        Action<int, int>? reportDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionRoot));
        var gate = discoveryGates.GetOrAdd(root, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await DiscoverCoreAsync(root, catalog, gameId, cancellationToken, reportDirectories);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<IReadOnlyList<InstanceRecord>> DiscoverCoreAsync(
        string versionRoot, GameCatalog catalog, GameId? gameId, CancellationToken cancellationToken,
        Action<int, int>? reportDirectories)
    {
        var scannedPaths = VersionDirectoryScanner.Scan(versionRoot).ToArray();
        var inspected = new ScannedInstance[scannedPaths.Length];
        var completed = 0;
        if (inspected.Length > 0) reportDirectories?.Invoke(0, inspected.Length);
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
                if (reportDirectories is not null)
                {
                    lock (inspected) reportDirectories(++completed, inspected.Length);
                }
            });

        var instances = new List<InstanceRecord>(scannedPaths.Length);
        var issues = new List<InstanceDiscoveryIssue>();
        // Decide ownership from the entire scan before registering anything. The first folder
        // alphabetically need not be the original, and orphan markers have no sidecar to check.
        var unknownClaims = inspected.Any(item => item.MarkerUnreadable);
        var duplicateOwners = inspected.Where(item => item.MarkerId is not null)
            .GroupBy(item => item.MarkerId!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Skip(1).Any())
            .ToDictionary(group => group.Key, ResolveOwner, StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                var isCopy = false;
                if (item.MarkerId is { } id && duplicateOwners.TryGetValue(id, out var owner))
                {
                    if (owner is null || existing is null)
                    {
                        issues.Add(new InstanceDiscoveryIssue(item.Path, new InstanceOwnershipConflictException()));
                        continue;
                    }
                    isCopy = !string.Equals(owner, item.Path, StringComparison.Ordinal);
                }
                // A locked sibling may be the renamed owner. Never adopt a stale or orphan
                // identity on a partial scan. Exact owners and new unmarked games are safe.
                else if (unknownClaims && item.MarkerId is not null && (existing is null
                    || !string.Equals(Path.TrimEndingDirectorySeparator(existing.RootPath), item.Path,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new InstanceDiscoveryIssue(item.Path, new InstanceOwnershipPendingException()));
                    continue;
                }
                if (existing is null)
                {
                    existing = await RegisterAsync(
                        item.Path, item.MarkerId, catalog, item.Fingerprint, item.DeclaredVersion, cancellationToken);
                }
                else if (isCopy
                    || await HasDifferentOwnerAsync(existing, item.Path, cancellationToken))
                {
                    existing = await RegisterAsync(
                        item.Path, instanceId: null, catalog, item.Fingerprint, item.DeclaredVersion, cancellationToken);
                }
                else
                {
                    existing = await RefreshBuildIdentityAsync(
                        existing, item.Path,
                        catalog,
                        item.DetectedGameId,
                        item.Fingerprint,
                        item.DeclaredVersion,
                        cancellationToken);
                }
                if (identities.Add(existing.Id))
                    instances.Add(existing);
                else
                    issues.Add(new InstanceDiscoveryIssue(item.Path, new InstanceOwnershipConflictException()));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentException or JsonException)
            {
                issues.Add(new InstanceDiscoveryIssue(item.Path, exception));
            }
        }
        return new InstanceDiscoveryResult(instances, issues);
    }

    private static string? ResolveOwner(IEnumerable<ScannedInstance> claims)
    {
        var recorded = claims.Where(item => item.Sidecar is not null).Select(item => item.Sidecar!.RootPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (recorded.Length != 1 || string.IsNullOrWhiteSpace(recorded[0]) || !Path.IsPathFullyQualified(recorded[0]))
            return null;
        var matches = claims.Where(item => string.Equals(item.Path, Path.TrimEndingDirectorySeparator(recorded[0]),
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Path : null;
    }

    private static async Task<ScannedInstance> InspectCandidateAsync(
        string path, GameCatalog catalog, GameId? gameId, CancellationToken cancellationToken)
    {
        string? markerId = null;
        var skipped = false;
        var markerRead = false;
        try
        {
            InstanceDirectory.RejectReparseAncestors(path);
            var detected = GameDefinition.Detect(path)?.Id;
            skipped = (gameId is not null && detected != gameId) || !GameDirectoryIntegrityChecker.Inspect(path).IsValid;
            // An incomplete installation or the other game may still own the marker. Do not
            // inspect its metadata or hash its files, but do count its identity claim.
            markerId = await InstanceSidecar.ReadMarkerInstanceIdAsync(path, cancellationToken);
            markerRead = true;
            if (skipped) return ScannedInstance.Skip(path, markerId);
            var sidecar = markerId is null ? null
                : await InstanceSidecar.LoadMetadataAsync(path, markerId, cancellationToken);
            var effectiveGameId = detected ?? sidecar?.GameId ?? GameId.HollowKnight;
            var declaredVersion = BuildFingerprintService.ReadDeclaredVersion(path, effectiveGameId);
            BuildFingerprint? fingerprint = null;
            if (sidecar is null || catalog.Builds.Count > 0)
            {
                fingerprint = await BuildFingerprintService.CalculateAsync(path, effectiveGameId, cancellationToken);
            }
            return new ScannedInstance(path, false, markerId, sidecar, detected, fingerprint, declaredVersion, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or JsonException)
        {
            return new ScannedInstance(path, skipped, markerId, null, null, null, null, exception,
                MarkerUnreadable: !markerRead);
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
        string scannedPath,
        GameCatalog catalog,
        GameId? detectedGameId,
        BuildFingerprint? precomputedFingerprint,
        string? precomputedDeclaredVersion,
        CancellationToken cancellationToken)
    {
        var gameId = detectedGameId ?? GameDefinition.Detect(scannedPath)?.Id ?? record.GameId;
        var declaredVersion = precomputedDeclaredVersion ?? BuildFingerprintService.ReadDeclaredVersion(scannedPath, gameId);
        var buildId = record.BuildId;
        if (catalog.Builds.Count > 0)
        {
            var fingerprint = precomputedFingerprint ?? await BuildFingerprintService.CalculateAsync(scannedPath, gameId, cancellationToken);
            buildId = BuildFingerprintService.FindBuild(catalog.Builds, fingerprint)?.Id
                ?? (BuildIdentity.TryGetSteamManifestId(record.BuildId, out _) ? record.BuildId : "unknown");
        }
        if (record.RootPath == scannedPath && record.GameId == gameId && string.Equals(record.BuildId, buildId, StringComparison.Ordinal)
            && string.Equals(record.DeclaredVersion, declaredVersion, StringComparison.Ordinal))
        {
            return record;
        }

        var upgraded = record with
        {
            RootPath = scannedPath, BuildId = buildId, GameId = gameId, DeclaredVersion = declaredVersion,
            SpeedrunLiveSplitPath = record.RootPath == scannedPath ? record.SpeedrunLiveSplitPath
                : GameDirectoryMigrationService.RelocateBoundFile(record.SpeedrunLiveSplitPath, record.RootPath, scannedPath)
        };
        await InstanceSidecar.SaveAsync(upgraded, cancellationToken);
        return upgraded;
    }

    private readonly record struct ScannedInstance(
        string Path,
        bool Skipped,
        string? MarkerId,
        InstanceRecord? Sidecar,
        GameId? DetectedGameId,
        BuildFingerprint? Fingerprint,
        string? DeclaredVersion,
        Exception? Error,
        bool MarkerUnreadable = false)
    {
        public static ScannedInstance Skip(string path, string? markerId) =>
            new(path, true, markerId, null, null, null, null, null);
    }
}
