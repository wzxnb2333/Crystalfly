using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Crystalfly.Steam.Downloads;

public sealed record SteamChunkCacheSnapshot(long SizeBytes, int EntryCount, long MaximumBytes);

internal sealed class SteamChunkCacheResult(PooledChunkBuffer buffer, bool fromCache) : IDisposable
{
    public ReadOnlyMemory<byte> Bytes => buffer.Memory;
    public bool FromCache { get; } = fromCache;
    public void Dispose() => buffer.Dispose();
}

public sealed class SteamChunkCache
{
    public const long DefaultMaximumBytes = 20L * 1024 * 1024 * 1024;

    private readonly object gatesSync = new();
    private readonly Dictionary<string, RefCountedGate> gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> verifiedBuckets = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool rootValidated;

    private readonly string root;
    private readonly long maximumBytes;

    public SteamChunkCache(string root, long maximumBytes = DefaultMaximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        this.root = Path.GetFullPath(root);
        this.maximumBytes = maximumBytes;
    }

    private sealed class RefCountedGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private RefCountedGate AcquireGate(string path)
    {
        lock (gatesSync)
        {
            if (!gates.TryGetValue(path, out var gate))
            {
                gate = new RefCountedGate();
                gates[path] = gate;
            }
            gate.RefCount++;
            return gate;
        }
    }

    private void ReleaseGate(string path, RefCountedGate gate)
    {
        bool dispose = false;
        lock (gatesSync)
        {
            if (--gate.RefCount == 0)
            {
                gates.Remove(path);
                dispose = true;
            }
        }
        if (dispose)
        {
            gate.Semaphore.Dispose();
        }
    }

    public async Task<SteamChunkCacheSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureRootIsSafe();
        if (!Directory.Exists(root))
            return new SteamChunkCacheSnapshot(0, 0, maximumBytes);

