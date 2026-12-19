using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.Core.Tests.Speedrun;

public sealed class SpeedrunComClientTests : IDisposable
{
    private readonly string cacheRoot = Path.Combine(Path.GetTempPath(), $"crystalfly-speedrun-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(SpeedrunGame.HollowKnightExtensions, "9d3reryd", SpeedrunGame.HollowKnight)]
    [InlineData(SpeedrunGame.SilksongExtensions, "yd4r2x51", SpeedrunGame.Silksong)]
    public async Task Extension_boards_use_their_own_api_and_cache_identity(
        SpeedrunGame game, string gameId, SpeedrunGame baseGame)
    {
        // Categories and levels are requested concurrently.
        var paths = new ConcurrentBag<string>();
        using var client = CreateClient((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return Task.FromResult(JsonResponse(path.EndsWith("/categories", StringComparison.Ordinal)
                ? """{"data":[{"id":"c","name":"Extension","type":"per-game"}]}"""
                : path.Contains("/leaderboards/", StringComparison.Ordinal)
                    ? """{"data":{"runs":[]}}""" : """{"data":[]}"""));
        });
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());

        var result = await speedrun.GetBoardsAsync(game);
        var board = Assert.Single(result.Data!);
        var podium = await speedrun.GetPodiumAsync(board);
        await speedrun.GetBoardsAsync(baseGame);

        Assert.Equal(SpeedrunDataStatus.Remote, podium.Status);
        Assert.Equal(game, board.Game);
        Assert.Equal(baseGame, SpeedrunGameCatalog.GetBaseGame(game));
        Assert.NotEqual(board.Key, (board with { Game = baseGame }).Key);
        Assert.Contains($"/api/v1/games/{gameId}/categories", paths);
        Assert.Contains($"/api/v1/games/{gameId}/levels", paths);
        Assert.Contains($"/api/v1/leaderboards/{gameId}/category/c", paths);
        Assert.Contains($"/api/v1/games/{SpeedrunGameCatalog.GetId(baseGame)}/categories", paths);
    }

    [Fact]
    public async Task GetBoardsAsync_enumerates_full_game_level_and_subcategory_boards()
    {
        using var client = CreateClient((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? JsonResponse("""
                { "data": [
                  { "id":"full", "name":"Any%", "type":"per-game", "variables":{"data":[
                    { "id":"rules", "name":"Rules", "is-subcategory":true,
                      "values":{"values":{"nmg":{"label":"NMG"},"ag":{"label":"All Glitches"}}}}
                  ]}},
                  { "id":"level-category", "name":"Level", "type":"per-level", "variables":{"data":[]} }
                ] }
                """)
                : JsonResponse("""{ "data": [{ "id":"level-1", "name":"Pantheon" }] }""")));
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());

