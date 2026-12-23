using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PremiereCalendar.IntegrationTests.Support;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

public sealed class ProviderResponseCacheIntegrationTests : IDisposable
{
    private readonly PostgresTestDatabase _database = PostgresTestDatabase.Create();

    private IProviderCacheStateStore CreateStore() => new ProviderCacheStateStore(_database.Options);
    // Generous by default so a loaded host never turns a held read into a fallback; budget tests pass a small one explicitly.
    private static readonly TimeSpan GenerousIoBudget = TimeSpan.FromSeconds(30);
    private static ProviderResponseCache Cache(IProviderCacheStateStore store, TimeProvider? time = null, TimeSpan? ioBudget = null) =>
        new(store, NullLogger<ProviderResponseCache>.Instance, time, ioBudget: ioBudget ?? GenerousIoBudget);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TmdbDetails_SurviveFreshStoreClientAndMemoryCache_ForceRefreshReplacesPayload(bool television)
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            "{\"id\":42,\"title\":\"Result " + Guid.NewGuid().ToString("N") + "\",\"name\":\"Series\"}"));
        using var firstMemory = new MemoryCache(new MemoryCacheOptions());
        var first = Tmdb(handler, firstMemory, Cache(CreateStore()));
        var initial = await Details(first, television);

        using var secondMemory = new MemoryCache(new MemoryCacheOptions());
        var restarted = Tmdb(handler, secondMemory, Cache(CreateStore()));
        Assert.Equal(JsonSerializer.Serialize(initial), JsonSerializer.Serialize(await Details(restarted, television)));
        Assert.Single(handler.Requests);

        var replacement = await Details(restarted, television, forceRefresh: true);
        Assert.NotEqual(initial!.Title, replacement!.Title);
        using var thirdMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(JsonSerializer.Serialize(replacement), JsonSerializer.Serialize(await Details(Tmdb(handler, thirdMemory, Cache(CreateStore())), television)));
        Assert.Equal(2, handler.Requests.Count);

        var row = Assert.Single(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        Assert.Equal(ProviderCacheScope.Item, row.Scope);
        Assert.StartsWith("v1:", row.Key);
        Assert.DoesNotContain("test-token", row.Key);
        Assert.DoesNotContain("Result", row.Key);
        Assert.Equal("/3/" + (television ? "tv" : "movie") + "/42", handler.Requests[0].Uri.AbsolutePath);
        Assert.Contains("append_to_response=", handler.Requests[0].Uri.Query);
    }

    [Fact]
    public async Task TmdbDetails_DoNotPersistNotFoundOrFailures()
    {
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.BadRequest })
        {
            var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{}", status));
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var client = Tmdb(handler, memory, Cache(CreateStore()));
            if (status == HttpStatusCode.NotFound)
                Assert.Null(await Details(client, false));
            else
                await Assert.ThrowsAsync<ExternalApiException>(() => Details(client, false));
            Assert.Empty(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RottenTomatoes_ScoresAndSuccessfulEmptySurviveRestart_ForceRefreshBypasses(bool empty)
    {
        var score = 72;
        var handler = new StubHttpMessageHandler(request => Html(empty ? "<div class=\"js-search-no-results search__no-results\">Sorry, no results found for &quot;Example&quot;</div>" :
            request.RequestUri!.AbsolutePath == "/search" ?
            $"<search-page-media-row release-year=\"2026\" tomatometer-score=\"{score}\"><a href=\"/m/example\" data-qa=\"info-name\">Example</a></search-page-media-row>" :
            $"<script id=\"media-scorecard-json\" type=\"application/json\">{{\"criticsScore\":{{\"score\":\"{score}\"}}}}</script>"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var initial = await Scores(RottenTomatoes(handler, memory, Cache(CreateStore())));
        Assert.Equal(empty ? null : 72, initial.CriticScore);
        var requestCount = handler.Requests.Count;
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        var restarted = RottenTomatoes(handler, restartedMemory, Cache(CreateStore()));
        Assert.Equal(initial, await Scores(restarted));
        Assert.Equal(requestCount, handler.Requests.Count);
        Assert.True(restarted.TryGetCachedScores(PremiereMediaType.Movie, "Example", 2026, null, out _));

        score = 91;
        var refreshed = await Scores(restarted, forceRefresh: true);
        Assert.Equal(empty ? null : 91, refreshed.CriticScore);
        Assert.Equal(requestCount * 2, handler.Requests.Count);
        using var finalMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(refreshed, await Scores(RottenTomatoes(handler, finalMemory, Cache(CreateStore()))));
        Assert.Equal(requestCount * 2, handler.Requests.Count);
        var row = Assert.Single(await CreateStore().GetByProviderAsync("responsecache-rottentomatoes", 100, CancellationToken.None));
        Assert.DoesNotContain("example", row.Key, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RottenTomatoes_TransientFailureDoesNotPersistEmpty()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(RottenTomatoesScores.Empty, await Scores(RottenTomatoes(handler, memory, Cache(CreateStore()))));
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        await Scores(RottenTomatoes(handler, restartedMemory, Cache(CreateStore())));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(await CreateStore().GetByProviderAsync("responsecache-rottentomatoes", 100, CancellationToken.None));
    }

    [Fact]
    public async Task RottenTomatoesStatusDoesNotUseOldGoodScoreToConfirmFailedForce()
    {
        var fail = false;
        var handler = new StubHttpMessageHandler(request => fail ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            : Html(request.RequestUri!.AbsolutePath == "/search"
                ? "<search-page-media-row release-year=\"2026\" tomatometer-score=\"82\"><a href=\"/m/example\" data-qa=\"info-name\">Example</a></search-page-media-row>"
                : "<script id=\"media-scorecard-json\" type=\"application/json\">{\"criticsScore\":{\"score\":\"82\"}}</script>"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var client = RottenTomatoes(handler, memory, Cache(CreateStore()));
        using var scope = ProviderRefreshScope.Use(ProviderRefreshScope.Create());
        Assert.True((await client.GetScoresWithStatusAsync(PremiereMediaType.Movie, "Example", 2026, null, TestContext.Current.CancellationToken)).Successful);
        fail = true;
        Assert.False((await client.GetScoresWithStatusAsync(PremiereMediaType.Movie, "Example", 2026, null, TestContext.Current.CancellationToken, true)).Successful);
        Assert.True(client.TryGetCachedScores(PremiereMediaType.Movie, "Example", 2026, null, out var preserved));
        Assert.Equal(82, preserved.CriticScore);
    }

    [Fact]
    public async Task SeasonAndIdentityResolutionResponsesSurviveRestartWithoutRepeatedLookups()
    {
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/3/tv/42/season/1" => StubHttpMessageHandler.Json("""{"id":421,"episodes":[{"episode_number":1,"air_date":"2026-05-04"}]}"""),
            "/3/find/tt0000042" => StubHttpMessageHandler.Json("""{"movie_results":[{"id":42}],"tv_results":[]}"""),
            "/3/search/movie" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[{"id":42,"title":"Example"}]}"""),
            _ => throw new InvalidOperationException("Unexpected request")
        });
        for (var restart = 0; restart < 2; restart++)
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var client = Tmdb(handler, memory, Cache(CreateStore()));
            Assert.NotNull(await client.GetTvSeasonDetailsAsync(42, 1, TestContext.Current.CancellationToken));
            Assert.Equal(42, await client.FindTmdbIdByExternalIdAsync(PremiereMediaType.Movie, "tt0000042", "imdb_id", TestContext.Current.CancellationToken));
            Assert.Single(await client.SearchTitlesAsync(PremiereMediaType.Movie, "Example", 2026, TestContext.Current.CancellationToken));
        }
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(24)]
    public async Task AbsoluteExpiry_IsPreservedAcrossRestart_AndExpiredRowsAreMisses(int lifetimeHours)
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new TestTimeProvider(now);
        await Cache(CreateStore(), clock).SaveAsync("tmdb", "request", new RottenTomatoesScores(82, 90), CancellationToken.None);
        clock.Now = now.AddHours(lifetimeHours - 1);
        var result = await Cache(CreateStore(), clock).GetAsync<RottenTomatoesScores>("tmdb", "request", TimeSpan.FromHours(lifetimeHours), CancellationToken.None);
        Assert.Equal(now.AddHours(lifetimeHours), result!.ExpiresAtUtc);
        clock.Now = now.AddHours(lifetimeHours);
        Assert.Null(await Cache(CreateStore(), clock).GetAsync<RottenTomatoesScores>("tmdb", "request", TimeSpan.FromHours(lifetimeHours), CancellationToken.None));
    }

    [Fact]
    public async Task RestartedMemory_UsesRemainingLifetime_NotFreshTwelveHours()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"id\":42}"));
        using var initialMemory = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        await Details(Tmdb(handler, initialMemory, Cache(CreateStore(), clock)), false);
        var store = CreateStore();
        var row = Assert.Single(await store.GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        await store.SaveAsync(row with { LastCheckedUtc = clock.Now.AddHours(-12).AddSeconds(1) }, CancellationToken.None);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var restarted = Tmdb(handler, restartedMemory, Cache(CreateStore(), clock));
        await Details(restarted, false);
        Assert.Single(handler.Requests);
        clock.Now = clock.Now.AddSeconds(2);
        await Details(restarted, false);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CorruptWrongVersionWrongTypeAndOversizedPayloads_AreMisses_AndDoNotAffectOtherNamespaces()
    {
        var store = CreateStore();
        var cache = Cache(store);
        await cache.SaveAsync("tmdb", "request", new RottenTomatoesScores(80, 90), CancellationToken.None);
        var row = Assert.Single(await store.GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        await store.SaveAsync(row with { Provider = "tmdb", Key = "existing-metadata", MetadataJson = "retained" }, CancellationToken.None);
        foreach (var corrupt in new[] { "invalid-json", row.MetadataJson!.Replace("\"version\":1", "\"version\":99"), new string('x', 262145) })
        {
            await store.SaveAsync(row with { MetadataJson = corrupt }, CancellationToken.None);
            Assert.Null(await cache.GetAsync<RottenTomatoesScores>("tmdb", "request", TimeSpan.FromHours(12), CancellationToken.None));
        }
        await store.SaveAsync(row, CancellationToken.None);
        Assert.Null(await cache.GetAsync<TmdbDetailsWithExtras>("tmdb", "request", TimeSpan.FromHours(12), CancellationToken.None));
        await cache.SaveAsync("tmdb", "too-large", new string('x', 262145), CancellationToken.None);
        Assert.Single(await store.GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        Assert.Equal("retained", (await store.GetAsync("tmdb", ProviderCacheScope.Item, "existing-metadata", CancellationToken.None))!.MetadataJson);
        var recent = Assert.Single(await store.GetRecentAsync(100, CancellationToken.None));
        Assert.Equal("tmdb", recent.Provider);
        Assert.Equal("existing-metadata", recent.Key);
    }

    [Fact]
    public async Task StoreFailures_FailOpen_AndCallerCancellationPropagates()
    {
        var failing = new InterceptingStore(CreateStore()) { Fail = true };
        var cache = Cache(failing);
        await cache.SaveAsync("tmdb", "request", RottenTomatoesScores.Empty, CancellationToken.None);
        Assert.Null(await cache.GetAsync<RottenTomatoesScores>("tmdb", "request", TimeSpan.FromHours(12), CancellationToken.None));
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"id\":42}"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        Assert.NotNull(await Details(Tmdb(handler, memory, cache), false));
        Assert.Single(handler.Requests);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.SaveAsync("tmdb", "request", RottenTomatoesScores.Empty, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync<RottenTomatoesScores>("tmdb", "request", TimeSpan.FromHours(12), canceled.Token));

        var blocked = new InterceptingStore(CreateStore()) { BlockReads = true };
        using var cancellation = new CancellationTokenSource();
        using var coldMemory = new MemoryCache(new MemoryCacheOptions());
        var pending = Tmdb(handler, coldMemory, Cache(blocked)).GetMovieDetailsAsync(42, cancellation.Token);
        await blocked.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ConcurrentColdMisses_PerformOnePersistentReadAndOneHttpRequest()
    {
        var store = new InterceptingStore(CreateStore()) { BlockReads = true };
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"id\":42}"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var client = Tmdb(handler, memory, Cache(store));
        var requests = Enumerable.Range(0, 20).Select(_ => Details(client, false)).ToArray();
        await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        store.ReleaseRead.TrySetResult();
        Assert.All(await Task.WhenAll(requests), value => Assert.Equal(42, value!.Id));
        Assert.Single(handler.Requests);
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(1, store.WriteCount);
    }

    [Fact]
    public async Task CacheIoBudget_CancelsAndObservesStoreWork_FallsBackToHttp_AndPreservesCallerCancellation()
    {
        var blockedWrite = new InterceptingStore(CreateStore()) { BlockWrites = true };
        var save = Cache(blockedWrite, ioBudget: TimeSpan.FromMilliseconds(500)).SaveAsync("tmdb", "request", RottenTomatoesScores.Empty, CancellationToken.None);
        await blockedWrite.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await save.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(blockedWrite.WriteCanceled);
        Assert.Empty(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));

        var blockedRead = new InterceptingStore(CreateStore()) { BlockReads = true };
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"id\":42}"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var fetch = Details(Tmdb(handler, memory, Cache(blockedRead, ioBudget: TimeSpan.FromMilliseconds(500))), false);
        await blockedRead.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(42, (await fetch.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!.Id);
        Assert.True(blockedRead.ReadCanceled);
        Assert.Single(handler.Requests);

        var callerBlockedWrite = new InterceptingStore(CreateStore()) { BlockWrites = true };
        using var callerCancellation = new CancellationTokenSource();
        var canceledSave = Cache(callerBlockedWrite).SaveAsync("tmdb", "caller", RottenTomatoesScores.Empty, callerCancellation.Token);
        await callerBlockedWrite.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledSave);
        Assert.True(callerBlockedWrite.WriteCanceled);
    }

    [Fact]
    public async Task RottenTomatoesConcurrentColdMisses_PerformOneReadAndOneSearch()
    {
        var store = new InterceptingStore(CreateStore()) { BlockReads = true };
        var handler = new StubHttpMessageHandler(_ => Html("<div class=\"js-search-no-results search__no-results\">Sorry, no results found for &quot;Example&quot;</div>"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var client = RottenTomatoes(handler, memory, Cache(store));
        var requests = Enumerable.Range(0, 20).Select(_ => Scores(client)).ToArray();
        await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        store.ReleaseRead.TrySetResult();
        Assert.All(await Task.WhenAll(requests), value => Assert.Equal(RottenTomatoesScores.NoPage, value));
        Assert.Equal("/search", Assert.Single(handler.Requests).Uri.AbsolutePath);
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(1, store.WriteCount);
    }

    [Fact]
    public async Task ResponseRetention_RemovesOnlyOldItemRowsInTheExactNamespaces()
    {
        var store = CreateStore();
        var now = DateTimeOffset.UtcNow;
        ProviderCacheState Row(string provider, ProviderCacheScope scope, string key, int daysOld) =>
            new(provider, scope, key, now.AddDays(-daysOld), null, null, null, "preserve metadata");
        var rows = new[]
        {
            Row("responsecache-tmdb", ProviderCacheScope.Item, "expired-tmdb", 9) with { LastCheckedUtc = now.AddMonths(-3).AddTicks(-1) },
            Row("responsecache-rottentomatoes", ProviderCacheScope.Item, "expired-rt", 9) with { LastCheckedUtc = now.AddMonths(-3).AddTicks(-1) },
            Row("tmdb", ProviderCacheScope.Item, "movie:1", 100),
            Row("tvmaze", ProviderCacheScope.Item, "show:1", 100),
            Row("tvmaze", ProviderCacheScope.Item, "show:2", 7),
            Row("tmdb", ProviderCacheScope.Global, "changes", 100),
            Row("responsecache-tmdb", ProviderCacheScope.Item, "fresh", 7),
            Row("responsecache-rottentomatoes", ProviderCacheScope.Item, "boundary", 8) with { LastCheckedUtc = now.AddMonths(-3) },
            Row("tmdb", ProviderCacheScope.Item, "v1:legacy", 80),
            Row("rottentomatoes", ProviderCacheScope.Item, "legacy", 90),
            Row("responsecache-tmdb", ProviderCacheScope.Week, "other-scope", 90),
            Row("responsecache-rottentomatoes", ProviderCacheScope.Global, "other-global", 90),
            Row("responsecache-tmdb-other", ProviderCacheScope.Item, "other-namespace", 90)
        };
        await store.SaveManyAsync(rows, CancellationToken.None);
        Assert.Equal(4, await Cache(CreateStore(), new TestTimeProvider(now)).CleanupAsync(CancellationToken.None));
        foreach (var row in rows.Skip(4))
            Assert.Equal(row, await store.GetAsync(row.Provider, row.Scope, row.Key, CancellationToken.None));
        foreach (var row in rows.Take(4))
            Assert.Null(await store.GetAsync(row.Provider, row.Scope, row.Key, CancellationToken.None));
        Assert.Equal(0, await Cache(CreateStore(), new TestTimeProvider(now)).CleanupAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OmdbOutcomeRetentionRemovesOnlyExpiredItemsInItsExactNamespace()
    {
        var store = CreateStore();
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMonths(-3);
        ProviderCacheState Row(string provider, ProviderCacheScope scope, string key, DateTimeOffset checkedAt) =>
            new(provider, scope, key, checkedAt, null, null, null, "preserve metadata");
        var expired = Row("responsecache-omdb", ProviderCacheScope.Item, "expired-outcome", cutoff.AddTicks(-1));
        var preserved = new[]
        {
            Row("responsecache-omdb", ProviderCacheScope.Item, "boundary", cutoff),
            Row("responsecache-omdb", ProviderCacheScope.Week, "other-scope", cutoff.AddDays(-1)),
            Row("responsecache-omdb-other", ProviderCacheScope.Item, "other-namespace", cutoff.AddDays(-1)),
            Row("omdb", ProviderCacheScope.Item, "legacy", cutoff.AddDays(-1))
        };
        await store.SaveManyAsync(preserved.Append(expired), TestContext.Current.CancellationToken);
        Assert.Equal(1, await Cache(CreateStore(), new TestTimeProvider(now)).CleanupAsync(TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync(expired.Provider, expired.Scope, expired.Key, TestContext.Current.CancellationToken));
        foreach (var row in preserved)
            Assert.Equal(row, await store.GetAsync(row.Provider, row.Scope, row.Key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OmdbStorageBackoffDoesNotSuppressResponseRetention()
    {
        var now = DateTimeOffset.UtcNow;
        var inner = CreateStore();
        await inner.SaveAsync(new("responsecache-omdb", ProviderCacheScope.Item, "expired-outcome",
            now.AddMonths(-3).AddTicks(-1), null, null, null, "{}"), TestContext.Current.CancellationToken);
        var blocked = new InterceptingStore(inner) { BlockReads = true, BlockProvider = "responsecache-omdb" };
        var cache = Cache(blocked, new TestTimeProvider(now), TimeSpan.FromMilliseconds(500));
        Assert.Null(await cache.GetAsync<RottenTomatoesScores>("omdb", "blocked", TimeSpan.FromHours(1), TestContext.Current.CancellationToken));
        Assert.True(blocked.ReadCanceled);
        Assert.Equal(1, await cache.CleanupAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Maintenance_RunsResponseRetentionOnlyWhenEnabled(bool enabled)
    {
        var now = DateTimeOffset.UtcNow;
        var row = new ProviderCacheState("responsecache-tmdb", ProviderCacheScope.Item, "expired", now.AddMonths(-3).AddTicks(-1), null, null, null, "{}");
        await CreateStore().SaveAsync(row, CancellationToken.None);
        var clock = new TestTimeProvider(now);
        var noOp = new NoOpMaintenance();
        var runner = new CacheMaintenanceRunner(noOp, noOp, noOp,
            Microsoft.Extensions.Options.Options.Create(new CalendarWarmupOptions()),
            Microsoft.Extensions.Options.Options.Create(new CacheMaintenanceOptions { Enabled = enabled }),
            clock, NullLogger<CacheMaintenanceRunner>.Instance, Cache(CreateStore(), clock));
        await runner.RunOnceAsync(CancellationToken.None);
        Assert.Equal(enabled, await CreateStore().GetAsync(row.Provider, row.Scope, row.Key, CancellationToken.None) is null);
        Assert.Equal(enabled ? 2 : 0, noOp.CleanupCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TmdbHeldOldPersistentRead_CannotOverwriteACompletedForceRefreshAcrossTransientClients(bool television)
    {
        var title = "Old";
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json($"{{\"id\":42,\"title\":\"{title}\",\"name\":\"{title}\"}}"));
        using var seedMemory = new MemoryCache(new MemoryCacheOptions());
        await Details(Tmdb(handler, seedMemory, Cache(CreateStore())), television);

        var held = new InterceptingStore(CreateStore()) { BlockReads = true, SnapshotBeforeBlock = true };
        var sharedResponseCache = Cache(held);
        using var sharedMemory = new MemoryCache(new MemoryCacheOptions());
        var normal = Details(Tmdb(handler, sharedMemory, sharedResponseCache), television);
        await held.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        title = "New";
        Assert.Equal("New", (await Details(Tmdb(handler, sharedMemory, sharedResponseCache), television, forceRefresh: true))!.Title);
        held.ReleaseRead.TrySetResult();
        Assert.Equal("New", (await normal)!.Title);
        Assert.Equal("New", (await Details(Tmdb(handler, sharedMemory, sharedResponseCache), television))!.Title);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal("New", (await Details(Tmdb(handler, restartedMemory, Cache(CreateStore())), television))!.Title);
        Assert.Equal(2, handler.Requests.Count);
        AssertNoPublicationEntries(sharedResponseCache);
    }

    [Fact]
    public async Task RottenTomatoesHeldOldPersistentRead_CannotOverwriteACompletedForceRefreshAcrossTransientClients()
    {
        var score = 72;
        var handler = new StubHttpMessageHandler(request => Html(request.RequestUri!.AbsolutePath == "/search"
            ? $"<search-page-media-row release-year=\"2026\" tomatometer-score=\"{score}\"><a href=\"/m/example\" data-qa=\"info-name\">Example</a></search-page-media-row>"
            : $"<script id=\"media-scorecard-json\">{{\"criticsScore\":{{\"score\":\"{score}\"}}}}</script>"));
        using var seedMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(72, (await Scores(RottenTomatoes(handler, seedMemory, Cache(CreateStore())))).CriticScore);

        var held = new InterceptingStore(CreateStore()) { BlockReads = true, SnapshotBeforeBlock = true };
        var sharedResponseCache = Cache(held);
        using var sharedMemory = new MemoryCache(new MemoryCacheOptions());
        var normal = Scores(RottenTomatoes(handler, sharedMemory, sharedResponseCache));
        await held.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        score = 91;
        Assert.Equal(91, (await Scores(RottenTomatoes(handler, sharedMemory, sharedResponseCache), forceRefresh: true)).CriticScore);
        held.ReleaseRead.TrySetResult();
        Assert.Equal(91, (await normal).CriticScore);
        Assert.Equal(91, (await Scores(RottenTomatoes(handler, sharedMemory, sharedResponseCache))).CriticScore);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(91, (await Scores(RottenTomatoes(handler, restartedMemory, Cache(CreateStore())))).CriticScore);
        Assert.Equal(4, handler.Requests.Count);
        AssertNoPublicationEntries(sharedResponseCache);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task RealWikimedia_OnlyVerifiedMissingIdentifiersPermitPersistentEmptyScores(HttpStatusCode wikimediaStatus, bool persistEmpty)
    {
        var wikiHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"entities\":{\"Q42\":{\"claims\":{}}}}", wikimediaStatus));
        var rtHandler = new StubHttpMessageHandler(_ => Html("<div class=\"js-search-no-results search__no-results\">Sorry, no results found for &quot;Example&quot;</div>"));
        for (var restart = 0; restart < 2; restart++)
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var wiki = new WikimediaClient(new HttpClient(wikiHandler) { BaseAddress = new Uri("https://www.wikidata.org/") }, memory,
                Microsoft.Extensions.Options.Options.Create(new WikimediaOptions()));
            var rt = RottenTomatoes(rtHandler, memory, Cache(CreateStore()), wiki);
            Assert.Equal(RottenTomatoesScores.NoPage, await rt.GetScoresAsync(PremiereMediaType.Movie, "Example", 2026, "Q42", CancellationToken.None));
        }
        Assert.Equal(persistEmpty ? 1 : 2, wikiHandler.Requests.Count);
        Assert.Equal(persistEmpty ? 1 : 2, rtHandler.Requests.Count);
        Assert.Equal(persistEmpty ? 1 : 0, (await CreateStore().GetByProviderAsync("responsecache-rottentomatoes", 100, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task PostgreSqlHeldWriteLock_ResponseCacheUsesIoBudget_BackoffAndRecovery_CallerCancellationStillThrows()
    {
        // EXCLUSIVE mode blocks every INSERT/UPDATE on the table but still lets readers through: writes wait
        // on the lock until the response cache's I/O budget (or the caller's token) cancels them.
        await using var writer = await _database.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await writer.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var hold = new NpgsqlCommand("LOCK TABLE ProviderCacheState IN EXCLUSIVE MODE", writer, transaction))
            await hold.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var responseCache = Cache(CreateStore(), clock, TimeSpan.FromMilliseconds(500));
        var started = Stopwatch.GetTimestamp();
        // A single failed write is not an outage: only repeated consecutive failures open the backoff.
        for (var attempt = 0; attempt < ProviderResponseCache.FailuresBeforeBackoff; attempt++)
            await responseCache.SaveAsync("tmdb", $"locked-{attempt}", RottenTomatoesScores.Empty, CancellationToken.None);
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 9);

        started = Stopwatch.GetTimestamp();
        await responseCache.SaveAsync("tmdb", "backoff", RottenTomatoesScores.Empty, CancellationToken.None);
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 0.4);
        Assert.Empty(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        started = Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cache(CreateStore()).SaveAsync("tmdb", "canceled", RottenTomatoesScores.Empty, cancellation.Token));
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 3);
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        clock.Now = clock.Now.AddSeconds(6);
        await responseCache.SaveAsync("tmdb", "recovered", RottenTomatoesScores.Empty, CancellationToken.None);
        Assert.NotNull(await responseCache.GetAsync<RottenTomatoesScores>("tmdb", "recovered", TimeSpan.FromHours(12), CancellationToken.None));
        Assert.Single(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
    }

    [Fact]
    public async Task ForcedOversizedResponse_InvalidatesOlderPersistentPayload_AndRestartFetchesAgain()
    {
        var large = false;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(JsonSerializer.Serialize(new
        {
            id = 42, title = large ? "New oversized" : "Old", overview = large ? new string('x', 300_000) : "Small"
        })));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var client = Tmdb(handler, memory, Cache(CreateStore()));
        Assert.Equal("Old", (await Details(client, false))!.Title);
        large = true;
        Assert.Equal("New oversized", (await Details(client, false, forceRefresh: true))!.Title);
        var row = Assert.Single(await CreateStore().GetByProviderAsync("responsecache-tmdb", 100, CancellationToken.None));
        Assert.Equal("{\"version\":0}", row.MetadataJson);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal("New oversized", (await Details(Tmdb(handler, restartedMemory, Cache(CreateStore())), false))!.Title);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalHttpStartedDuringForce_CannotOverwriteSuccessfulForce_ButCanPublishAfterForceFailure(bool forceSucceeds)
    {
        var forceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNormal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        using var handler = new AsyncHttpMessageHandler(async (_, token) =>
        {
            var request = Interlocked.Increment(ref requestCount);
            if (request == 1)
            {
                forceStarted.TrySetResult();
                await releaseForce.Task.WaitAsync(token);
                return forceSucceeds ? StubHttpMessageHandler.Json("{\"id\":42,\"title\":\"New\"}")
                    : StubHttpMessageHandler.Json("{}", HttpStatusCode.BadRequest);
            }
            normalStarted.TrySetResult();
            await releaseNormal.Task.WaitAsync(token);
            return StubHttpMessageHandler.Json("{\"id\":42,\"title\":\"Old\"}");
        });
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sharedResponseCache = Cache(CreateStore());
        var forced = Details(Tmdb(handler, memory, sharedResponseCache), false, forceRefresh: true);
        await forceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var normal = Details(Tmdb(handler, memory, sharedResponseCache), false);
        await normalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        releaseForce.TrySetResult();
        if (forceSucceeds) Assert.Equal("New", (await forced)!.Title);
        else await Assert.ThrowsAsync<ExternalApiException>(() => forced);
        releaseNormal.TrySetResult();
        var expected = forceSucceeds ? "New" : "Old";
        Assert.Equal(expected, (await normal)!.Title);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(expected, (await Details(Tmdb(handler, restartedMemory, Cache(CreateStore())), false))!.Title);
        Assert.Equal(2, requestCount);
        AssertNoPublicationEntries(sharedResponseCache);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RottenTomatoesFailedForcedFetch_PreservesValidNormalScoresInEitherCompletionOrder(bool normalCompletesFirst, bool persistence)
    {
        var forceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNormal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        using var handler = new AsyncHttpMessageHandler(async (request, token) =>
        {
            var number = Interlocked.Increment(ref requestCount);
            if (number == 1)
            {
                forceStarted.TrySetResult();
                await releaseForce.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (request.RequestUri!.AbsolutePath == "/search")
            {
                normalStarted.TrySetResult();
                await releaseNormal.Task.WaitAsync(token);
                return Html("<search-page-media-row release-year=\"2026\" tomatometer-score=\"88\"><a href=\"/m/example\" data-qa=\"info-name\">Example</a></search-page-media-row>");
            }
            return Html("<script id=\"media-scorecard-json\">{\"criticsScore\":{\"score\":\"88\"}}</script>");
        });
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sharedResponseCache = Cache(CreateStore());
        var forced = Scores(RottenTomatoes(handler, memory, persistence ? sharedResponseCache : null), forceRefresh: true);
        await forceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var normal = Scores(RottenTomatoes(handler, memory, persistence ? sharedResponseCache : null));
        await normalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (normalCompletesFirst)
        {
            releaseNormal.TrySetResult();
            Assert.Equal(88, (await normal).CriticScore);
        }
        releaseForce.TrySetResult();
        Assert.Equal(RottenTomatoesScores.Empty, await forced);
        releaseNormal.TrySetResult();
        Assert.Equal(88, (await normal).CriticScore);
        Assert.Equal(88, (await Scores(RottenTomatoes(handler, memory, persistence ? sharedResponseCache : null))).CriticScore);
        using var restartedMemory = new MemoryCache(new MemoryCacheOptions());
        if (persistence) Assert.Equal(88, (await Scores(RottenTomatoes(handler, restartedMemory, Cache(CreateStore())))).CriticScore);
        Assert.Equal(3, requestCount);
        AssertNoPublicationEntries(sharedResponseCache);
    }

    [Fact]
    public async Task RottenTomatoesNormalFetchStartedBeforeFailedForce_ReturnsItsValidScoresWhenForceFailsFirst()
    {
        var normalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNormal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        using var handler = new AsyncHttpMessageHandler(async (request, token) =>
        {
            var number = Interlocked.Increment(ref requestCount);
            if (number == 1)
            {
                normalStarted.TrySetResult();
                await releaseNormal.Task.WaitAsync(token);
                return Html("<search-page-media-row release-year=\"2026\" tomatometer-score=\"88\"><a href=\"/m/example\" data-qa=\"info-name\">Example</a></search-page-media-row>");
            }
            return request.RequestUri!.AbsolutePath == "/search"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Html("<script id=\"media-scorecard-json\">{\"criticsScore\":{\"score\":\"88\"}}</script>");
        });
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var sharedResponseCache = Cache(CreateStore());
        var normal = Scores(RottenTomatoes(handler, memory, sharedResponseCache));
        await normalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(RottenTomatoesScores.Empty, await Scores(RottenTomatoes(handler, memory, sharedResponseCache), forceRefresh: true));
        releaseNormal.TrySetResult();
        Assert.Equal(88, (await normal).CriticScore);
        Assert.Equal(3, requestCount);
        AssertNoPublicationEntries(sharedResponseCache);
    }

    [Theory]
    [InlineData("tmdb", "rottentomatoes")]
    [InlineData("rottentomatoes", "tmdb")]
    [InlineData("omdb", "tmdb")]
    [InlineData("tmdb", "omdb")]
    public async Task ProviderIoBackoff_DoesNotSuppressOtherProvidersPersistence(string failedProvider, string healthyProvider)
    {
        var store = new InterceptingStore(CreateStore()) { BlockReads = true, BlockProvider = $"responsecache-{failedProvider}" };
        var cache = Cache(store, new TestTimeProvider(DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(300));
        // Only repeated consecutive failures open the provider's backoff.
        for (var attempt = 0; attempt < ProviderResponseCache.FailuresBeforeBackoff; attempt++)
            Assert.Null(await cache.GetAsync<RottenTomatoesScores>(failedProvider, $"blocked-{attempt}", TimeSpan.FromHours(12), CancellationToken.None));
        Assert.True(store.ReadCanceled);
        var scores = new RottenTomatoesScores(88, 91);
        await cache.SaveAsync(healthyProvider, "healthy", scores, CancellationToken.None);
        Assert.Equal(scores, (await cache.GetAsync<RottenTomatoesScores>(healthyProvider, "healthy", TimeSpan.FromHours(12), CancellationToken.None))!.Value);
        await cache.SaveAsync(failedProvider, "backoff", scores, CancellationToken.None);
        Assert.Equal(ProviderResponseCache.FailuresBeforeBackoff + 1, store.ReadCount);
        Assert.Equal(1, store.WriteCount);
        Assert.Single(await CreateStore().GetByProviderAsync($"responsecache-{healthyProvider}", 100, CancellationToken.None));
        Assert.Empty(await CreateStore().GetByProviderAsync($"responsecache-{failedProvider}", 100, CancellationToken.None));
    }

    private static void AssertNoPublicationEntries(ProviderResponseCache cache)
    {
        var entries = (System.Collections.IDictionary)typeof(ProviderResponseCache)
            .GetField("_publications", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(cache)!;
        Assert.Empty(entries);
    }

    private static TmdbClient Tmdb(HttpMessageHandler handler, IMemoryCache memory, ProviderResponseCache cache) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") }, memory,
        Microsoft.Extensions.Options.Options.Create(new TmdbOptions { BearerToken = "test-token" }),
        NullLogger<TmdbClient>.Instance, responseCache: cache);
    private static RottenTomatoesClient RottenTomatoes(HttpMessageHandler handler, IMemoryCache memory, ProviderResponseCache? cache, IWikimediaClient? wikimedia = null) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://www.rottentomatoes.com/") }, memory,
        Microsoft.Extensions.Options.Options.Create(new RottenTomatoesOptions()), NullLogger<RottenTomatoesClient>.Instance,
        wikimediaClient: wikimedia, responseCache: cache);
    private static Task<TmdbDetailsWithExtras?> Details(TmdbClient client, bool television, bool forceRefresh = false) => television
        ? client.GetTvDetailsAsync(42, CancellationToken.None, forceRefresh)
        : client.GetMovieDetailsAsync(42, CancellationToken.None, forceRefresh);
    private static Task<RottenTomatoesScores> Scores(RottenTomatoesClient client, bool forceRefresh = false) =>
        client.GetScoresAsync(PremiereMediaType.Movie, "Example", 2026, null, CancellationToken.None, forceRefresh);
    private static HttpResponseMessage Html(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/html") };

    public void Dispose() => _database.Dispose();

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider, Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class AsyncHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class NoOpMaintenance : ICalendarCacheMaintenance, IImageCacheMaintenance, ICalendarFilterUsageStore
    {
        public int CleanupCalls;
        public Task<int> CleanupAsync(DateTimeOffset nowUtc, TimeSpan retention, CancellationToken token)
        {
            CleanupCalls++;
            return Task.FromResult(0);
        }
        public Task<int> CleanupAsync(DateTimeOffset cutoffUtc, IReadOnlySet<string> retainedProfileKeys, CancellationToken token) => Task.FromResult(0);
        public Task<CalendarCacheMetadata?> GetWeekMetadataAsync(DateOnly start, DateOnly end, string key, CancellationToken token) => Task.FromResult<CalendarCacheMetadata?>(null);
        public Task<IReadOnlyList<CalendarFilterUsageProfile>> GetTopProfilesAsync(int count, DateTimeOffset now, TimeSpan retention, CancellationToken token) => Task.FromResult<IReadOnlyList<CalendarFilterUsageProfile>>([]);
        public Task<CalendarFilterUsageProfile?> GetProfileAsync(string key, CancellationToken token) => Task.FromResult<CalendarFilterUsageProfile?>(null);
        public Task RecordUseAsync(CalendarPageMode mode, CalendarFilters filters, int count, DateTimeOffset now, CancellationToken token) => Task.CompletedTask;
        public Task MarkWarmedAsync(string key, CalendarPageMode mode, CalendarFilters filters, bool isDefault, int count, DateTimeOffset now, CancellationToken token) => Task.CompletedTask;
        public Task MarkWarmFailedAsync(string key, CalendarPageMode mode, CalendarFilters filters, bool isDefault, string failure, DateTimeOffset now, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class InterceptingStore(IProviderCacheStateStore inner) : IProviderCacheStateStore
    {
        public bool Fail { get; set; }
        public bool BlockReads { get; set; }
        public bool SnapshotBeforeBlock { get; set; }
        public bool BlockWrites { get; set; }
        public string? BlockProvider { get; set; }
        public bool ReadCanceled { get; private set; }
        public bool WriteCanceled { get; private set; }
        public int ReadCount;
        public int WriteCount;
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProviderCacheState?> GetAsync(string provider, ProviderCacheScope scope, string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ReadCount);
            var snapshot = SnapshotBeforeBlock ? await inner.GetAsync(provider, scope, key, cancellationToken) : null;
            ReadStarted.TrySetResult();
            if (BlockReads && (BlockProvider is null || BlockProvider == provider))
            {
                try { await ReleaseRead.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { ReadCanceled = true; throw; }
            }
            if (Fail) throw new IOException("test failure with sensitive payload");
            return SnapshotBeforeBlock ? snapshot : await inner.GetAsync(provider, scope, key, cancellationToken);
        }
        public async Task SaveAsync(ProviderCacheState state, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref WriteCount);
            WriteStarted.TrySetResult();
            if (BlockWrites && (BlockProvider is null || BlockProvider == state.Provider))
            {
                try { await ReleaseWrite.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { WriteCanceled = true; throw; }
            }
            if (Fail) throw new IOException("test failure with sensitive payload");
            await inner.SaveAsync(state, cancellationToken);
        }
        public Task<IReadOnlyList<ProviderCacheState>> GetRecentAsync(int take, CancellationToken token) => inner.GetRecentAsync(take, token);
        public Task<IReadOnlyList<ProviderCacheState>> GetByProviderAsync(string provider, int take, CancellationToken token) => inner.GetByProviderAsync(provider, take, token);
        public Task<int> CleanupResponseCacheAsync(DateTimeOffset cutoffUtc, CancellationToken token) => inner.CleanupResponseCacheAsync(cutoffUtc, token);
    }
}