        return await Task.Run(() =>
        {
            long size = 0;
            int count = 0;
            foreach (string path in EnumerateChunks())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    size = checked(size + new FileInfo(path).Length);
                    count++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
            return new SteamChunkCacheSnapshot(size, count, maximumBytes);
        }, cancellationToken);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        EnsureRootIsSafe();
        await Task.Run(() =>
        {
            if (Directory.Exists(root))
                DeleteContents(root, cancellationToken);
            Directory.CreateDirectory(root);
        }, cancellationToken);
    }

    // Unlike a successful transfer, a canceled queue entry may have been restored
    // from disk without opening its cache. Never recursively delete that directory.
    public Task DiscardVerifiedChunksAsync() => Task.Run(() =>
    {
        EnsureRootIsSafe();
        if (!Directory.Exists(root))
            return;

        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string bucket in Directory.EnumerateDirectories(root, "*", options))
        {
            string prefix = Path.GetFileName(bucket);
            if (prefix.Length != 2 || !prefix.All(char.IsAsciiHexDigitUpper))
                continue;

            foreach (string path in Directory.EnumerateFiles(bucket, "*.chunk", options))
            {
                string id = Path.GetFileNameWithoutExtension(path);
                if (id.Length != 40 || !id.StartsWith(prefix, StringComparison.Ordinal)
                    || !id.All(char.IsAsciiHexDigitUpper) || Path.GetFileName(path) != $"{id}.chunk")
                    continue;
                try
                {
                    using (var stream = File.OpenRead(path))
                    {
                        if (Convert.ToHexString(SHA1.HashData(stream)) != id)
                            continue;
                    }
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Busy, unreadable or unverified entries belong to no proven cleanup set.
                }
            }
        }
    });

    internal Task<SteamChunkCacheResult> GetOrDownloadAsync(
        SteamDepotChunk chunk,
        Func<CancellationToken, Task<ReadOnlyMemory<byte>>> download,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        return GetOrDownloadPooledAsync(
            chunk,
            async token => PooledChunkBuffer.FromMemory(await download(token)),
            cancellationToken);
    }

    internal async Task<SteamChunkCacheResult> GetOrDownloadPooledAsync(
        SteamDepotChunk chunk,
        Func<CancellationToken, Task<PooledChunkBuffer>> download,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(download);
        byte[] expectedHash = ParseChunkId(chunk.Id);
        string path = GetCachePathFromHash(expectedHash);
        RefCountedGate gate = AcquireGate(path);
        bool entered = false;
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            entered = true;
            PooledChunkBuffer? cached = await TryReadPooledAsync(
                path,
                chunk.UncompressedLength,
                expectedHash,
                cancellationToken);
            if (cached is not null)
            {
                TryTouch(path);
                return new SteamChunkCacheResult(cached, fromCache: true);
            }

            PooledChunkBuffer buffer = await download(cancellationToken);
            try
            {
                Validate(buffer.Memory.Span, chunk.UncompressedLength, expectedHash);
                await WriteAsync(path, buffer.Memory, CancellationToken.None);
                return new SteamChunkCacheResult(buffer, fromCache: false);
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
        finally
        {
            if (entered)
            {
                gate.Semaphore.Release();
            }
            ReleaseGate(path, gate);
        }
    }

    internal async Task PruneAsync(CancellationToken cancellationToken = default)
    {
        EnsureRootIsSafe();
        if (!Directory.Exists(root))
            return;

        var entries = await Task.Run(() => EnumerateChunks()
            .Select(path => new FileInfo(path))
            .OrderBy(static file => file.LastWriteTimeUtc)
            .ToArray(), cancellationToken);
        long total = 0;
        foreach (FileInfo entry in entries)
            total = checked(total + entry.Length);

        foreach (FileInfo entry in entries)
        {
            if (total <= maximumBytes)
                break;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                long length = entry.Length;
                entry.Delete();
                total -= length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal string GetCachePath(string chunkId)
    {
        string normalized = Convert.ToHexString(ParseChunkId(chunkId));
        EnsureRootIsSafe();
        string bucket = Path.Combine(root, normalized[..2]);
        EnsureNotReparsePoint(bucket);
        return Path.Combine(bucket, $"{normalized}.chunk");
    }

    private string GetCachePathFromHash(byte[] hash)
    {
        string normalized = Convert.ToHexString(hash);
        if (!rootValidated)
        {
            EnsureRootIsSafe();
            rootValidated = true;
        }
        string bucket = Path.Combine(root, normalized[..2]);
        if (!verifiedBuckets.ContainsKey(bucket))
        {
            EnsureNotReparsePoint(bucket);
            Directory.CreateDirectory(bucket);
            EnsureNotReparsePoint(bucket);
            verifiedBuckets.TryAdd(bucket, 0);
        }
        return Path.Combine(bucket, $"{normalized}.chunk");
    }

    private static async Task<PooledChunkBuffer?> TryReadPooledAsync(
        string path,
        int expectedLength,
        byte[] expectedHash,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;

        byte[]? rented = null;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                Math.Clamp(expectedLength, 4096, 131072),
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != expectedLength)
                throw new InvalidDataException("Steam chunk length does not match its manifest entry.");

            rented = ArrayPool<byte>.Shared.Rent(expectedLength);
            if (expectedLength > 0)
            {
                await stream.ReadExactlyAsync(rented.AsMemory(0, expectedLength), cancellationToken);
            }
            Validate(rented.AsSpan(0, expectedLength), expectedLength, expectedHash);
            var result = PooledChunkBuffer.FromRented(rented, expectedLength);
            rented = null;
            return result;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException)
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
            TryDelete(path);
            return null;
        }
        catch
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    private static async Task WriteAsync(
        string path,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        bool moved = false;
        try
        {
            await using (var output = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                131072,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await output.WriteAsync(bytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved)
                TryDelete(temporary);
        }
    }

    private static void Validate(ReadOnlySpan<byte> bytes, int expectedLength, byte[] expectedHash)
    {
        if (bytes.Length != expectedLength)
            throw new InvalidDataException("Steam chunk length does not match its manifest entry.");
        Span<byte> actualHash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(bytes, actualHash);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            throw new InvalidDataException("Steam chunk SHA-1 does not match its manifest ID.");
    }

    private static byte[] ParseChunkId(string chunkId)
    {
        if (chunkId is null || chunkId.Length != 40)
            throw new InvalidDataException("Steam chunk ID must be a SHA-1 hash.");
        try
        {
            return Convert.FromHexString(chunkId);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("Steam chunk ID must be a SHA-1 hash.", exception);
        }
    }

    private IEnumerable<string> EnumerateChunks() => Directory.EnumerateFiles(
        root,
        "*.chunk",
        new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        });

    private void EnsureRootIsSafe()
    {
        for (string? current = root; current is not null; current = Path.GetDirectoryName(current))
            EnsureNotReparsePoint(current);
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (Directory.Exists(path)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Steam chunk cache path cannot be a reparse point: {path}");
        }
    }

    private static void DeleteContents(string directory, CancellationToken cancellationToken)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                File.Delete(entry);
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(entry);
                continue;
            }
            DeleteContents(entry, cancellationToken);
            Directory.Delete(entry);
        }
    }

    private static void TryTouch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
