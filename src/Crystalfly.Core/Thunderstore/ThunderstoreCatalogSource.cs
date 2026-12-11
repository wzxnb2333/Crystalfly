using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Thunderstore;

public sealed class ThunderstoreCatalogSource(HttpClient client, string cachePath, INetworkPolicy? networkPolicy = null)
{
    public const string Community = "hollow-knight-silksong";
    public const string IndexUrl = "https://thunderstore.io/c/" + Community + "/api/v1/package-listing-index/";
    public const string LegacyUrl = "https://thunderstore.io/c/" + Community + "/api/v1/package/";
    private const int MaximumBytes = 64 * 1024 * 1024;
    public bool UsingCache { get; private set; }
    public string? RefreshError { get; private set; }
    public DateTimeOffset? RetryAfter { get; private set; }

    public async Task<ThunderstoreCatalog> LoadAsync(bool offline = false, CancellationToken cancellationToken = default)
    {
        UsingCache = false;
        RefreshError = null;
        if (offline || networkPolicy?.IsOffline == true || RetryAfter > DateTimeOffset.UtcNow)
            return await ReadCacheAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            networkPolicy?.GetOnlineCancellationToken() ?? default);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            IReadOnlyList<ThunderstorePackage> packages;
            try
            {
                var index = await ReadJsonValueAsync<string[]>(IndexUrl, linked.Token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Empty package index.");
                if (index.Length is < 1 or > 512) throw new InvalidDataException("Invalid package index length.");
                var chunkResults = new ThunderstorePackage[index.Length][];
                var totalCount = 0;
                if (index.Length == 1)
                {
                    var chunk = await ReadJsonValueAsync<ThunderstorePackage[]>(index[0], linked.Token).ConfigureAwait(false)
                        ?? throw new InvalidDataException("Empty catalog.");
                    if (chunk.Length > 25000) throw new InvalidDataException("Package catalog exceeds limit.");
                    packages = chunk;
                }
                else
                {
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, index.Length),
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = 4,
                            CancellationToken = linked.Token
                        },
                        async (chunkIndex, token) =>
                        {
                            var chunk = await ReadJsonValueAsync<ThunderstorePackage[]>(index[chunkIndex], token).ConfigureAwait(false)
                                ?? throw new InvalidDataException("Empty catalog.");
                            if (Interlocked.Add(ref totalCount, chunk.Length) > 25000)
                            {
                                throw new InvalidDataException("Package catalog exceeds limit.");
                            }
                            chunkResults[chunkIndex] = chunk;
                        }).ConfigureAwait(false);
                    var all = new List<ThunderstorePackage>(totalCount);
                    for (var i = 0; i < chunkResults.Length; i++)
                    {
                        all.AddRange(chunkResults[i]);
                    }
                    packages = all;
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException
                || exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.NotImplemented })
            {
                packages = await ReadJsonValueAsync<ThunderstorePackage[]>(LegacyUrl, linked.Token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Empty catalog.");
            }
            var catalog = new ThunderstoreCatalog { UpdatedAt = DateTimeOffset.UtcNow, Packages = packages };
            Validate(catalog);
            await AtomicJsonStore.WriteAsync(cachePath, catalog, linked.Token).ConfigureAwait(false);
            return catalog;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            RefreshError = exception.Message;
            return await ReadCacheAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ThunderstoreCatalog?> TryReadCacheAsync(CancellationToken token = default)
    {
        try { return await ReadCacheAsync(token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
    }

    private async Task<ThunderstoreCatalog> ReadCacheAsync(CancellationToken token)
    {
        ThunderstoreCatalog catalog;
        try
        {
            catalog = await AtomicJsonStore.ReadAsync<ThunderstoreCatalog>(cachePath, token).ConfigureAwait(false);
            Validate(catalog);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException && File.Exists(cachePath + ".bak"))
        {
            catalog = await AtomicJsonStore.ReadAsync<ThunderstoreCatalog>(cachePath + ".bak", token).ConfigureAwait(false);
            Validate(catalog);
        }
        UsingCache = true;
        return catalog;
    }

    private async Task<T?> ReadJsonValueAsync<T>(string url, CancellationToken token)
    {
        var uri = TrustedUri(url);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        _ = TrustedUri(response.RequestMessage?.RequestUri?.AbsoluteUri ?? url);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            RetryAfter = response.Headers.RetryAfter?.Date
                ?? DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
        }
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes) throw new InvalidDataException("Catalog response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bounded = new BoundedReadStream(stream, MaximumBytes);
        var prefix = new byte[2];
        var prefixRead = 0;
        while (prefixRead < prefix.Length)
        {
            var n = await bounded.ReadAsync(prefix.AsMemory(prefixRead, prefix.Length - prefixRead), token).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }
            prefixRead += n;
        }
        using var prefixed = new PrefixedReadStream(prefix, prefixRead, bounded);
        if (prefixRead == 2 && prefix[0] == 0x1f && prefix[1] == 0x8b)
        {
            await using var gzip = new GZipStream(prefixed, CompressionMode.Decompress, leaveOpen: true);
            using var decompressed = new BoundedReadStream(gzip, MaximumBytes);
            return await JsonSerializer.DeserializeAsync<T>(decompressed, cancellationToken: token).ConfigureAwait(false);
        }
        return await JsonSerializer.DeserializeAsync<T>(prefixed, cancellationToken: token).ConfigureAwait(false);
    }

    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long readTotal;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => readTotal; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Track(read);
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }
        private void Track(int read)
        {
            readTotal += read;
            if (readTotal > limit)
            {
                throw new InvalidDataException("Response exceeds the size limit.");
            }
        }
    }

    private sealed class PrefixedReadStream(byte[] prefix, int prefixLength, Stream inner) : Stream
    {
        private int prefixOffset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(count, prefixLength - prefixOffset);
                Buffer.BlockCopy(prefix, prefixOffset, buffer, offset, toCopy);
                prefixOffset += toCopy;
                return toCopy;
            }
            return inner.Read(buffer, offset, count);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (prefixOffset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - prefixOffset);
                prefix.AsMemory(prefixOffset, toCopy).CopyTo(buffer);
                prefixOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }
    }

    public static Uri TrustedUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)
            || !(uri.Host == "thunderstore.io" || uri.Host.EndsWith(".thunderstore.io", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Thunderstore downloads must use an HTTPS Thunderstore origin.");
        return uri;
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > limit) throw new InvalidDataException("Response exceeds the size limit.");
            await memory.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return memory.ToArray();
    }

    public static IReadOnlyList<ThunderstorePackage> Parse(byte[] json) =>
        JsonSerializer.Deserialize<ThunderstorePackage[]>(json) ?? throw new InvalidDataException("Empty catalog.");

    public static void Validate(ThunderstoreCatalog catalog)
    {
        if (catalog.GameId != GameId.Silksong || catalog.Community != Community || catalog.Packages is null || catalog.Packages.Count is < 1 or > 25000)
            throw new InvalidDataException("Invalid Silksong catalog.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in catalog.Packages)
        {
            if (package is null || package.Categories is null || package.Versions is null || package.FullName != ThunderstoreIdentity.SafeName(package.Owner) + "-" + ThunderstoreIdentity.SafeName(package.Name)
                || !names.Add(package.FullName) || package.Versions.Count is < 1 or > 5000)
                throw new InvalidDataException("Invalid or duplicate package identity.");
            var versions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var version in package.Versions)
            {
                if (version is null || version.Dependencies is null || version.Description is null)
                    throw new InvalidDataException("Incomplete package version.");
                _ = ThunderstoreIdentity.Version(version.VersionNumber);
                if (version.Name != package.Name || version.FullName != package.FullName + "-" + version.VersionNumber
                    || !versions.Add(version.VersionNumber) || version.FileSize is < 1 or > 16L * 1024 * 1024 * 1024)
                    throw new InvalidDataException($"Invalid package version: {package.FullName}, {version.FullName}, {version.Name}, size={version.FileSize}.");
                _ = TrustedUri(version.DownloadUrl);
                foreach (var dependency in version.Dependencies) _ = ThunderstoreIdentity.Dependency(dependency);
            }
        }
    }
}
