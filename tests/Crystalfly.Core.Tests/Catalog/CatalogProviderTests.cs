using System.Net;
using System.Text;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Tests.Catalog;

public sealed class CatalogProviderTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"crystalfly-catalog-{Guid.NewGuid():N}");

    [Fact]
    public async Task Load_merges_remote_catalog_and_updates_cache()
    {
        var remote = CreateCatalog("1.5.12620.0", "1001");
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(CrystalflyJson.Serialize(remote), Encoding.UTF8, "application/json")
        }));
        var cachePath = Path.Combine(directory, "catalog.json");

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);

        Assert.Contains(result.Builds, build => build.Id == "1.2.2.1");
        Assert.Equal("1001", result.Builds.Single(build => build.Id == "1.5.12620.0").ManifestId);
        Assert.Equal("1001", (await AtomicJsonStore.ReadAsync<GameCatalog>(cachePath)).Builds.Single().ManifestId);
    }

    [Fact]
    public async Task Load_filters_unknown_remote_builds_and_dependent_content_before_caching()
    {
        var known = CreateCatalog("1.5.12620.0", "1001").Builds[0];
        var unknown = new GameBuild
        {
            Id = "future-build",
            DisplayVersion = "Future",
            DepotId = 367521,
            ManifestId = "9999",
            ExecutableSha256 = new string('0', 64),
            GlobalGameManagersSha256 = new string('0', 64)
        };
        var unknownLoader = Loader(
            "https://example.invalid/future-loader.zip",
            new string('0', 64),
            1) with
        {
            Id = "future-loader",
            SupportedBuildIds = [unknown.Id]
        };
        var remote = new GameCatalog
        {
            Builds = [known, unknown],
            Channels =
            [
                new GameChannel { Name = "latest", BuildId = known.Id },
                new GameChannel { Name = "future", BuildId = unknown.Id }
            ],
            Loaders = [unknownLoader],
            Mods =
            [
                Mod("future-mod", unknownLoader.Id, [unknown.Id])
            ],
            SpeedrunAssets =
            [
                new SpeedrunAsset
                {
                    Id = "future-tool",
                    Name = "Future tool",
                    Version = "1",
                    DownloadUrl = "https://example.invalid/future-tool.zip",
                    SizeBytes = 1,
                    Sha256 = new string('0', 64),
                    SupportedBuildIds = [unknown.Id]
                }
            ],
            SpeedrunTemplates =
            [
                new SpeedrunTemplate
                {
                    Id = "future-template",
                    Name = "Future template",
                    BuildId = unknown.Id
                }
            ]
        };
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(CrystalflyJson.Serialize(remote), Encoding.UTF8, "application/json")
        }));
        var cachePath = Path.Combine(directory, "catalog.json");

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);
        var cached = await AtomicJsonStore.ReadAsync<GameCatalog>(cachePath);

        Assert.DoesNotContain(result.Builds, build => build.Id == unknown.Id);
        Assert.DoesNotContain(result.Channels, channel => channel.BuildId == unknown.Id);
        Assert.DoesNotContain(result.Loaders, loader => loader.Id == unknownLoader.Id);
        Assert.DoesNotContain(result.Mods, mod => mod.Id == "future-mod");
        Assert.DoesNotContain(result.SpeedrunAssets, asset => asset.Id == "future-tool");
        Assert.DoesNotContain(result.SpeedrunTemplates, template => template.Id == "future-template");
        Assert.DoesNotContain(cached.Builds, build => build.Id == unknown.Id);
        Assert.DoesNotContain(cached.Channels, channel => channel.BuildId == unknown.Id);
        Assert.DoesNotContain(cached.Loaders, loader => loader.Id == unknownLoader.Id);
        Assert.DoesNotContain(cached.Mods, mod => mod.Id == "future-mod");
    }

    [Fact]
    public void Validate_resolved_catalog_rejects_cross_loader_dependencies()
    {
        var invalid = InvalidCatalog("dependency-loader-mismatch");

        Assert.Throws<InvalidDataException>(() => CatalogProvider.ValidateResolved(invalid));
    }

    [Fact]
    public void Merge_custom_catalogs_skips_only_invalid_source_and_preserves_reason()
    {
        var valid = CustomCatalogSource.Namespace("valid", new GameCatalog
        {
            Mods = [OfficialMod("Valid")]
        });
        var invalid = CustomCatalogSource.Namespace("invalid", new GameCatalog
        {
            Mods = [OfficialMod("Broken") with { SupportedBuildIds = ["1.2.2.1"] }]
        });

        var result = CatalogProvider.MergeCustomCatalogs(
            EmbeddedCatalog.Load(),
            [invalid, valid]);

        Assert.Contains(result.Catalog.Mods, mod => mod.Id == "custom:valid:Valid");
        Assert.DoesNotContain(result.Catalog.Mods, mod => mod.Id == "custom:invalid:Broken");
        Assert.Contains(result.RejectedReasons, reason => reason.Contains("not supported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_uses_safe_cache_metadata_and_embedded_fallback_when_remote_is_unavailable()
    {
        var cachePath = Path.Combine(directory, "catalog.json");
        var cached = CreateCatalog("cached-build", "1002") with
        {
            Channels =
            [
                new GameChannel { Name = "cached-channel", BuildId = "1.2.2.1" },
                new GameChannel { Name = "invalid-channel", BuildId = "cached-build" }
            ]
        };
        await AtomicJsonStore.WriteAsync(cachePath, cached);
        using var client = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);

        Assert.Contains(result.Builds, build => build.Id == "1.2.2.1");
        Assert.DoesNotContain(result.Builds, build => build.Id == "cached-build");
        Assert.Contains(result.Channels, channel => channel.Name == "cached-channel");
        Assert.DoesNotContain(result.Channels, channel => channel.Name == "invalid-channel");
    }

    [Fact]
    public async Task Load_uses_embedded_fallback_when_remote_times_out()
    {
        using var client = new HttpClient(new StubHandler(_ => throw new TaskCanceledException("timeout")));

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            Path.Combine(directory, "catalog.json"),
            client);

        Assert.Contains(result.Builds, build => build.Id == "1.2.2.1");
    }

    [Fact]
    public async Task Load_uses_cache_while_offline_without_reaching_transport()
    {
        var cachePath = Path.Combine(directory, "catalog.json");
        await AtomicJsonStore.WriteAsync(cachePath, new GameCatalog
        {
            Channels = [new GameChannel { Name = "offline-cache", BuildId = "1.2.2.1" }]
        });
        var transport = new StubHandler(_ => throw new InvalidOperationException("Transport reached."));
        var policy = new NetworkPolicy(isOffline: true);
        using var client = new HttpClient(new NetworkPolicyHandler(policy, transport));

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);

        Assert.Contains(result.Channels, channel => channel.Name == "offline-cache");
        Assert.Equal(0, transport.RequestCount);
    }

    [Fact]
    public async Task Load_propagates_caller_cancellation()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new AsyncStubHandler(async (_, cancellationToken) =>
        {
            requestStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var cancellation = new CancellationTokenSource();
        var load = CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            Path.Combine(directory, "catalog.json"),
            client,
            cancellationToken: cancellation.Token);

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            load.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Load_uses_valid_backup_when_offline_and_cache_primary_is_missing()
    {
        var cachePath = Path.Combine(directory, "catalog.json");
        await AtomicJsonStore.WriteAsync(cachePath + ".bak", new GameCatalog
        {
            Channels = [new GameChannel { Name = "offline-backup", BuildId = "1.2.2.1" }]
        });
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var result = await CatalogProvider.LoadAsync(new Uri("https://example.invalid/catalog.json"), cachePath, client);

        Assert.Contains(result.Channels, channel => channel.Name == "offline-backup");
        Assert.False(File.Exists(cachePath));
    }

    [Fact]
    public async Task Load_uses_validated_remote_when_cache_directory_cannot_be_created()
    {
        Directory.CreateDirectory(directory);
        var cacheDirectory = Path.Combine(directory, "unavailable");
        await File.WriteAllTextAsync(cacheDirectory, "not a directory");
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(CrystalflyJson.Serialize(CreateCatalog("1.5.12620.0", "1004")),
                Encoding.UTF8, "application/json")
        }));

        var result = await CatalogProvider.LoadAsync(new Uri("https://example.invalid/catalog.json"),
            Path.Combine(cacheDirectory, "catalog.json"), client);

        Assert.Contains(result.Builds, build => build.Id == "1.5.12620.0" && build.ManifestId == "1004");
        Assert.Equal("not a directory", await File.ReadAllTextAsync(cacheDirectory));
    }

    [Fact]
    public async Task Load_does_not_merge_stale_cache_entries_when_remote_succeeds()
    {
        var cachePath = Path.Combine(directory, "catalog.json");
        await AtomicJsonStore.WriteAsync(cachePath, CreateCatalog("stale-build", "1003"));
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                CrystalflyJson.Serialize(CreateCatalog("1.5.12620.0", "1004")),
                Encoding.UTF8,
                "application/json")
        }));

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);

        Assert.DoesNotContain(result.Builds, build => build.Id == "stale-build");
        Assert.Contains(result.Builds, build =>
            build.Id == "1.5.12620.0" && build.ManifestId == "1004");
    }

    [Theory]
    [InlineData("schema-version")]
    [InlineData("dangling-channel")]
    [InlineData("insecure-loader")]
    [InlineData("invalid-hash")]
    [InlineData("null-hash")]
    [InlineData("nonpositive-size")]
    [InlineData("dangling-mod-loader")]
    [InlineData("dangling-mod-dependency")]
    [InlineData("mod-build-not-supported-by-loader")]
    [InlineData("dependency-loader-mismatch")]
    [InlineData("dependency-build-mismatch")]
    [InlineData("duplicate-build")]
    [InlineData("null-builds")]
    public async Task Load_rejects_invalid_remote_catalog_without_overwriting_cache(string invalidKind)
    {
        var cachePath = Path.Combine(directory, "catalog.json");
        var cached = new GameCatalog
        {
            Channels = [new GameChannel { Name = "cached-channel", BuildId = "1.2.2.1" }]
        };
        await AtomicJsonStore.WriteAsync(cachePath, cached);
        var cacheBefore = await File.ReadAllBytesAsync(cachePath);
        var remote = InvalidCatalog(invalidKind);
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(CrystalflyJson.Serialize(remote), Encoding.UTF8, "application/json")
        }));

        var result = await CatalogProvider.LoadAsync(
            new Uri("https://example.invalid/catalog.json"),
            cachePath,
            client);

        Assert.Contains(result.Channels, channel => channel.Name == "cached-channel");
        Assert.DoesNotContain(result.Builds, build => build.Id == "remote-build");
        Assert.Equal(cacheBefore, await File.ReadAllBytesAsync(cachePath));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static GameCatalog CreateCatalog(string id, string manifestId) => new()
    {
        Builds =
        [
            new GameBuild
            {
                Id = id,
                DisplayVersion = id,
                DepotId = 367521,
                ManifestId = manifestId,
                ExecutableSha256 = new string('A', 64),
                GlobalGameManagersSha256 = new string('B', 64)
            }
        ]
    };

    private static GameCatalog InvalidCatalog(string kind)
    {
        var catalog = CreateCatalog("remote-build", "1006");
        return kind switch
        {
            "schema-version" => catalog with { SchemaVersion = 2 },
            "dangling-channel" => catalog with
            {
                Channels = [new GameChannel { Name = "latest", BuildId = "missing-build" }]
            },
            "insecure-loader" => catalog with
            {
                Loaders = [Loader("http://example.invalid/loader.zip", new string('A', 64), 1)]
            },
            "invalid-hash" => catalog with
            {
                Loaders = [Loader("https://example.invalid/loader.zip", "invalid", 1)]
            },
            "null-hash" => catalog with
            {
                Loaders = [Loader("https://example.invalid/loader.zip", null!, 1)]
            },
            "nonpositive-size" => catalog with
            {
                Loaders = [Loader("https://example.invalid/loader.zip", new string('A', 64), 0)]
            },
            "dangling-mod-loader" => catalog with
            {
                Mods =
                [
                    new ModManifest
                    {
                        Id = "mod",
                        Name = "Mod",
                        Version = "1",
                        DownloadUrl = "https://example.invalid/mod.zip",
                        SizeBytes = 1,
                        Sha256 = new string('A', 64),
                        LoaderId = "missing-loader",
                        SupportedBuildIds = ["remote-build"]
                    }
                ]
            },
            "dangling-mod-dependency" => catalog with
            {
                Loaders = [Loader("https://example.invalid/loader.zip", new string('A', 64), 1)],
                Mods =
                [
                    new ModManifest
                    {
                        Id = "mod",
                        Name = "Mod",
                        Version = "1",
                        DownloadUrl = "https://example.invalid/mod.zip",
                        SizeBytes = 1,
                        Sha256 = new string('A', 64),
                        LoaderId = "loader",
                        SupportedBuildIds = ["remote-build"],
                        Dependencies = ["missing-mod"]
                    }
                ]
            },
            "mod-build-not-supported-by-loader" => catalog with
            {
                Builds =
                [
                    catalog.Builds[0],
                    catalog.Builds[0] with { Id = "loader-build", ManifestId = "1008" }
                ],
                Loaders =
                [
                    Loader("https://example.invalid/loader.zip", new string('A', 64), 1) with
                    {
                        SupportedBuildIds = ["loader-build"]
                    }
                ],
                Mods = [Mod("root", "loader", ["remote-build"])]
            },
            "dependency-loader-mismatch" => catalog with
            {
                Loaders =
                [
                    Loader("https://example.invalid/loader.zip", new string('A', 64), 1),
                    Loader("https://example.invalid/other-loader.zip", new string('B', 64), 1) with
                    {
                        Id = "other-loader"
                    }
                ],
                Mods =
                [
                    Mod("root", "loader", ["remote-build"], ["dependency"]),
                    Mod("dependency", "other-loader", ["remote-build"])
                ]
            },
            "dependency-build-mismatch" => catalog with
            {
                Builds =
                [
                    catalog.Builds[0],
                    catalog.Builds[0] with { Id = "other-build", ManifestId = "1009" }
                ],
                Loaders =
                [
                    Loader("https://example.invalid/loader.zip", new string('A', 64), 1) with
                    {
                        SupportedBuildIds = ["remote-build", "other-build"]
                    }
                ],
                Mods =
                [
                    Mod("root", "loader", ["remote-build"], ["dependency"]),
                    Mod("dependency", "loader", ["remote-build", "other-build"], ["leaf"]),
                    Mod("leaf", "loader", ["other-build"])
                ]
            },
            "duplicate-build" => catalog with
            {
                Builds = [catalog.Builds[0], catalog.Builds[0] with { ManifestId = "1007" }]
            },
            "null-builds" => catalog with { Builds = null! },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static LoaderManifest Loader(string url, string sha256, long? sizeBytes) => new()
    {
        Id = "loader",
        Name = "Loader",
        Version = "1",
        DownloadUrl = url,
        SizeBytes = sizeBytes,
        Sha256 = sha256,
        SupportedBuildIds = ["remote-build"]
    };

    private static ModManifest Mod(
        string id,
        string loaderId,
        IReadOnlyList<string> buildIds,
        IReadOnlyList<string>? dependencies = null) => new()
    {
        Id = id,
        Name = id,
        Version = "1",
        DownloadUrl = $"https://example.invalid/{id}.zip",
        SizeBytes = 1,
        Sha256 = new string('A', 64),
        LoaderId = loaderId,
        SupportedBuildIds = buildIds,
        Dependencies = dependencies ?? []
    };

    private static ModManifest OfficialMod(string id) => new()
    {
        Id = id,
        Name = id,
        Version = "1",
        DownloadUrl = $"https://example.invalid/{id}.zip",
        SizeBytes = 1,
        Sha256 = new string('A', 64),
        LoaderId = "modding-api-77",
        SupportedBuildIds = ["1.5.78.11833"]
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

    private sealed class AsyncStubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responseFactory(request, cancellationToken);
    }
}
