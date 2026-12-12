using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Crystalfly.Core.Networking;

namespace Crystalfly.App.Downloads;

internal sealed class DownloadRetryPolicy(
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<bool>? isNetworkAvailable = null)
{
    private static readonly int[] RetrySeconds = [2, 10, 30];
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private readonly Func<bool> hasNetwork = isNetworkAvailable ?? NetworkInterface.GetIsNetworkAvailable;

    public static int MaxRetries => RetrySeconds.Length;

    public static bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            OfflineModeException => false,
            TimeoutException or TaskCanceledException or SocketException => true,
            HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError } => true,
            IOException { InnerException: SocketException } => true,
            HttpRequestException request => request.StatusCode is null
                or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)request.StatusCode is >= 500 and <= 599,
            _ => false
        };
    }

    public async Task WaitAsync(
        int retryIndex, Exception failure, INetworkPolicy? policy,
        Action waitingForNetwork, CancellationToken cancellationToken)
    {
        var online = policy?.GetOnlineCancellationToken() ?? default;
        using var linked = online.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, online)
            : null;
        var token = linked?.Token ?? cancellationToken;
        try
        {
            var seconds = failure is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                ? 60 : RetrySeconds[retryIndex];
            await wait(TimeSpan.FromSeconds(seconds), token);
            if (!hasNetwork())
            {
                waitingForNetwork();
                // A disconnected adapter must not burn through the remaining attempts.
                do
                {
                    await wait(TimeSpan.FromSeconds(2), token);
                } while (!hasNetwork());
            }
        }
        catch (OperationCanceledException exception) when (online.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            throw new OfflineTransitionException(exception, online);
        }
    }
}
