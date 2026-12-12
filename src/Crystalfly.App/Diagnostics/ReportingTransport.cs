using System.Globalization;
using System.Net;
using System.Text.Json;
using Crystalfly.Core.Diagnostics;
using Sentry;
using Sentry.Extensibility;
using Sentry.Http;
using Sentry.Protocol.Envelopes;

namespace Crystalfly.App.Diagnostics;

internal enum ReportUploadResult { Accepted, AlreadySent, Unavailable, Changed, RetryLater, Failed }

// Only automatic delivery uses the SDK queue. Both paths share the wire policy and backoff.
internal sealed class ReportingTransport(SentryOptions options, ReportingNetworkGate gate,
    HttpClient client, Func<bool> cacheIsSafe, LocalErrorReportStore store) : HttpTransportBase(options), ITransport
{
    private int failures;

    public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        await gate.WaitForNetworkOnlineAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, gate.RequestCancellation);
        await SendOnceAsync(envelope, null, linked.Token).ConfigureAwait(false);
    }

    internal async Task<ReportUploadResult> SendOnceAsync(Envelope envelope, ErrorReport? preview, CancellationToken token)
    {
        await gate.Delivery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (preview is null && (!gate.Online || !cacheIsSafe())) throw new OperationCanceledException(token);
            if (gate.IsDeferred) return ReportUploadResult.RetryLater;
            if (envelope.TryGetEventId() is not { } id) return ReportUploadResult.Changed;
            var report = store.Read(DateTimeOffset.UtcNow).FirstOrDefault(item => item.Id == (Guid)id);
            if (report?.Uploaded == true) return ReportUploadResult.AlreadySent;
            // A selected record may have expired or been replaced while the preview was open.
            if (preview is not null && (report is null || JsonSerializer.Serialize(report, ErrorReport.JsonOptions)
                != JsonSerializer.Serialize(preview, ErrorReport.JsonOptions))) return ReportUploadResult.Changed;
            return await SendCheckedAsync(envelope, (Guid)id, token).ConfigureAwait(false);
        }
        finally { gate.Delivery.Release(); }
    }

    private async Task<ReportUploadResult> SendCheckedAsync(Envelope envelope, Guid id, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await envelope.SerializeAsync(buffer, null, token).ConfigureAwait(false);
        if (buffer.Length > ErrorReport.MaxBytes || !ReportingWirePolicy.IsAllowed(buffer.ToArray()))
            return ReportUploadResult.Changed;
        using var processed = ProcessEnvelope(envelope);
        if (processed.Items.Count == 0) return ReportUploadResult.RetryLater;
        try
        {
            using var request = CreateRequest(processed);
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (response.Headers.TryGetValues("X-Sentry-Rate-Limits", out var quotas))
            {
                foreach (var quota in string.Join(',', quotas).Split(','))
                {
                    if (double.TryParse(quota.Split(':')[0], CultureInfo.InvariantCulture, out var seconds)
                        && double.IsFinite(seconds) && seconds > 0)
                        gate.Defer(TimeSpan.FromSeconds(Math.Min(seconds, 7 * 24 * 3600)));
                }
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1);
                gate.Defer(delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(1));
                throw new HttpRequestException("Error reporting is rate limited.");
            }
            if ((int)response.StatusCode >= 500) throw new HttpRequestException("Error reporting service unavailable.");
            await HandleResponseAsync(response, processed, token).ConfigureAwait(false);
            failures = 0;
            if (!response.IsSuccessStatusCode) return ReportUploadResult.Failed;
            try { store.MarkUploaded(id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Already accepted. */ }
            return ReportUploadResult.Accepted;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            DeferRetry();
            throw new HttpRequestException("Error reporting timed out.");
        }
        catch (HttpRequestException)
        {
            DeferRetry();
            throw;
        }
    }

    private void DeferRetry() => gate.Defer(TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(failures++, 6)))));
}
