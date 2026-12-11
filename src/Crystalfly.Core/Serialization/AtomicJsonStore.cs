using System.Text.Json;

namespace Crystalfly.Core.Serialization;

public static class AtomicJsonStore
{
    public static Task WriteAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var targetPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(targetPath)
                ?? throw new ArgumentException("Path must include a directory.", nameof(path));
            Directory.CreateDirectory(directory);

            var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
            var moved = false;
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    65536,
                    FileOptions.Asynchronous))
                {
                    await JsonSerializer.SerializeAsync(stream, value, CrystalflyJson.Options, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(targetPath))
                {
                    File.Replace(temporaryPath, targetPath, targetPath + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporaryPath, targetPath);
                }
                moved = true;
            }
            finally
            {
                if (!moved)
                {
                    File.Delete(temporaryPath);
                }
            }
        }, cancellationToken);

    public static Task<T> ReadAsync<T>(
        string path,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            try
            {
                return await ReadFileAsync<T>(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or FileNotFoundException
                && File.Exists(path + ".bak"))
            {
                return await ReadFileAsync<T>(path + ".bak", cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);

    private static async Task<T> ReadFileAsync<T>(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<T>(stream, CrystalflyJson.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException($"JSON did not contain a {typeof(T).Name} value.");
    }
}
