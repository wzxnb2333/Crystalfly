namespace Crystalfly.Core.Networking;

// Only for packages whose callers check the size and SHA-256 of the entire file.
// Switching the source leaves the caller's file, hash and progress counters intact.
public sealed class PackageDownload : IDisposable
{
    internal static readonly HttpRequestOptionsKey<PackageDownload> RequestKey = new("Crystalfly.PackageDownload");
    private static readonly TimeSpan SampleWindow = TimeSpan.FromSeconds(10);
    private const int SlowBytesPerSecond = 256 * 1024;
    private readonly HttpRequestMessage request;
    private readonly TimeProvider clock;
    private readonly CancellationToken token;
    private HttpResponseMessage? response;
    private CancellationTokenSource? readTimeout;
    private long size;
    private long received;
    private long sampleBytes;
    private TimeSpan sampleTime;

    internal Func<long, long, CancellationToken, Task<HttpResponseMessage?>>? Resume { get; set; }
    public long? ContentLength { get; private set; }

    private PackageDownload(Uri uri, CancellationToken token, TimeProvider clock)
    {
        this.token = token;
        this.clock = clock;
        request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(RequestKey, this);
    }

    public static async Task<PackageDownload> OpenAsync(HttpClient client, Uri uri, long? expectedSize,
        CancellationToken token, TimeProvider? timeProvider = null)
    {
        var download = new PackageDownload(uri, token, timeProvider ?? TimeProvider.System);
        try
        {
            download.response = await client.SendAsync(download.request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            download.response.EnsureSuccessStatusCode();
            download.ContentLength = download.response.Content.Headers.ContentLength;
            download.size = expectedSize ?? download.ContentLength ?? 0;
            return download;
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var stream = await response!.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (Resume is null || received >= size)
                return await stream.ReadAsync(buffer, token).ConfigureAwait(false);

            readTimeout ??= CancellationTokenSource.CreateLinkedTokenSource(token);
            readTimeout.CancelAfter(SampleWindow);
            var start = clock.GetTimestamp();
            int count;
            try
            {
                count = await stream.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) when (readTimeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                if (await TryResumeAsync().ConfigureAwait(false)) continue;
                throw new HttpRequestException("The package download timed out.");
            }

            // Count only time spent reading the network, not disk writes or UI updates.
            received += count;
            sampleBytes += count;
            sampleTime += clock.GetElapsedTime(start);
            if (count > 0 && sampleTime >= SampleWindow && received < size)
            {
                if (sampleBytes < SlowBytesPerSecond * sampleTime.TotalSeconds)
                    await TryResumeAsync().ConfigureAwait(false);
                sampleBytes = 0;
                sampleTime = TimeSpan.Zero;
            }
            return count;
        }
    }

    private async Task<bool> TryResumeAsync()
    {
        var next = await Resume!(received, size, token).ConfigureAwait(false);
        if (next is null)
        {
            // No mirror served the requested range. Keep the original slow stream.
            Resume = null;
            return false;
        }
        response!.Dispose();
        response = next;
        readTimeout?.Dispose();
        readTimeout = null;
        sampleBytes = 0;
        sampleTime = TimeSpan.Zero;
        return true;
    }

    public void Dispose()
    {
        readTimeout?.Dispose();
        response?.Dispose();
        request.Dispose();
    }
}
