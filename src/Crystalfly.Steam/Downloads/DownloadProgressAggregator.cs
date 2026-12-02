namespace Crystalfly.Steam.Downloads;

public sealed class DownloadProgressAggregator
{
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(3);
    private readonly long _totalBytes;
    private readonly Action<SteamDownloadProgress>? _report;
    private readonly TimeProvider _timeProvider;
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private (long Timestamp, long Bytes) _windowStart;
    private readonly object _sync = new();
    private long _completedBytes;
    private long _networkBytes;

    public DownloadProgressAggregator(long totalBytes, Action<SteamDownloadProgress>? report = null)
        : this(totalBytes, report, TimeProvider.System)
    {
    }

    internal DownloadProgressAggregator(
        long totalBytes,
        Action<SteamDownloadProgress>? report,
        TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalBytes);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _totalBytes = totalBytes;
        _report = report;
        _timeProvider = timeProvider;
        _windowStart = (_timeProvider.GetTimestamp(), 0);
    }

    public SteamDownloadProgress CompleteChunk(
        int byteCount,
        string currentFile,
        bool includeInSpeed = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        lock (_sync)
        {
            long completed = checked(_completedBytes + byteCount);
            if (completed > _totalBytes)
                throw new InvalidDataException("Downloaded bytes exceed the manifest size.");

            _completedBytes = completed;
            if (includeInSpeed)
                _networkBytes = checked(_networkBytes + byteCount);
            long now = _timeProvider.GetTimestamp();
            _samples.Enqueue((now, _networkBytes));
            long cutoff = now - checked((long)(SpeedWindow.TotalSeconds * _timeProvider.TimestampFrequency));
            while (_samples.TryPeek(out var oldest) && oldest.Timestamp <= cutoff)
                _windowStart = _samples.Dequeue();

            (long timestamp, long bytes) = _windowStart;
            double elapsedSeconds = _timeProvider.GetElapsedTime(timestamp, now).TotalSeconds;
            double bytesPerSecond = elapsedSeconds > 0
                ? (_networkBytes - bytes) / elapsedSeconds
                : 0;
            var progress = new SteamDownloadProgress(
                completed,
                _totalBytes,
                _totalBytes == 0 ? 1 : (double)completed / _totalBytes,
                currentFile)
            {
                BytesPerSecond = bytesPerSecond
            };
            _report?.Invoke(progress);
            return progress;
        }
    }
}
