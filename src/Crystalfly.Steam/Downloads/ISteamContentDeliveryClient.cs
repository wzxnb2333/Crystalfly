using System.Buffers;

namespace Crystalfly.Steam.Downloads;

public interface ISteamContentDeliveryClient
{
    // Complete manifest initialization before concurrent chunk downloads. Do not switch
    // manifests or dispose the client until every chunk request has completed.
    Task<SteamDepotManifest> GetManifestAsync(
        uint appId,
        uint depotId,
        string branch,
        ulong? manifestId,
        CancellationToken cancellationToken);

    Task<ReadOnlyMemory<byte>> DownloadChunkAsync(
        SteamDepotChunk chunk,
        CancellationToken cancellationToken);
}

internal interface IPooledSteamContentDeliveryClient : ISteamContentDeliveryClient
{
    Task<PooledChunkBuffer> DownloadChunkPooledAsync(
        SteamDepotChunk chunk,
        CancellationToken cancellationToken);
}

internal sealed class PooledChunkBuffer : IDisposable
{
    private byte[]? rented;
    private readonly ReadOnlyMemory<byte> memory;

    private PooledChunkBuffer(byte[]? rented, ReadOnlyMemory<byte> memory)
    {
        this.rented = rented;
        this.memory = memory;
    }

    public ReadOnlyMemory<byte> Memory => memory;

    public static PooledChunkBuffer FromRented(byte[] buffer, int length) =>
        new(buffer, buffer.AsMemory(0, length));

    public static PooledChunkBuffer FromMemory(ReadOnlyMemory<byte> memory) =>
        new(null, memory);

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref rented, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
