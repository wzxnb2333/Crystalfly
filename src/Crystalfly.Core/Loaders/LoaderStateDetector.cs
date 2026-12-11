using System.Reflection;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Loaders;

public static class LoaderStateDetector
{
    public static async Task<LoaderState> DetectAsync(
        string instanceRoot,
        InstalledPackageReceipt? receipt,
        CancellationToken cancellationToken = default) =>
        (await InspectAsync(instanceRoot, receipt, cancellationToken)).State;

    public static async Task<LoaderInspection> InspectAsync(
        string instanceRoot,
        InstalledPackageReceipt? receipt,
        CancellationToken cancellationToken = default)
    {
        instanceRoot = Path.GetFullPath(instanceRoot);
        if (receipt is not null)
        {
            ValidateReceipt(receipt);
        }
        var managed = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed");
        var bepInExRoot = Path.Combine(instanceRoot, "BepInEx");
        var hasBepInEx = File.Exists(Path.Combine(bepInExRoot, "core", "BepInEx.dll"))
            || File.Exists(Path.Combine(instanceRoot, "doorstop_config.ini"))
            || File.Exists(Path.Combine(instanceRoot, "winhttp.dll"));
        var hasBepInExArtifacts = hasBepInEx
            || HasFiles(Path.Combine(bepInExRoot, "core"))
            || HasFiles(Path.Combine(bepInExRoot, "plugins"))
            || HasFiles(Path.Combine(bepInExRoot, "patchers"));
        var hasModdingApi = File.Exists(Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"))
            || (Directory.Exists(managed) && Directory.EnumerateFiles(
                managed,
                "MMHOOK_TeamCherry*.dll",
                SearchOption.TopDirectoryOnly).Any());
        var hasModdingApiArtifacts = hasModdingApi || HasActiveModdingApiFiles(Path.Combine(managed, "Mods"));

        if (receipt is not null)
        {
            if (receipt.LoaderState is not (LoaderState.BepInEx or LoaderState.ModdingApi)
                || receipt.Files.Count == 0)
            {
                return Inspection(LoaderState.Drifted, receipt);
            }
            if (receipt.LoaderState == LoaderState.BepInEx && hasModdingApiArtifacts
                || receipt.LoaderState == LoaderState.ModdingApi && hasBepInExArtifacts)
            {
                return Inspection(LoaderState.Conflict, receipt);
            }

            var fileTargets = new (string Path, string ExpectedSha256)[receipt.Files.Count];
            for (var i = 0; i < receipt.Files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = receipt.Files[i];
                var path = ResolveUnderRoot(instanceRoot, file.RelativePath);
                if (!File.Exists(path))
                {
                    return Inspection(LoaderState.Drifted, receipt);
                }
                fileTargets[i] = (path, file.Sha256);
            }

            var drifted = 0;
            using var mismatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                await Parallel.ForEachAsync(
                    fileTargets,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                        CancellationToken = mismatchCts.Token
                    },
                    async (target, token) =>
                    {
                        if (!string.Equals(
                            target.ExpectedSha256,
                            await FileHashCache.HashFileCachedAsync(target.Path, token),
                            StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Exchange(ref drifted, 1);
                            await mismatchCts.CancelAsync();
                        }
                    });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref drifted) != 0)
            {
                return Inspection(LoaderState.Drifted, receipt);
            }
            if (Volatile.Read(ref drifted) != 0)
            {
                return Inspection(LoaderState.Drifted, receipt);
            }
            return Inspection(receipt.LoaderState, receipt);
        }

        if (hasBepInExArtifacts && hasModdingApiArtifacts)
        {
            return External(LoaderState.Conflict);
        }
        if (!hasBepInExArtifacts && !hasModdingApiArtifacts)
        {
            return new LoaderInspection
            {
                State = LoaderState.Vanilla,
                Ownership = LoaderOwnership.None
            };
        }
        if (hasModdingApi || !hasBepInEx)
        {
            return External(LoaderState.Drifted);
        }

        var version = ReadAssemblyVersion(Path.Combine(instanceRoot, "BepInEx", "core", "BepInEx.dll"));
        return version is null
            ? External(LoaderState.Drifted)
            : new LoaderInspection
            {
                State = LoaderState.BepInEx,
                PackageId = $"bepinex-{version}",
                Version = version,
                Ownership = LoaderOwnership.External
            };
    }

    internal static void ValidateReceipt(InstalledPackageReceipt receipt)
    {
        if (receipt.SchemaVersion != InstalledPackageReceipt.CurrentSchemaVersion
            || string.IsNullOrWhiteSpace(receipt.PackageId)
            || receipt.Files is null
            || receipt.SupportedBuildIds is null
            || receipt.SupportedBuildIds.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidDataException("Loader receipt has invalid or unsupported metadata.");
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in receipt.Files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.RelativePath)
                || Path.IsPathRooted(file.RelativePath)
                || file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)
                || !paths.Add(file.RelativePath.Replace(Path.DirectorySeparatorChar, '/')))
            {
                throw new InvalidDataException("Loader receipt contains an invalid or duplicate file entry.");
            }
        }
    }

    private static LoaderInspection Inspection(LoaderState state, InstalledPackageReceipt receipt) => new()
    {
        State = state,
        PackageId = receipt.PackageId,
        Version = PackageVersion(receipt.PackageId),
        IsVerified = receipt.IsVerified,
        SupportedBuildIds = receipt.SupportedBuildIds,
        Ownership = LoaderOwnership.Managed
    };

    private static LoaderInspection External(LoaderState state) => new()
    {
        State = state,
        Ownership = LoaderOwnership.External
    };

    private static string? PackageVersion(string packageId)
    {
        const string moddingApiPrefix = "modding-api-";
        const string bepinExPrefix = "bepinex-";
        const string silksongPrefix = "bepinex-silksong-";
        return packageId.StartsWith(moddingApiPrefix, StringComparison.OrdinalIgnoreCase)
            ? packageId[moddingApiPrefix.Length..]
            : packageId.StartsWith(silksongPrefix, StringComparison.OrdinalIgnoreCase)
                ? packageId[silksongPrefix.Length..]
            : packageId.StartsWith(bepinExPrefix, StringComparison.OrdinalIgnoreCase)
                ? packageId[bepinExPrefix.Length..]
                : null;
    }

    private static bool HasFiles(string path) =>
        Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();

    private static bool HasActiveModdingApiFiles(string modsRoot) =>
        Directory.Exists(modsRoot)
        && (Directory.EnumerateFiles(modsRoot, "*", SearchOption.TopDirectoryOnly).Any()
            || Directory.EnumerateDirectories(modsRoot, "*", SearchOption.TopDirectoryOnly)
                .Where(directory => !string.Equals(Path.GetFileName(directory), "Disabled", StringComparison.OrdinalIgnoreCase))
                .Any(HasFiles));

    private static string? ReadAssemblyVersion(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return AssemblyName.GetAssemblyName(path).Version?.ToString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(
            fullRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Receipt path escapes the instance root: '{relativePath}'.");
        }
        return path;
    }
}
