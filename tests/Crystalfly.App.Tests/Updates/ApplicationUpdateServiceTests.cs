using System.Net;
using System.Security.Cryptography;
using Crystalfly.App.Updates;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Updates;

namespace Crystalfly.App.Tests.Updates;

public sealed class ApplicationUpdateServiceTests : IDisposable
{
    private static readonly Uri ManifestUri = new("https://github.com/wzxnb2333/Crystalfly/releases/latest/download/update.json");
    private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), $"Crystalfly-update-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task CheckAsync_skips_without_request_when_offline()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy(isOffline: true);
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        var result = await service.CheckAsync(new CrystalflySettings());

        Assert.Equal(ApplicationUpdateCheckStatus.Offline, result.Status);
        Assert.Null(result.Manifest);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_uses_persisted_check_time_after_service_restart()
    {
        var handler = new StubHandler(_ => JsonResponse("signed-manifest"));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2026, 7, 23, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(client, policy, CreateManifest("0.6.1"), timeProvider: timeProvider);

        var first = await service.CheckAsync(new CrystalflySettings());
        var restartedService = CreateService(
            client,
            policy,
            CreateManifest("0.6.1"),
            timeProvider: timeProvider);
        var second = await restartedService.CheckAsync(new CrystalflySettings
        {
            LastUpdateCheckAt = first.CheckedAt
        });
        timeProvider.Advance(TimeSpan.FromDays(1));
        var third = await restartedService.CheckAsync(new CrystalflySettings
        {
            LastUpdateCheckAt = first.CheckedAt
        });

        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, first.Status);
        Assert.Equal(timeProvider.GetUtcNow() - TimeSpan.FromDays(1), first.CheckedAt);
        Assert.Equal(ApplicationUpdateCheckStatus.NotDue, second.Status);
        Assert.Null(second.CheckedAt);
        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, third.Status);
        Assert.Equal(timeProvider.GetUtcNow(), third.CheckedAt);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_skips_when_automatic_checks_are_disabled()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        var result = await service.CheckAsync(new CrystalflySettings
        {
            CheckForUpdates = false
        });

        Assert.Equal(ApplicationUpdateCheckStatus.Disabled, result.Status);
        Assert.Null(result.CheckedAt);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_force_ignores_interval()
    {
        var handler = new StubHandler(_ => JsonResponse("signed-manifest"));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2026, 7, 23, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(client, policy, CreateManifest("0.6.1"), timeProvider: timeProvider);

        var result = await service.CheckAsync(
            new CrystalflySettings
            {
                CheckForUpdates = false,
                LastUpdateCheckAt = timeProvider.GetUtcNow()
            },
            force: true);

        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(timeProvider.GetUtcNow(), result.CheckedAt);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_force_still_skips_when_offline()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy(isOffline: true);
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        var result = await service.CheckAsync(
            new CrystalflySettings
            {
                LastUpdateCheckAt = DateTimeOffset.UtcNow
            },
            force: true);

        Assert.Equal(ApplicationUpdateCheckStatus.Offline, result.Status);
        Assert.Null(result.CheckedAt);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_does_not_treat_future_persisted_time_as_a_recent_check()
    {
        var handler = new StubHandler(_ => JsonResponse("signed-manifest"));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2026, 7, 23, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(client, policy, CreateManifest("0.6.1"), timeProvider: timeProvider);

        var result = await service.CheckAsync(new CrystalflySettings
        {
            LastUpdateCheckAt = timeProvider.GetUtcNow().AddDays(30)
        });

        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_force_allows_user_to_reconsider_a_skipped_version()
    {
        var handler = new StubHandler(_ => JsonResponse("signed-manifest"));
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        var result = await service.CheckAsync(
            new CrystalflySettings { SkippedUpdateVersion = "0.6.1" },
            force: true);

        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_coalesces_concurrent_automatic_checks()
    {
        var handler = new DelayedHandler();
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1"));
        var settings = new CrystalflySettings();

        Task<ApplicationUpdateCheckResult> first = service.CheckAsync(settings);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<ApplicationUpdateCheckResult> second = service.CheckAsync(settings);
        await Task.Delay(50);

        Assert.Equal(1, handler.RequestCount);
        handler.ReleaseResponse.TrySetResult();
        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, (await first).Status);
        Assert.Equal(ApplicationUpdateCheckStatus.NotDue, (await second).Status);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task CheckAsync_reports_version_skipped_by_settings()
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse("signed-manifest")));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        var result = await service.CheckAsync(new CrystalflySettings
        {
            SkippedUpdateVersion = "0.6.1"
        });

        Assert.Equal(ApplicationUpdateCheckStatus.VersionSkipped, result.Status);
        Assert.Null(result.Manifest);
        Assert.NotNull(result.CheckedAt);
    }

    [Fact]
    public async Task CheckAsync_reports_unavailable_without_throwing_when_latest_release_has_no_manifest()
    {
        using var client = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var policy = new NetworkPolicy();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2026, 8, 10, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(client, policy, CreateManifest("1.0.0"), timeProvider);

        var result = await service.CheckAsync(new CrystalflySettings(), force: true);

        Assert.Equal(ApplicationUpdateCheckStatus.Unavailable, result.Status);
        Assert.Equal(timeProvider.GetUtcNow(), result.CheckedAt);
        Assert.Null(result.Manifest);
    }

    [Theory]
    [InlineData("0.6.0")]
    [InlineData("0.5.9")]
    public async Task CheckAsync_reports_up_to_date_for_non_newer_version(string manifestVersion)
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse("signed-manifest")));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest(manifestVersion));

        var result = await service.CheckAsync(new CrystalflySettings());

        Assert.Equal(ApplicationUpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Manifest);
        Assert.NotNull(result.CheckedAt);
    }

    [Fact]
    public async Task DownloadAssetAsync_streams_verified_asset_to_temporary_file()
    {
        byte[] content = [1, 2, 3, 4, 5];
        var asset = CreateAsset(content);
        using var client = new HttpClient(new StubHandler(_ => BinaryResponse(content)));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset));

        string path = await service.DownloadAssetAsync(asset, tempDirectory);

        Assert.StartsWith(Path.GetFullPath(tempDirectory), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(".exe", Path.GetExtension(path));
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Slow_update_resumes_at_the_first_unread_byte_and_verifies_the_whole_file()
    {
        byte[] content = [1, 2, 3, 4, 5, 6];
        var asset = CreateAsset(content);
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var preference = new GitHubRoutePreference();
        var hosts = new List<string>();
        using var policy = new NetworkPolicy();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => GitHubDownloadRoute.Auto,
            new StubHandler(request =>
            {
                hosts.Add(request.RequestUri!.Host);
                if (hosts.Count == 1)
                    return BinaryResponse(new SlowStream([1, 2, 0, 0, 0, 0], time));

                Assert.Equal("bytes=2-", request.Headers.Range?.ToString());
                if (hosts.Count == 2) return BinaryResponse(content); // ignored Range
                var response = BinaryResponse(content[2..]);
                response.StatusCode = HttpStatusCode.PartialContent;
                response.Content.Headers.ContentRange = hosts.Count == 3
                    ? new(1, 4, 6) // incorrect start
                    : new(2, 5, 6);
                return response;
            }), preference));
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset), time);
        var progress = new ProgressRecorder();

        var path = await service.DownloadAssetAsync(asset, tempDirectory, progress);

        Assert.Equal(content, await File.ReadAllBytesAsync(path));
        Assert.Equal(["gh-proxy.org", "ghproxy.net", "ghfast.top", "gh-proxy.com"], hosts);
        Assert.Equal(GitHubDownloadRoute.Mirror, preference.PreferredRoute);
        Assert.True(progress.Values.Select(p => p.BytesReceived).SequenceEqual(
            progress.Values.Select(p => p.BytesReceived).Order()));
        Assert.Equal(content.Length, progress.Values[^1].BytesReceived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slow_update_does_not_continue_switching_after_offline_or_cancel(bool offline)
    {
        byte[] content = [1, 2, 3, 4];
        var asset = CreateAsset(content);
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        using var policy = new NetworkPolicy();
        using var cancel = new CancellationTokenSource();
        var handler = new StubHandler(request =>
        {
            if (request.Headers.Range is null) return BinaryResponse(new SlowStream(content, time));
            if (offline) policy.SetOffline(true);
            else cancel.Cancel();
            throw new OperationCanceledException();
        });
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => GitHubDownloadRoute.Auto, policy, handler));
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset), time);
        Task Download() => service.DownloadAssetAsync(asset, tempDirectory, cancel.Token);
        if (offline) await Assert.ThrowsAsync<OfflineModeException>(Download);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(Download);

        Assert.Equal(2, handler.RequestCount);
        Assert.Empty(Directory.EnumerateFiles(tempDirectory));
    }

    [Theory]
    [InlineData(GitHubDownloadRoute.Auto, "", 5)]
    [InlineData(GitHubDownloadRoute.Direct, "", 1)]
    [InlineData(GitHubDownloadRoute.GhFastTop, "", 1)]
    [InlineData(GitHubDownloadRoute.Auto, "?signature=private", 1)]
    public async Task Slow_update_keeps_the_original_stream_if_resume_is_not_available(
        GitHubDownloadRoute route, string query, int expectedRequests)
    {
        byte[] content = [1, 2, 3, 4, 5, 6];
        var asset = CreateAsset(content);
        asset = asset with { Url = asset.Url + query };
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        using var policy = new NetworkPolicy();
        var handler = new StubHandler(request =>
        {
            if (query.Length > 0) Assert.Equal("github.com", request.RequestUri!.Host);
            return BinaryResponse(new SlowStream(content, time));
        });
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => route, handler));
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset), time);

        var path = await service.DownloadAssetAsync(asset, tempDirectory);

        Assert.Equal(content, await File.ReadAllBytesAsync(path));
        Assert.Equal(expectedRequests, handler.RequestCount);
    }

    [Fact]
    public async Task Slow_update_rejects_a_corrupt_resumed_tail_and_removes_the_temporary_file()
    {
        byte[] content = [1, 2, 3, 4];
        var asset = CreateAsset(content);
        var time = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        using var policy = new NetworkPolicy();
        var handler = new StubHandler(request =>
        {
            if (request.Headers.Range is null) return BinaryResponse(new SlowStream(content, time));
            var response = BinaryResponse(new byte[] { 9, 9 });
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new(2, 3, 4);
            return response;
        });
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => GitHubDownloadRoute.Auto, handler));
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset), time);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAssetAsync(asset, tempDirectory));
        Assert.Equal(2, handler.RequestCount);
        Assert.Empty(Directory.EnumerateFiles(tempDirectory));
    }

    [Fact]
    public async Task DownloadAssetAsync_reports_download_and_verification_progress()
    {
        byte[] content = [1, 2, 3, 4, 5];
        var asset = CreateAsset(content);
        using var client = new HttpClient(new StubHandler(_ => BinaryResponse(content)));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset));
        var progress = new ProgressRecorder();

        string path = await service.DownloadAssetAsync(asset, tempDirectory, progress);

        Assert.Contains(progress.Values, value =>
            value.Stage == ApplicationUpdateProgressStage.Downloading
            && value.BytesReceived == content.Length
            && value.TotalBytes == content.Length);
        Assert.Equal(ApplicationUpdateProgressStage.Verifying, progress.Values[^1].Stage);
        File.Delete(path);
    }

    [Fact]
    public async Task Manifest_and_asset_requests_use_their_separate_clients()
    {
        byte[] content = [7, 8, 9];
        var manifestHandler = new StubHandler(_ => JsonResponse("signed-manifest"));
        var assetHandler = new StubHandler(_ => BinaryResponse(content));
        using var manifestClient = new HttpClient(manifestHandler);
        using var assetClient = new HttpClient(assetHandler);
        using var policy = new NetworkPolicy();
        var asset = CreateAsset(content);
        var service = new ApplicationUpdateService(
            manifestClient,
            assetClient,
            policy,
            ManifestUri,
            new Version(0, 6, 0),
            _ => CreateManifest("0.6.1", asset),
            TimeProvider.System);

        await service.CheckAsync(new CrystalflySettings());
        string path = await service.DownloadAssetAsync(asset, tempDirectory);

        Assert.Equal(1, manifestHandler.RequestCount);
        Assert.Equal(1, assetHandler.RequestCount);
        File.Delete(path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadAssetAsync_deletes_temporary_file_when_validation_fails(bool wrongSize)
    {
        byte[] content = [1, 2, 3, 4, 5];
        var valid = CreateAsset(content);
        var asset = valid with
        {
            Size = wrongSize ? valid.Size + 1 : valid.Size,
            Sha256 = wrongSize ? valid.Sha256 : new string('0', 64)
        };
        using var client = new HttpClient(new StubHandler(_ => BinaryResponse(content)));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.DownloadAssetAsync(asset, tempDirectory));

        Assert.Empty(Directory.EnumerateFiles(tempDirectory));
    }

    [Fact]
    public async Task DownloadAssetAsync_deletes_temporary_file_when_cancelled()
    {
        byte[] content = [1, 2, 3, 4, 5];
        var asset = CreateAsset(content);
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAfterFirstReadStream(content, cancellation);
        using var client = new HttpClient(new StubHandler(_ => BinaryResponse(stream)));
        using var policy = new NetworkPolicy();
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadAssetAsync(asset, tempDirectory, cancellation.Token));

        Assert.Empty(Directory.EnumerateFiles(tempDirectory));
    }

    [Fact]
    public async Task Stalled_manifest_body_times_out_and_releases_the_next_check()
    {
        var first = true;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            if (!first) return JsonResponse("retry");
            first = false;
            return BinaryResponse(new StalledBody());
        })) { Timeout = TimeSpan.FromMilliseconds(500) };
        using var policy = new NetworkPolicy();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = CreateService(client, policy, CreateManifest("0.6.1"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.CheckAsync(new CrystalflySettings(), cancellationToken: limit.Token));
        var result = await service.CheckAsync(new CrystalflySettings(), cancellationToken: limit.Token);

        Assert.Equal(ApplicationUpdateCheckStatus.UpdateAvailable, result.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stalled_asset_returns_dialog_to_retry_and_removes_partial_file(bool stallHeaders)
    {
        byte[] content = [1, 2, 3];
        using var client = new HttpClient(new StalledFirstRequest(stallHeaders, content))
            { Timeout = TimeSpan.FromMilliseconds(500) };
        using var policy = new NetworkPolicy();
        var asset = CreateAsset(content);
        var service = CreateService(client, policy, CreateManifest("0.6.1", asset));
        var dialog = new ApplicationUpdateDialogViewModel(new LocalizationViewModel(), "0.6.1", "notes",
            async (progress, token) =>
            {
                await service.DownloadAssetAsync(asset, tempDirectory, progress, token);
                return true;
            });

        await dialog.UpdateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ApplicationUpdateDialogState.Failed, dialog.State);
        Assert.True(dialog.CanStartUpdate);
        Assert.False(dialog.CanCancel);
        Assert.Empty(Directory.EnumerateFiles(tempDirectory));
        await dialog.UpdateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ApplicationUpdateDialogState.StartingUpdater, dialog.State);
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(Directory.EnumerateFiles(tempDirectory))));
    }

    private sealed class StalledFirstRequest(bool stallHeaders, byte[] content) : HttpMessageHandler
    {
        private bool first = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!first) return BinaryResponse(content);
            first = false;
            if (stallHeaders) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return BinaryResponse(new StalledBody());
        }
    }

    private sealed class StalledBody() : MemoryStream(new byte[3])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDirectory))
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static ApplicationUpdateService CreateService(
        HttpClient client,
        INetworkPolicy policy,
        UpdateManifest manifest,
        TimeProvider? timeProvider = null) =>
        new(
            client,
            policy,
            ManifestUri,
            new Version(0, 6, 0),
            _ => manifest,
            timeProvider ?? TimeProvider.System);

    private static UpdateManifest CreateManifest(string version, UpdateAsset? asset = null) => new()
    {
        Channel = "stable",
        Version = version,
        PublishedAt = new DateTimeOffset(2026, 7, 23, 0, 0, 0, TimeSpan.Zero),
        NotesMarkdown = "notes",
        Assets = asset is null ? [] : [asset]
    };

    private static UpdateAsset CreateAsset(byte[] content) => new()
    {
        Kind = UpdateAssetKind.Installer,
        Runtime = "win-x64",
        Url = "https://github.com/wzxnb2333/Crystalfly/releases/download/v0.6.1/Crystalfly.exe",
        Size = content.LongLength,
        Sha256 = Convert.ToHexString(SHA256.HashData(content))
    };

    private sealed class ProgressRecorder : IProgress<ApplicationUpdateProgress>
    {
        public List<ApplicationUpdateProgress> Values { get; } = [];

        public void Report(ApplicationUpdateProgress value) => Values.Add(value);
    }

    private static HttpResponseMessage JsonResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content)
    };

    private static HttpResponseMessage BinaryResponse(byte[] content) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(content)
    };

    private static HttpResponseMessage BinaryResponse(Stream content) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(content)
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responseFactory(request));
        }
    }

    private sealed class DelayedHandler : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public TaskCompletionSource RequestStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseResponse { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            RequestStarted.TrySetResult();
            await ReleaseResponse.Task.WaitAsync(cancellationToken);
            return JsonResponse("signed-manifest");
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
        public override long GetTimestamp() => utcNow.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan value) => utcNow += value;
    }

    private sealed class SlowStream(byte[] content, TestTimeProvider time) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            return base.ReadAsync(buffer[..1], cancellationToken);
        }
    }

    private sealed class CancelAfterFirstReadStream(
        byte[] content,
        CancellationTokenSource cancellation) : MemoryStream(content)
    {
        private bool read;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!read)
            {
                read = true;
                int count = await base.ReadAsync(buffer[..1], cancellationToken);
                cancellation.Cancel();
                return count;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
