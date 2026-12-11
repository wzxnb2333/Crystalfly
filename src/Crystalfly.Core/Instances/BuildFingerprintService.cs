using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Instances;

public static class BuildFingerprintService
{
    public static string? ReadDeclaredVersion(string instanceRoot, GameId gameId)
    {
        if (gameId != GameId.Silksong) return null;
        var path = Path.Combine(instanceRoot, GameDefinition.Get(gameId).DataDirectoryName, "Managed", "Assembly-CSharp.dll");
        try
        {
            InstanceDirectory.RejectReparseAncestors(path);
            if (FileHashCache.TryGetDeclaredVersion(path, out var cachedVersion, out var stamp))
            {
                return cachedVersion;
            }
            if (!stamp.Exists || stamp.Length > 32 * 1024 * 1024) return null;
            string? parsed = null;
            using (var stream = File.OpenRead(path))
            using (var pe = new PEReader(stream, PEStreamOptions.PrefetchMetadata))
            {
                if (pe.HasMetadata)
                {
                    var reader = pe.GetMetadataReader();
                    foreach (var handle in reader.TypeDefinitions)
                    {
                        var type = reader.GetTypeDefinition(handle);
                        if (reader.GetString(type.Name) != "Constants" || reader.GetString(type.Namespace).Length != 0) continue;
                        foreach (var fieldHandle in type.GetFields())
                        {
                            var field = reader.GetFieldDefinition(fieldHandle);
                            if (reader.GetString(field.Name) != "GAME_VERSION" || field.GetDefaultValue().IsNil) continue;
                            var constant = reader.GetConstant(field.GetDefaultValue());
                            if (constant.TypeCode != ConstantTypeCode.String)
                            {
                                FileHashCache.CacheDeclaredVersion(path, stamp, null);
                                return null;
                            }
                            var bytes = reader.GetBlobBytes(constant.Value);
                            if (bytes.Length > 64)
                            {
                                FileHashCache.CacheDeclaredVersion(path, stamp, null);
                                return null;
                            }
                            var value = Encoding.Unicode.GetString(bytes);
                            parsed = value.All(character => char.IsAsciiDigit(character) || character == '.')
                                && Version.TryParse(value, out var version)
                                && version is { Major: 1, Minor: 0, Build: >= 0, Revision: -1 } ? value : null;
                            break;
                        }
                        break;
                    }
                }
            }
            FileHashCache.CacheDeclaredVersion(path, stamp, parsed);
            return parsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    public static async Task<string> CalculateLaunchFingerprintAsync(
        string instanceRoot, BuildFingerprint game, CancellationToken cancellationToken = default,
        IReadOnlyList<InstalledFileReceipt>? managedLoaderFiles = null)
    {
        var paths = new List<string>
        {
            $"{GameDefinition.Get(game.GameId).DataDirectoryName}/Managed/Assembly-CSharp.dll",
            "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "BepInEx/config/BepInEx.cfg"
        };
        var core = Path.Combine(instanceRoot, "BepInEx", "core");
        InstanceDirectory.RejectReparseAncestors(core);
        if (Directory.Exists(core))
            paths.AddRange(Directory.EnumerateFiles(core, "*", SearchOption.TopDirectoryOnly)
                .Select(path => Path.GetRelativePath(instanceRoot, path).Replace('\\', '/')));
        var values = new List<string> { game.GameId.ToString(), game.ExecutableSha256, game.UnityPlayerSha256 ?? "", game.GlobalGameManagersSha256 };
        // Inspection has already verified these hashes, including any nested managed loader files.
        foreach (var file in (managedLoaderFiles ?? []).OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase))
            values.Add(file.RelativePath.Replace('\\', '/').ToUpperInvariant() + ":" + file.Sha256.ToUpperInvariant());
        var orderedPaths = paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var fullPaths = new string[orderedPaths.Length];
        for (var i = 0; i < orderedPaths.Length; i++)
        {
            fullPaths[i] = Path.Combine(instanceRoot, orderedPaths[i]);
            InstanceDirectory.RejectReparseAncestors(fullPaths[i]);
        }
        var hashes = new string?[orderedPaths.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, orderedPaths.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                CancellationToken = cancellationToken
            },
            async (index, token) =>
            {
                hashes[index] = await HashOptionalFileAsync(fullPaths[index], token);
            });
        for (var i = 0; i < orderedPaths.Length; i++)
        {
            values.Add(orderedPaths[i].ToUpperInvariant() + ":" + (hashes[i] ?? "missing"));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', values))));
    }

    public static GameBuild? FindBuild(
        IEnumerable<GameBuild> builds,
        BuildFingerprint fingerprint) =>
        builds.FirstOrDefault(build =>
            build.GameId == fingerprint.GameId &&
            string.Equals(build.ExecutableSha256, fingerprint.ExecutableSha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                build.GlobalGameManagersSha256,
                fingerprint.GlobalGameManagersSha256,
                StringComparison.OrdinalIgnoreCase)
            && (build.UnityPlayerSha256 is null || string.Equals(
                build.UnityPlayerSha256,
                fingerprint.UnityPlayerSha256,
                StringComparison.OrdinalIgnoreCase)));

    public static async Task<BuildFingerprint> CalculateAsync(
        string instanceRoot,
        CancellationToken cancellationToken = default) =>
        await CalculateAsync(instanceRoot, GameDefinition.Detect(instanceRoot)?.Id ?? GameId.HollowKnight, cancellationToken);

    public static async Task<BuildFingerprint> CalculateAsync(
        string instanceRoot, GameId gameId, CancellationToken cancellationToken = default)
    {
        var definition = GameDefinition.Get(gameId);
        var executableTask = HashFileAsync(
            Path.Combine(instanceRoot, definition.ExecutableName),
            cancellationToken);
        var unityPlayerTask = HashOptionalFileAsync(
            Path.Combine(instanceRoot, "UnityPlayer.dll"),
            cancellationToken);
        var globalManagersTask = HashFileAsync(
            Path.Combine(instanceRoot, definition.DataDirectoryName, "globalgamemanagers"),
            cancellationToken);
        await Task.WhenAll((Task)executableTask, unityPlayerTask, globalManagersTask);
        return new BuildFingerprint
        {
            GameId = gameId,
            ExecutableSha256 = await executableTask,
            UnityPlayerSha256 = await unityPlayerTask,
            GlobalGameManagersSha256 = await globalManagersTask
        };
    }

    private static Task<string> HashFileAsync(string path, CancellationToken cancellationToken) =>
        FileHashCache.HashFileCachedAsync(path, cancellationToken);

    private static async Task<string?> HashOptionalFileAsync(string path, CancellationToken cancellationToken) =>
        File.Exists(path) ? await HashFileAsync(path, cancellationToken) : null;
}
