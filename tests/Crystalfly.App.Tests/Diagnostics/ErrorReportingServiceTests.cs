using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Crystalfly.App.Diagnostics;
using Crystalfly.Core.Diagnostics;

namespace Crystalfly.App.Tests.Diagnostics;

public sealed class ErrorReportingServiceTests : IDisposable
{
    internal const string TestDsn = "https://public@errors.example.invalid/1";
    private readonly string root = Path.Combine(Path.GetTempPath(), "Crystalfly-Reporting-" + Guid.NewGuid());

    [Fact]
    public async Task Only_sanitized_whitelisted_fields_reach_wire_and_disk()
    {
        var handler = new Recorder();
        using var service = new ErrorReportingService(root, TestDsn, "1.2.3+abc", () => handler);
        service.Configure(true, false);
        service.Capture(SensitiveException(), ErrorOperation.SaveWrite);
        await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await service.FlushAsync(TimeSpan.FromSeconds(2));
        var bytes = Assert.Single(handler.Requests);
        Assert.True(ReportingWirePolicy.IsAllowed(bytes), Encoding.UTF8.GetString(bytes));
        AssertSanitized(Encoding.UTF8.GetString(bytes));
        AssertSanitized(Encoding.UTF8.GetString(service.Export()));
        var delivered = Assert.Single(service.ReadReports());
        Assert.Equal(ReportUploadResult.AlreadySent, await service.UploadAsync(delivered, CancellationToken.None));
        Assert.Single(handler.Requests);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            AssertSanitized(await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_upload_sends_only_the_previewed_report_and_remembers_acknowledgement(bool manualOnly)
    {
        var handler = new Recorder();
        using var service = new ErrorReportingService(root, TestDsn, "1.2.3+abc", () => handler, manualOnly);
        service.Configure(enabled: manualOnly, offline: false);
        service.Capture(SensitiveException(), ErrorOperation.SaveWrite);
        service.Capture(new IOException(), ErrorOperation.Install);
        var chosen = service.ReadReports().Single(item => item.Operation == ErrorOperation.SaveWrite);
        Assert.Empty(handler.Requests);
        Assert.Equal(ReportUploadResult.Accepted, await service.UploadAsync(chosen, CancellationToken.None));
        var wire = Assert.Single(handler.Requests);
        Assert.True(ReportingWirePolicy.IsAllowed(wire));
        AssertSanitized(Encoding.UTF8.GetString(wire));
        using var payload = JsonDocument.Parse(Encoding.UTF8.GetString(wire).Split('\n')[2]);
        var body = payload.RootElement;
        Assert.Equal(chosen.Id.ToString("N"), body.GetProperty("event_id").GetString());
        Assert.Equal("SaveWrite", body.GetProperty("tags").GetProperty("operation").GetString());
        Assert.Equal(chosen.Timestamp, body.GetProperty("timestamp").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.Empty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        service.Capture(new IOException(), ErrorOperation.Download);
        Assert.Single(handler.Requests);
        using var reopened = new ErrorReportingService(root, TestDsn, "1.2.4", () => handler);
        reopened.Configure(false, false);
        Assert.Equal(chosen.Id, Assert.Single(reopened.ReadReports(), item => item.Uploaded).Id);
        Assert.Equal(ReportUploadResult.AlreadySent, await reopened.UploadAsync(chosen, CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    public async Task Manual_upload_does_not_queue_or_claim_success_after_rejection(int status, bool deferred)
    {
        var handler = new Recorder(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(false, false);
        service.Capture(new IOException(), ErrorOperation.Download);
        var result = await service.UploadAsync(Assert.Single(service.ReadReports()), CancellationToken.None);
        Assert.Equal(deferred ? ReportUploadResult.RetryLater : ReportUploadResult.Failed, result);
        Assert.False(Assert.Single(service.ReadReports()).Uploaded);
        Assert.Empty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Manual_upload_rechecks_preview_and_stops_on_offline_transition()
    {
        var handler = new Recorder(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Capture(new IOException(), ErrorOperation.Download);
        var chosen = Assert.Single(service.ReadReports());
        service.Configure(false, false, settingsReady: false);
        Assert.Equal(ReportUploadResult.Unavailable, await service.UploadAsync(chosen, CancellationToken.None));
        service.Configure(false, true);
        Assert.Equal(ReportUploadResult.Unavailable, await service.UploadAsync(chosen, CancellationToken.None));
        service.Configure(false, false);
        Assert.Equal(ReportUploadResult.Changed, await service.UploadAsync(chosen with { Release = "2.0" }, CancellationToken.None));
        Assert.Empty(handler.Requests);
        var sending = service.UploadAsync(chosen, CancellationToken.None);
        await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ReportUploadResult.RetryLater, await service.UploadAsync(chosen, CancellationToken.None));
        service.Configure(false, true);
        Assert.Equal(ReportUploadResult.Unavailable, await sending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(handler.Requests);
        Assert.False(Assert.Single(service.ReadReports()).Uploaded);
    }

    [Fact]
    public async Task Offline_and_unreadable_settings_never_send_and_off_clears_queue()
    {
        var handler = new Recorder();
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(true, false, settingsReady: false);
        service.Capture(new IOException(), ErrorOperation.Settings);
        Assert.Empty(handler.Requests);
        service.Configure(true, true);
        service.Capture(new IOException(), ErrorOperation.Download);
        await service.FlushAsync(TimeSpan.FromMilliseconds(700));
        Assert.Empty(handler.Requests);
        Assert.NotEmpty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        service.Configure(false, false);
        Assert.Empty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        Assert.NotEqual("[]", Encoding.UTF8.GetString(service.Export()));
    }

    [Fact]
    public async Task Restart_replays_only_sdk_queue_after_returning_online()
    {
        using (var offline = new ErrorReportingService(root, TestDsn, "1.0"))
        {
            offline.Configure(true, true);
            offline.Capture(new IOException(), ErrorOperation.Install);
            await offline.FlushAsync(TimeSpan.FromMilliseconds(700));
        }
        var handler = new Recorder();
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(true, false);
        await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await service.FlushAsync(TimeSpan.FromSeconds(2));
        Assert.Single(handler.Requests);
        Assert.Empty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Disabling_cancels_in_flight_request_and_clears_pending_cache()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Recorder(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(true, false);
        service.Capture(new IOException(), ErrorOperation.Install);
        await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        service.Configure(false, false);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        service.Capture(new InvalidOperationException(), ErrorOperation.Download);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Server_failures_back_off_without_recursive_reports(int status)
    {
        var handler = new Recorder(_ =>
        {
            if (status == 0) throw new TaskCanceledException("timeout");
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.TryAddWithoutValidation("Retry-After", "120");
            return Task.FromResult(response);
        });
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(true, false);
        service.Capture(new IOException(), ErrorOperation.Download);
        await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await service.FlushAsync(TimeSpan.FromMilliseconds(700));
        service.Capture(new InvalidOperationException(), ErrorOperation.Install);
        await service.FlushAsync(TimeSpan.FromMilliseconds(700));
        Assert.Single(handler.Requests);
        Assert.NotEmpty(Directory.GetFiles(root, "*.envelope", SearchOption.AllDirectories));
        using var json = System.Text.Json.JsonDocument.Parse(service.Export());
        Assert.Equal(2, json.RootElement.GetArrayLength());
    }

    [Fact]
    public void Unconfigured_source_build_can_export_without_creating_network_client()
    {
        Assert.Empty(ErrorReportingRuntime.GetMetadata("ErrorReportingDsn"));
        using var service = new ErrorReportingService(root, null, "1.0", () => throw new InvalidOperationException("Network forbidden"));
        service.Configure(true, false);
        service.Capture(SensitiveException(), ErrorOperation.Download);
        Assert.False(service.IsConfigured);
        Assert.Contains("SaveSensitive", Encoding.UTF8.GetString(service.Export()));
        Assert.False(ErrorReportingService.ValidateDsn("http://public@host.invalid/1"));
        Assert.False(ErrorReportingService.ValidateDsn("https://public:private@host.invalid/1"));
        Assert.False(ErrorReportingService.ValidateDsn("https://public@host.invalid/1?token=secret"));
    }

    [Fact]
    public async Task Failed_preferences_reload_pauses_an_already_initialized_reporter()
    {
        var handler = new Recorder();
        using var service = new ErrorReportingService(root, TestDsn, "1.0", () => handler);
        service.Configure(true, false);
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "settings.json"), "broken");
        var viewModel = new Crystalfly.App.ViewModels.MainViewModel(root, errorReporterOverride: service);
        try
        {
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => viewModel.InitializeAsync());
            service.Capture(new IOException(), ErrorOperation.Settings);
            await service.FlushAsync(TimeSpan.FromMilliseconds(100));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            // Disposal observes the failed initialization task by design.
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => viewModel.DisposeAsync().AsTask());
        }
    }

    private static Exception SensitiveException()
    {
        try { SaveSensitive(); return new Exception(); }
        catch (IOException exception) { return exception; }
    }
    private static void SaveSensitive() => throw new IOException(@"C:\Users\Alice\user1.dat Bearer secret https://example.invalid/?token=secret");
    private static void AssertSanitized(string text)
    {
        foreach (var forbidden in new[] { "Alice", "secret", "user1.dat", "access_token", "server_name", "\"user\"", "\"request\"", "breadcrumbs", "environment_variables" })
            Assert.DoesNotContain(forbidden, text);
    }

    internal sealed class Recorder(Func<CancellationToken, Task<HttpResponseMessage>>? respond = null) : HttpMessageHandler
    {
        internal ConcurrentQueue<byte[]> Requests { get; } = new();
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Enqueue(await request.Content!.ReadAsByteArrayAsync(token));
            Arrived.TrySetResult();
            return respond is null ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") } : await respond(token);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
