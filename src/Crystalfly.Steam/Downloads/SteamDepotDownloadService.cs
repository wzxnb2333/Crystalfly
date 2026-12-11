using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Crystalfly.Steam.Downloads;

public sealed class SteamDepotDownloadService(
    ISteamContentDeliveryClient content,
    Action<SteamDownloadProgress>? progress = null)
{
    private const int MaxConcurrentChunks = 16;

    public async Task<SteamDownloadResult> DownloadAsync(
        SteamDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StagingDirectory);
        if (request.AppId == 0 || request.DepotId == 0)
            throw new ArgumentException("Steam App and Depot must be specified.", nameof(request));
        if (!string.Equals(request.Branch, "public", StringComparison.Ordinal))
            throw new NotSupportedException("Only the public Steam branch is supported.");

        SteamDepotManifest manifest = await content.GetManifestAsync(
            request.AppId,
            request.DepotId,
            request.Branch,
            request.ManifestId,
            cancellationToken);
        IReadOnlyList<SteamDepotFile> files = request.RepairSourceDirectory is null
            ? manifest.Files
            : await SelectRepairFilesAsync(
                manifest.Files,
                request.RepairSourceDirectory,
                request.RepairSha256,
                cancellationToken);
        string staging = Path.GetFullPath(request.StagingDirectory);
        string[] targets = files
            .Select(file => DownloadPath.ResolveUnderRoot(staging, file.RelativePath))
            .ToArray();
        string appIdTarget = DownloadPath.ResolveUnderRoot(staging, "steam_appid.txt");
        bool manifestProvidesAppId = targets.Contains(appIdTarget, StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(staging);
        foreach (string target in targets)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Delete(target + ".crystalfly-part");
        }
        if (!manifestProvidesAppId)
        {
            File.Delete(appIdTarget);
            File.Delete(appIdTarget + ".crystalfly-part");
        }

        SteamDepotChunk[][] chunksByFile = files
            .Select(ValidateAndOrderChunks)
            .ToArray();
        long totalBytes = 0;
        try
        {
            foreach (SteamDepotFile file in files)
                totalBytes = checked(totalBytes + file.Size);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException("Manifest total size exceeds the supported range.", exception);
        }
        var aggregator = new DownloadProgressAggregator(totalBytes, progress);
        SteamChunkCache? chunkCache = string.IsNullOrWhiteSpace(request.ChunkCacheDirectory)
            ? null
            : new SteamChunkCache(request.ChunkCacheDirectory);

        string[] partials = targets.Select(static target => target + ".crystalfly-part").ToArray();
        Exception? operationFailure = null;
        try
        {
            for (int index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var output = new FileStream(
                    partials[index],
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    131072,
                    FileOptions.Asynchronous | FileOptions.RandomAccess);
                output.SetLength(files[index].Size);
            }

            var work = files
                .SelectMany((file, fileIndex) => chunksByFile[fileIndex]
                    .Select(chunk => (file, fileIndex, chunk)))
                .ToArray();
            var pooledContent = content as IPooledSteamContentDeliveryClient;
            var handles = new SafeFileHandle?[files.Count];
            var handleLocks = new object[files.Count];
            var remainingChunks = new int[files.Count];
            for (int index = 0; index < files.Count; index++)
            {
                handleLocks[index] = new object();
                remainingChunks[index] = chunksByFile[index].Length;
            }

            SafeFileHandle GetFileHandle(int fileIndex)
            {
                SafeFileHandle? handle = Volatile.Read(ref handles[fileIndex]);
                if (handle is not null)
                    return handle;
                lock (handleLocks[fileIndex])
                {
                    handle = handles[fileIndex];
                    if (handle is null)
                    {
                        handle = File.OpenHandle(
                            partials[fileIndex],
                            FileMode.Open,
                            FileAccess.Write,
                            FileShare.ReadWrite,
                            FileOptions.Asynchronous | FileOptions.RandomAccess);
                        Volatile.Write(ref handles[fileIndex], handle);
                    }
                    return handle;
                }
            }

            void ReleaseFileHandle(int fileIndex)
            {
                SafeFileHandle? handle;
                lock (handleLocks[fileIndex])
                {
                    handle = Interlocked.Exchange(ref handles[fileIndex], null);
                }
                handle?.Dispose();
            }

            using var failureCancellation = new CancellationTokenSource();
            using var parallelCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                failureCancellation.Token);
            Exception? chunkFailure = null;
            try
            {
                try
                {
                    await Parallel.ForEachAsync(
                        work,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = MaxConcurrentChunks,
                            CancellationToken = parallelCancellation.Token
                        },
                        async (item, _) =>
                        {
                            parallelCancellation.Token.ThrowIfCancellationRequested();
                            try
                            {
                                using SteamChunkCacheResult cacheResult = chunkCache is null
                                    ? new SteamChunkCacheResult(
                                        pooledContent is not null
                                            ? await pooledContent.DownloadChunkPooledAsync(item.chunk, CancellationToken.None)
                                            : PooledChunkBuffer.FromMemory(
                                                await content.DownloadChunkAsync(item.chunk, CancellationToken.None)),
                                        fromCache: false)
                                    : await chunkCache.GetOrDownloadPooledAsync(
                                        item.chunk,
                                        pooledContent is not null
                                            ? _ => pooledContent.DownloadChunkPooledAsync(item.chunk, CancellationToken.None)
                                            : async _ => PooledChunkBuffer.FromMemory(
                                                await content.DownloadChunkAsync(item.chunk, CancellationToken.None)),
                                        parallelCancellation.Token);
                                ReadOnlyMemory<byte> bytes = cacheResult.Bytes;
                                if (bytes.Length != item.chunk.UncompressedLength)
                                {
                                    throw new InvalidDataException(
                                        $"Invalid chunk data for {item.file.RelativePath}.");
                                }

                                SafeFileHandle output = GetFileHandle(item.fileIndex);
                                await RandomAccess.WriteAsync(
                                    output,
                                    bytes,
                                    item.chunk.Offset,
                                    CancellationToken.None);
                                if (Interlocked.Decrement(ref remainingChunks[item.fileIndex]) == 0)
                                {
                                    ReleaseFileHandle(item.fileIndex);
                                }
                                aggregator.CompleteChunk(
                                    bytes.Length,
                                    item.file.RelativePath,
                                    includeInSpeed: !cacheResult.FromCache);
                            }
                            catch (Exception exception)
                            {
                                if (Interlocked.CompareExchange(ref chunkFailure, exception, null) is null)
                                    failureCancellation.Cancel();
                                throw;
                            }
                        });
                }
                finally
                {
                    for (int index = 0; index < handles.Length; index++)
                    {
                        ReleaseFileHandle(index);
                    }
                }
            }
            catch when (Volatile.Read(ref chunkFailure) is not null)
            {
                ExceptionDispatchInfo.Capture(chunkFailure!).Throw();
                throw;
            }

            if (files.Count <= 1)
            {
                for (int index = 0; index < files.Count; index++)
                {
                    await FlushAndVerifyPartialAsync(partials[index], files[index].Sha1, cancellationToken);
                }
            }
            else
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, files.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                        CancellationToken = cancellationToken
                    },
                    async (index, token) =>
                    {
                        await FlushAndVerifyPartialAsync(partials[index], files[index].Sha1, token);
                    });
            }

            var completedFiles = new List<string>(files.Count);
            for (int index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partials[index], targets[index], overwrite: true);
                completedFiles.Add(files[index].RelativePath);
            }

            if (!manifestProvidesAppId
                && (request.RepairSourceDirectory is null
                    || !File.Exists(Path.Combine(request.RepairSourceDirectory, "steam_appid.txt"))))
                await WriteSteamAppIdAsync(appIdTarget, request.AppId, cancellationToken);

            return new SteamDownloadResult(
                request.AppId,
                request.DepotId,
                manifest.Id,
                staging,
                completedFiles,
                totalBytes);
        }
        catch (Exception exception)
        {
            operationFailure = exception;
            throw;
        }
        finally
        {
            foreach (string partial in partials)
            {
                try
                {
                    File.Delete(partial);
                }
                catch (Exception cleanupException) when (operationFailure is not null)
                {
                    operationFailure.Data["Crystalfly.PartialCleanupError"] = cleanupException;
                }
            }
            if (chunkCache is not null)
            {
                try
                {
                    if (operationFailure is null)
                        await chunkCache.ClearAsync(CancellationToken.None);
                    else
                        await chunkCache.PruneAsync(CancellationToken.None);
                }
                catch (Exception cleanupException) when (cleanupException is IOException
                    or UnauthorizedAccessException
                    or OverflowException)
                {
                    if (operationFailure is not null)
                        operationFailure.Data["Crystalfly.ChunkCacheCleanupError"] = cleanupException;
                }
            }
        }
    }

    private static async Task<IReadOnlyList<SteamDepotFile>> SelectRepairFilesAsync(
        IReadOnlyList<SteamDepotFile> manifestFiles,
        string sourceDirectory,
        IReadOnlyDictionary<string, string>? repairSha256,
        CancellationToken cancellationToken)
    {
        var source = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"Repair source '{source}' was not found.");
        }
        var expectedHashes = (repairSha256 ?? new Dictionary<string, string>())
            .ToDictionary(
                pair => pair.Key.Replace('\\', '/'),
                pair => pair.Value,
                StringComparer.OrdinalIgnoreCase);
        var needsRepair = new bool[manifestFiles.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, manifestFiles.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                CancellationToken = cancellationToken
            },
            async (index, token) =>
            {
                var file = manifestFiles[index];
                var target = DownloadPath.ResolveUnderRoot(source, file.RelativePath);
                if (!File.Exists(target))
                {
                    needsRepair[index] = true;
                    return;
                }
                if (!expectedHashes.TryGetValue(file.RelativePath.Replace('\\', '/'), out var expected))
                {
                    return;
                }
                await using var stream = new FileStream(
                    target,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    262144,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length != file.Size)
                {
                    needsRepair[index] = true;
                    return;
                }
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    needsRepair[index] = true;
                }
            });
        var selected = new List<SteamDepotFile>();
        for (int index = 0; index < manifestFiles.Count; index++)
        {
            if (needsRepair[index])
            {
                selected.Add(manifestFiles[index]);
            }
        }
        return selected;
    }

    private static SteamDepotChunk[] ValidateAndOrderChunks(SteamDepotFile file)
    {
        if (file.Size < 0)
            throw new InvalidDataException($"Invalid file size for {file.RelativePath}.");

        SteamDepotChunk[] chunks = file.Chunks
            .OrderBy(static chunk => chunk.Offset)
            .ToArray();
        long previousEnd = 0;
        foreach (SteamDepotChunk chunk in chunks)
        {
            if (chunk.Offset < 0
                || chunk.UncompressedLength < 0
                || chunk.Offset > file.Size - chunk.UncompressedLength
                || chunk.Offset < previousEnd)
            {
                throw new InvalidDataException($"Invalid chunk layout for {file.RelativePath}.");
            }
            previousEnd = chunk.Offset + chunk.UncompressedLength;
        }
        return chunks;
    }

    private static async Task FlushAndVerifyPartialAsync(
        string path,
        string expectedSha1,
        CancellationToken cancellationToken)
    {
        await using (var output = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.Asynchronous))
        {
            output.Flush(flushToDisk: true);
        }
        await VerifyFileAsync(path, expectedSha1, cancellationToken);
    }

    private static async Task VerifyFileAsync(string path, string expectedSha1, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            262144,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] actual = await SHA1.HashDataAsync(input, cancellationToken);
        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedSha1);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("Manifest contains an invalid SHA-1 hash.", exception);
        }

        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            throw new InvalidDataException($"SHA-1 verification failed for {path}.");
    }

    private static async Task WriteSteamAppIdAsync(string target, uint appId, CancellationToken cancellationToken)
    {
        string partial = target + ".crystalfly-part";
        Exception? operationFailure = null;
        try
        {
            byte[] content = Encoding.ASCII.GetBytes(
                appId.ToString(CultureInfo.InvariantCulture));
            await using (var output = new FileStream(
                partial,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous))
            {
                await output.WriteAsync(content, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: true);
        }
        catch (Exception exception)
        {
            operationFailure = exception;
            throw;
        }
        finally
        {
            try
            {
                File.Delete(partial);
            }
            catch (Exception cleanupException) when (operationFailure is not null)
            {
                operationFailure.Data["Crystalfly.AppIdCleanupError"] = cleanupException;
            }
        }
    }
}