        var result = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight, forceRefresh: true);

        Assert.Equal(SpeedrunDataStatus.Remote, result.Status);
        Assert.Equal(3, result.Data!.Count);
        Assert.Contains(result.Data, board => board.CategoryId == "full" && board.Subcategories[0].ValueId == "nmg");
        Assert.Contains(result.Data, board => board.LevelId == "level-1");
    }

    [Fact]
    public async Task GetBoardsAsync_expands_multiple_subcategory_variables_into_real_board_keys()
    {
        using var client = CreateClient((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? JsonResponse("""
                  {"data":[{"id":"c","name":"Category","type":"per-game","variables":{"data":[
                    {"id":"a","name":"A","is-subcategory":true,"values":{"values":{"1":{"label":"One"},"2":{"label":"Two"}}}},
                    {"id":"b","name":"B","is-subcategory":true,"values":{"values":{"x":{"label":"X"},"y":{"label":"Y"}}}}
                  ]}}]}
                  """)
                : JsonResponse("""{"data":[]}""")));
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());

        var result = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight, forceRefresh: true);

        Assert.Equal(4, result.Data!.Count);
        Assert.Equal(4, result.Data.Select(board => board.Key).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task GetBoardsAsync_only_applies_single_level_subcategories_to_their_level()
    {
        using var client = CreateClient((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? JsonResponse("""
                  {"data":[{"id":"level-category","name":"Level","type":"per-level","variables":{"data":[
                    {"id":"bindings","name":"Bindings","is-subcategory":true,
                     "scope":{"type":"single-level","level":"level-a"},
                     "values":{"values":{"none":{"label":"None"},"all":{"label":"All"}}}}
                  ]}}]}
                  """)
                : JsonResponse("""{"data":[{"id":"level-a","name":"A"},{"id":"level-b","name":"B"}]}""")));
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());

        var result = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight, forceRefresh: true);

        Assert.Equal(3, result.Data!.Count);
        Assert.Equal(2, result.Data.Count(board => board.LevelId == "level-a"));
        Assert.Single(result.Data, board => board.LevelId == "level-b" && board.Subcategories.Count == 0);
    }

    [Fact]
    public async Task GetPodiumAsync_keeps_ties_and_filters_subcategory()
    {
        using var client = CreateClient((request, _) =>
        {
            Assert.Contains("top=3", request.RequestUri!.Query, StringComparison.Ordinal);
            Assert.Contains("var-rules=nmg", request.RequestUri.Query, StringComparison.Ordinal);
            return Task.FromResult(JsonResponse("""
            { "data": { "runs": [
              { "place":1, "run":{"id":"a","weblink":"https://www.speedrun.com/hollowknight/runs/a","status":{"verify-date":"2026-08-03T00:00:00Z"},"times":{"primary":"PT10M","primary_t":600},"players":[{"rel":"guest","name":"A"}]}},
              { "place":1, "run":{"id":"b","weblink":"https://evil.example/run/b","status":{"verify-date":"2026-08-03T01:00:00Z"},"times":{"primary":"PT10M","primary_t":600},"players":[{"rel":"guest","name":"B"}]}}
            ], "players":{"data":[]} } }
            """));
        });
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());
        var board = new SpeedrunBoardDescriptor(
            SpeedrunGame.HollowKnight, "full", "Any%", null, null,
            [new("rules", "Rules", "nmg", "NMG")]);

        var result = await speedrun.GetPodiumAsync(board, forceRefresh: true);

        Assert.Equal(["a", "b"], result.Data!.Entries.Select(run => run.RunId));
        Assert.Equal("https://www.speedrun.com/hollowknight/runs/a", result.Data.Entries[0].RunUrl);
        Assert.Null(result.Data.Entries[1].RunUrl);
    }

    [Fact]
    public async Task Full_board_preserves_level_variant_ties_and_rank_without_reusing_podium_cache()
    {
        var paths = new List<string>();
        using var client = CreateClient((request, _) =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(JsonResponse(request.RequestUri.Query.Contains("top=3", StringComparison.Ordinal)
                ? """{"data":{"runs":[]}}"""
                : """
                {"data":{"runs":[
                  {"place":1,"run":{"id":"a","times":{"primary":"PT10S","primary_t":10},"status":{},"players":[{"name":"A"}]}},
                  {"place":1,"run":{"id":"b","times":{"primary":"PT10S","primary_t":10},"status":{},"players":[{"name":"B"}]}},
                  {"place":123,"run":{"id":"c","times":{"primary":"PT50S","primary_t":50},"status":{},"players":[{"id":"runner"}]}}
                ],"players":{"data":[{"id":"runner","names":{"international":"Last"}}]}}}
                """));
        });
        using var policy = new NetworkPolicy();
        var speedrun = new SpeedrunComClient(client, cacheRoot, policy);
        var board = new SpeedrunBoardDescriptor(SpeedrunGame.SilksongExtensions,
            "boss", "Boss", "level", "Level", [new("rules", "Rules", "nmg", "NMG")]);

        await speedrun.GetPodiumAsync(board);
        var full = await speedrun.GetLeaderboardAsync(board);
        Assert.Equal([1, 1, 123], full.Data!.Entries.Select(entry => entry.Place));
        Assert.Equal("Last", full.Data.Entries[^1].PlayerName);
        Assert.Equal("/api/v1/leaderboards/yd4r2x51/level/level/boss?embed=players&var-rules=nmg", paths[1]);
        policy.SetOffline(true);
        Assert.Empty((await speedrun.GetPodiumAsync(board)).Data!.Entries);
        Assert.Equal(3, (await speedrun.GetLeaderboardAsync(board, forceRefresh: true)).Data!.Entries.Count);
        Assert.Equal(SpeedrunDataStatus.Offline, (await speedrun.GetLeaderboardAsync(board with { Subcategories = [] })).Status);
        Assert.Equal(2, paths.Count);
    }

    [Fact]
    public async Task Fresh_cache_avoids_second_request_and_offline_never_requests()
    {
        var requests = 0;
        using var client = CreateClient((request, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? JsonResponse("""{"data":[]}""")
                : JsonResponse("""{"data":[]}"""));
        });
        using var policy = new NetworkPolicy();
        var speedrun = new SpeedrunComClient(client, cacheRoot, policy);

        await speedrun.GetBoardsAsync(SpeedrunGame.Silksong);
        await speedrun.GetBoardsAsync(SpeedrunGame.Silksong);
        Assert.Equal(2, requests);

        policy.SetOffline(true);
        var offline = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight);
        Assert.Equal(SpeedrunDataStatus.Offline, offline.Status);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Podium_failure_uses_stale_cache_without_overwriting_it(HttpStatusCode failure)
    {
        var requests = 0;
        using var client = CreateClient((_, _) => Task.FromResult(++requests == 1
            ? JsonResponse("""{"data":{"runs":[],"players":{"data":[]}}}""")
            : new HttpResponseMessage(failure)));
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-03T00:00:00Z"));
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy(), time);
        var board = new SpeedrunBoardDescriptor(SpeedrunGame.HollowKnight, "c", "Any%", null, null, []);
        await speedrun.GetPodiumAsync(board, forceRefresh: true);
        time.Advance(TimeSpan.FromMinutes(16));

        var result = await speedrun.GetPodiumAsync(board);

        Assert.Equal(SpeedrunDataStatus.Cached, result.Status);
        Assert.True(result.IsStale);
        Assert.NotNull(result.Data);
    }

    [Fact]
    public async Task Cache_write_failure_keeps_successfully_fetched_boards_and_podium()
    {
        Directory.CreateDirectory(cacheRoot);
        string blockedCache = Path.Combine(cacheRoot, "blocked-cache");
        await File.WriteAllTextAsync(blockedCache, "A file prevents creating the cache directory.");
        using var client = CreateClient((request, _) => Task.FromResult(JsonResponse(
            request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? """{"data":[{"id":"c","name":"Any%","type":"per-game"}]}"""
                : request.RequestUri.AbsolutePath.Contains("/leaderboards/", StringComparison.Ordinal)
                    ? """{"data":{"runs":[]}}""" : """{"data":[]}""")));
        using var policy = new NetworkPolicy();
        var speedrun = new SpeedrunComClient(client, blockedCache, policy);

        var boards = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight, forceRefresh: true);

        Assert.Equal(SpeedrunDataStatus.Remote, boards.Status);
        var podium = await speedrun.GetPodiumAsync(Assert.Single(boards.Data!), forceRefresh: true);
        Assert.Equal(SpeedrunDataStatus.Remote, podium.Status);
        Assert.NotNull(podium.Data);
        Assert.Equal("A file prevents creating the cache directory.", await File.ReadAllTextAsync(blockedCache));
    }

    [Fact]
    public async Task Concurrent_first_loads_keep_all_remote_boards()
    {
        const int loads = 12;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        using var client = CreateClient(async (request, cancellationToken) =>
        {
            if (Interlocked.Increment(ref requests) == loads * 2)
            {
                ready.SetResult();
            }
            await ready.Task.WaitAsync(cancellationToken);
            return JsonResponse(request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal)
                ? """{"data":[{"id":"c","name":"Any%","type":"per-game"}]}"""
                : """{"data":[]}""");
        });
        using var policy = new NetworkPolicy();
        var speedrun = new SpeedrunComClient(client, cacheRoot, policy);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var results = await Task.WhenAll(Enumerable.Range(0, loads).Select(_ =>
            speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight, forceRefresh: true, timeout.Token)));

        Assert.All(results, result =>
        {
            Assert.True(result.Status == SpeedrunDataStatus.Remote, result.Reason);
            Assert.Single(result.Data!);
        });
        policy.SetOffline(true);
        var cached = await speedrun.GetBoardsAsync(SpeedrunGame.HollowKnight);
        Assert.Equal(SpeedrunDataStatus.Cached, cached.Status);
        Assert.Single(cached.Data!);
    }

    [Fact]
    public async Task Podium_rejects_maliciously_large_response()
    {
        string runs = string.Join(',', Enumerable.Range(0, 101).Select(index =>
            "{\"place\":3,\"run\":{\"id\":\"" + index + "\",\"status\":{},\"times\":{\"primary\":\"PT1S\",\"primary_t\":1},\"players\":[]}}"));
        using var client = CreateClient((_, _) => Task.FromResult(JsonResponse("{\"data\":{\"runs\":[" + runs + "]}}")));
        var speedrun = new SpeedrunComClient(client, cacheRoot, new NetworkPolicy());
        var board = new SpeedrunBoardDescriptor(SpeedrunGame.HollowKnight, "c", "Any%", null, null, []);

        var result = await speedrun.GetPodiumAsync(board, forceRefresh: true);

        Assert.Equal(SpeedrunDataStatus.Unavailable, result.Status);
        Assert.Null(result.Data);
    }

    public void Dispose()
    {
        if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true);
    }

    private static HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory) =>
        new(new StubHandler(responseFactory));

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            factory(request, cancellationToken);
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => utcNow;
        public void Advance(TimeSpan duration) => utcNow += duration;
    }
}
