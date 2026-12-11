namespace Crystalfly.App.Services;

/// <summary>
/// Thread-safe broadcast wake signal that lets waiters return immediately when a
/// relevant state transition occurs instead of sleeping for the full poll interval.
/// </summary>
internal sealed class AsyncWakeSignal
{
    private TaskCompletionSource waiter = CreateWaiter();

    public Task CaptureWaitTask() => Volatile.Read(ref waiter).Task;

    public void Signal()
    {
        var previous = Interlocked.Exchange(ref waiter, CreateWaiter());
        previous.TrySetResult();
    }

    public async Task WaitOrDelayAsync(Task capturedWait, TimeSpan fallbackDelay, CancellationToken cancellationToken)
    {
        if (capturedWait.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(fallbackDelay, delayCancellation.Token);
        var completed = await Task.WhenAny(capturedWait, delayTask);
        if (completed == capturedWait)
        {
            await delayCancellation.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        await delayTask;
    }

    private static TaskCompletionSource CreateWaiter() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
