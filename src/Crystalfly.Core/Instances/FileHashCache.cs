using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Crystalfly.Core.Instances;

/// <summary>
/// Stamp-validated SHA-256 and declared-version cache for read-only discovery/inspection paths.
/// Uses a Git-style racy-clean window so newly written files (including rapid test mutations)
/// are never served from a potentially colliding NTFS timestamp tick.
/// </summary>
internal static class FileHashCache
{
    private const int MaxEntries = 4096;
    private const long MinCachedLength = 4096;
    private static readonly TimeSpan RacyCleanWindow = TimeSpan.FromSeconds(2);

    private static readonly ConcurrentDictionary<string, CachedHash> Hashes =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, CachedString> DeclaredVersions =
        new(StringComparer.OrdinalIgnoreCase);

    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    public static async Task<string> HashFileCachedAsync(string path, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        var before = ReadStamp(fullPath);
        if (before.Exists && TryGetHash(fullPath, before, out var cached))
        {
            return cached;
        }

        var hash = await HashFileAsync(fullPath, cancellationToken);
        var after = ReadStamp(fullPath);
        if (before.Exists && before == after && CanCache(after))
        {
            if (Hashes.Count >= MaxEntries)
            {
                Hashes.Clear();
            }
            Hashes[fullPath] = new CachedHash(after.Length, after.LastWriteTimeUtc, hash);
        }
        return hash;
    }

    public static bool TryGetDeclaredVersion(string path, out string? version, out FileStamp stamp)
    {
        var fullPath = Path.GetFullPath(path);
        stamp = ReadStamp(fullPath);
        if (stamp.Exists
            && DeclaredVersions.TryGetValue(fullPath, out var entry)
            && entry.Length == stamp.Length
            && entry.LastWriteTimeUtc == stamp.LastWriteTimeUtc)
        {
            version = entry.Value;
            return true;
        }
        version = null;
        return false;
    }

    public static void CacheDeclaredVersion(string path, FileStamp before, string? version)
    {
        var fullPath = Path.GetFullPath(path);
        var after = ReadStamp(fullPath);
        if (before.Exists && before == after && CanCache(after))
        {
            if (DeclaredVersions.Count >= MaxEntries)
            {
                DeclaredVersions.Clear();
            }
            DeclaredVersions[fullPath] = new CachedString(after.Length, after.LastWriteTimeUtc, version);
        }
    }

    private static bool TryGetHash(string fullPath, FileStamp stamp, out string sha256)
    {
        if (Hashes.TryGetValue(fullPath, out var entry)
            && entry.Length == stamp.Length
            && entry.LastWriteTimeUtc == stamp.LastWriteTimeUtc)
        {
            sha256 = entry.Sha256;
            return true;
        }
        sha256 = string.Empty;
        return false;
    }

    private static bool CanCache(FileStamp stamp) =>
        stamp.Length >= MinCachedLength
        && (DateTime.UtcNow - stamp.LastWriteTimeUtc) > RacyCleanWindow;

    private static FileStamp ReadStamp(string fullPath)
    {
        var info = new FileInfo(fullPath);
        return info.Exists
            ? new FileStamp(Exists: true, info.Length, info.LastWriteTimeUtc)
            : new FileStamp(Exists: false, Length: 0, LastWriteTimeUtc: default);
    }

    internal readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteTimeUtc);

    private readonly record struct CachedHash(long Length, DateTime LastWriteTimeUtc, string Sha256);

    private readonly record struct CachedString(long Length, DateTime LastWriteTimeUtc, string? Value);
}
