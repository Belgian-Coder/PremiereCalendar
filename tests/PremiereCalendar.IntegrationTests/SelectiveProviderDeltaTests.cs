using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PremiereCalendar.IntegrationTests.Support;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

public sealed class SelectiveProviderDeltaTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-05-16T12:00:00Z");

    [Fact]
    public async Task DeltaInspectsOnlyKnownChangedTitlesAndReplayUsesActualChangeTimestamp()
    {
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/3/movie/changes" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[{"id":42},{"id":99999}]}"""),
            "/3/tv/changes" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[]}"""),
            "/3/movie/42/changes" => StubHttpMessageHandler.Json("""{"changes":[{"key":"overview","items":[{"time":"2026-05-16 10:00:00 UTC"}]}]}"""),
            _ => throw new InvalidOperationException("Unexpected non-targeted request")
        });
        var state = new StateStore();
        var items = new ItemStore { Known = [42] };
        var clock = new Clock();
        var service = Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, items, clock: clock);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Now, (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!.LastCheckedUtc);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests, request => request.Uri.AbsolutePath == "/3/movie/42/changes");
        // Successful feeds keep their own cadence; replay the overlapping window
        // once that cadence is due, rather than requesting an immediate duplicate.
        clock.UtcNow = Now.AddHours(1);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, items.InvalidationChanges);
        Assert.Equal(DateTimeOffset.Parse("2026-05-16T10:00:00Z"), items.Invalidated[42]);
        Assert.Equal(2, handler.Requests.Count(request => request.Uri.AbsolutePath == "/3/movie/42/changes"));
        Assert.DoesNotContain(handler.Requests, request => request.Uri.AbsolutePath.Contains("99999"));
        var marker = await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken);
        Assert.Equal(Now.AddHours(1), marker!.LastCheckedUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedHistoryOrInvalidationDoesNotAdvanceSuccessfulWatermark(bool failInvalidation)
    {
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/3/movie/changes" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[{"id":42}]}"""),
            "/3/tv/changes" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[]}"""),
            "/3/movie/42/changes" => StubHttpMessageHandler.Json(failInvalidation
                ? """{"changes":[{"key":"overview","items":[{"time":"2026-05-16 10:00:00 UTC"}]}]}"""
                : """{"changes":[{"key":"overview","items":[{"time":"invalid"}]}]}"""),
            _ => throw new InvalidOperationException("Unexpected request outside the targeted media feeds")
        });
        var state = new StateStore();
        var previous = new ProviderCacheState("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddDays(-1), null, "old", 0, null);
        await state.SaveAsync(previous, TestContext.Current.CancellationToken);
        var items = new ItemStore { Known = [42], FailInvalidation = failInvalidation };
        var service = Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, items);
        await Assert.ThrowsAsync<ExternalApiException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(previous, await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken));
        Assert.Equal(Now, (await state.GetAsync("tmdb", ProviderCacheScope.Global, "tv-changes", TestContext.Current.CancellationToken))!.LastCheckedUtc);
    }

    [Fact]
    public async Task OverCapChangeFeedFailsInsteadOfAcceptingPartialCoverage()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("""{"page":1,"total_pages":2,"results":[{"id":42}]}"""));
        await Assert.ThrowsAsync<TmdbChangeFeedOverflowException>(() => Tmdb(handler, maxPages: 1)
            .GetChangedMovieIdsAsync(new(2026, 5, 15), new(2026, 5, 16), TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(2, 3, new[] { 1, 2, 3 })] // A later page reports more pages: read those too.
    [InlineData(3, 2, new[] { 1, 2, 3 })] // Later pages come from an older, shorter snapshot.
    public async Task PagesWithDifferentTotalsAreReadToTheHighestTotal(int firstTotal, int laterTotal, int[] expected)
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var page = Page(request);
            return StubHttpMessageHandler.Json($$"""{"page":{{page}},"total_pages":{{(page == 1 ? firstTotal : laterTotal)}},"results":[{"id":{{page}}}]}""");
        });
        var changes = await Tmdb(handler).GetChangedMovieIdsAsync(new(2026, 5, 16), new(2026, 5, 16), TestContext.Current.CancellationToken);
        Assert.Equal(expected, changes.Select(change => change.Id));
        Assert.Equal(expected.Length, handler.Requests.Count);
        Assert.IsType<TmdbIncompleteChangeList>(changes);
    }

    [Theory]
    [InlineData(-1, true)] // Yesterday is read for the last time, so a possibly missed title is recorded.
    [InlineData(0, false)] // Today is read again by the next cycle.
    public async Task UnevenTotalsRecordAGapOnlyForDaysThatAreNotReadAgain(int priorDays, bool gap)
    {
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.AbsolutePath == "/3/movie/changes"
            ? StubHttpMessageHandler.Json($$"""{"page":{{Page(request)}},"total_pages":{{(Page(request) == 1 ? 3 : 2)}},"results":[]}""")
            : StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[]}"""));
        var state = new StateStore();
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddDays(priorDays).AddHours(-2), null, "old", 0, null), TestContext.Current.CancellationToken);
        var run = Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, new()).RunOnceAsync(TestContext.Current.CancellationToken);
        if (gap) await Assert.ThrowsAsync<ProviderWorkContinuationException>(() => run); // Today follows at once.
        else await run;
        var saved = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!;
        Assert.Equal(gap ? DateTimeOffset.Parse("2026-05-16T00:00:00Z") : Now, saved.LastCheckedUtc);
        Assert.Contains($"\"coverageGap\":{(gap ? "true" : "false")}", saved.MetadataJson);
    }

    [Fact]
    public async Task AListThatGrowsTodayLeavesNoGapInYesterday()
    {
        // Only a window that holds today changes while it is read.
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(
            request.RequestUri!.AbsolutePath != "/3/movie/changes" ? """{"page":1,"total_pages":1,"results":[]}"""
            : $$"""{"page":{{Page(request)}},"total_pages":{{(request.RequestUri.Query.Contains("end_date=2026-05-16") && Page(request) == 1 ? 3 : 2)}},"results":[]}"""));
        var state = new StateStore();
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddHours(-13), null, "old", 0, null), TestContext.Current.CancellationToken);
        var service = Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, new());

        await Assert.ThrowsAsync<ProviderWorkContinuationException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
        var yesterday = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!;
        Assert.Contains("\"coverageGap\":false", yesterday.MetadataJson);
        Assert.Contains("\"end\":\"2026-05-15\"", yesterday.MetadataJson);
    }

    [Fact]
    public async Task AnEditMadeTodayInvalidatesTheCachedTitleInTheSameCycle()
    {
        // Like TMDb, an item history leaves out the end day: an edit of 16 May is only listed up to 17 May.
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(request.RequestUri!.AbsolutePath switch
        {
            "/3/movie/changes" => """{"page":1,"total_pages":1,"results":[{"id":42}]}""",
            "/3/tv/changes" => """{"page":1,"total_pages":1,"results":[]}""",
            _ => request.RequestUri.Query.Contains("end_date=2026-05-17")
                ? """{"changes":[{"key":"overview","items":[{"time":"2026-05-16 10:00:00 UTC"}]}]}""" : """{"changes":[]}"""
        }));
        var state = new StateStore(); // Today was read before, so the window holds only today.
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddHours(-2), null, "old", 0, null), TestContext.Current.CancellationToken);
        var items = new ItemStore { Known = [42] };
        await Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, items).RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DateTimeOffset.Parse("2026-05-16T10:00:00Z"), items.Invalidated[42]);
        Assert.Single(handler.Requests, request => request.Uri.Query.Contains("start_date=2026-05-16&end_date=2026-05-16") && request.Uri.AbsolutePath == "/3/movie/changes");
    }
    [Fact]
    public async Task EveryCycleReadsAFreshChangeList()
    {
        var id = 0;
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(request.RequestUri!.AbsolutePath == "/3/movie/changes"
            ? $$"""{"page":1,"total_pages":1,"results":[{"id":{{++id}}}]}"""
            : request.RequestUri.AbsolutePath == "/3/tv/changes" ? """{"page":1,"total_pages":1,"results":[]}""" : """{"changes":[]}"""));
        var clock = new Clock();
        var state = new StateStore(); // Read today before, so both cycles request the same window and cache key.
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddHours(-2), null, "old", 0, null), TestContext.Current.CancellationToken);
        var service = Service(Tmdb(handler), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, new ItemStore { Known = [1, 2] }, clock: clock);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        clock.UtcNow = Now.AddHours(1);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests, request => request.Uri.AbsolutePath == "/3/movie/2/changes");
    }


    [Fact]
    public async Task InvalidLaterChangePageStillFailsAndNamesThePage()
    {
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(Page(request) == 1
            ? """{"page":1,"total_pages":2,"results":[{"id":1}]}""" : """{"page":2,"total_pages":2}"""));
        var exception = await Assert.ThrowsAsync<ExternalApiException>(() => Tmdb(handler)
            .GetChangedMovieIdsAsync(new(2026, 5, 16), new(2026, 5, 16), TestContext.Current.CancellationToken));
        Assert.Contains("invalid page 2", exception.Message);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(0)] // Ten minutes past midnight: the continuation must read today, not wait for the hourly interval.
    public async Task OversizedWindowCatchesUpDayByDayAndRecordsTheIncompleteDay(int hour)
    {
        // 15 May alone has more pages than can be read, so the two-day window has too; 16 May fits.
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/3/tv/changes") return StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[]}""");
            // Like TMDb, the history leaves out the end day: the edit of 15 May needs an end date of 16 May.
            if (request.RequestUri.AbsolutePath != "/3/movie/changes") return StubHttpMessageHandler.Json(
                request.RequestUri.Query.Contains("start_date=2026-05-15&end_date=2026-05-16")
                    ? """{"changes":[{"key":"overview","items":[{"time":"2026-05-15 09:00:00 UTC"}]}]}""" : """{"changes":[]}""");
            var page = Page(request);
            var total = request.RequestUri.Query.Contains("start_date=2026-05-15") ? 3 : 1;
            return StubHttpMessageHandler.Json($$"""{"page":{{page}},"total_pages":{{total}},"results":[{"id":{{page}}}]}""");
        });
        var state = new StateStore();
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddDays(-1), null, "old", 0, null), TestContext.Current.CancellationToken);
        var clock = new Clock { UtcNow = new DateTimeOffset(2026, 5, 16, hour, 10, 0, TimeSpan.Zero) };
        var service = Service(Tmdb(handler, maxPages: 2), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state,
            new ItemStore { Known = [1, 2] }, clock: clock);

        var continuation = await Assert.ThrowsAsync<ProviderWorkContinuationException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
        var partial = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!;
        Assert.Equal(DateTimeOffset.Parse("2026-05-16T00:00:00Z"), partial.LastCheckedUtc);
        Assert.Contains("\"coverageGap\":true", partial.MetadataJson);
        Assert.Equal(2, partial.ItemCount);
        foreach (var id in new[] { 1, 2 })
            Assert.Equal(DateTimeOffset.Parse("2026-05-15T09:00:00Z"),
                (await state.GetAsync("tmdb", ProviderCacheScope.Item, $"movie:{id}", TestContext.Current.CancellationToken))!.LastChangedUtc);
        // The session never carries a later start than the day it covers, so v1.2.25 cannot skip days after a rollback.
        var session = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-history-session", TestContext.Current.CancellationToken))!;
        Assert.Contains("\"StartedUtc\":\"2026-05-16T00:00:00", session.MetadataJson);

        clock.UtcNow = continuation.RetryAtUtc;
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        var complete = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!;
        Assert.Equal(continuation.RetryAtUtc, complete.LastCheckedUtc);
        Assert.Contains("\"coverageGap\":false", complete.MetadataJson);
        Assert.Contains("\"start\":\"2026-05-16\"", complete.MetadataJson);
    }

    [Fact]
    public async Task UnfinishedCatchUpSessionAlreadyCarriesTheWatermarkOfItsDay()
    {
        var fail = true;
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/3/tv/changes" => StubHttpMessageHandler.Json("""{"page":1,"total_pages":1,"results":[]}"""),
            "/3/movie/changes" => StubHttpMessageHandler.Json($$"""{"page":{{Page(request)}},"total_pages":{{(request.RequestUri.Query.Contains("end_date=2026-05-16") ? 3 : 1)}},"results":[{"id":42}]}"""),
            _ => fail ? StubHttpMessageHandler.Json("{}", HttpStatusCode.ServiceUnavailable) : StubHttpMessageHandler.Json("""{"changes":[]}""")
        });
        var state = new StateStore();
        await state.SaveAsync(new("tmdb", ProviderCacheScope.Global, "movie-changes", Now.AddDays(-2), null, "old", 0, null), TestContext.Current.CancellationToken);
        var service = Service(Tmdb(handler, maxPages: 2), Tvmaze(new(_ => StubHttpMessageHandler.Json("{}")), false), state, new ItemStore { Known = [42] });
        await Assert.ThrowsAsync<ExternalApiException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
        var session = (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-history-session", TestContext.Current.CancellationToken))!;
        Assert.Contains("\"StartedUtc\":\"2026-05-15T00:00:00", session.MetadataJson);

        fail = false; // The saved session is resumed and 15 May, the next unread day, is not skipped.
        await Assert.ThrowsAsync<ProviderWorkContinuationException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(DateTimeOffset.Parse("2026-05-15T00:00:00Z"),
            (await state.GetAsync("tmdb", ProviderCacheScope.Global, "movie-changes", TestContext.Current.CancellationToken))!.LastCheckedUtc);
        Assert.Single(handler.Requests, request => request.Uri.Query.Contains("end_date=2026-05-14") && request.Uri.AbsolutePath == "/3/movie/changes");
    }

    private static int Page(HttpRequestMessage request)
        => int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"]!, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task IrrelevantCastHistoryDoesNotInvalidateCachedMetadata()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("""{"changes":[{"key":"cast","items":[{"time":"2026-05-16 10:00:00 UTC"}]}]}"""));
        Assert.Equal(DateTimeOffset.MinValue, await Tmdb(handler).GetLastMetadataChangeUtcAsync(PremiereMediaType.Movie, 42, new(2026, 5, 15), new(2026, 5, 16), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"page\":2,\"total_pages\":1,\"results\":[]}")]
    [InlineData("{\"page\":1,\"results\":[]}")]
    [InlineData("{\"page\":1,\"total_pages\":1}")]
    [InlineData("{\"page\":1,\"total_pages\":1,\"results\":null}")]
    public async Task MalformedChangePageCannotBecomeSuccessfulEmptyCoverage(string body)
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(body));
        await Assert.ThrowsAsync<ExternalApiException>(() => Tmdb(handler)
            .GetChangedMovieIdsAsync(new(2026, 5, 15), new(2026, 5, 16), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TvmazeFailedOrNullFeedIsNotRecordedAsSuccessfullyEmpty()
    {
        foreach (var response in new[] { StubHttpMessageHandler.Json("{}", HttpStatusCode.ServiceUnavailable), StubHttpMessageHandler.Json("null") })
        {
            var state = new StateStore();
            var service = Service(Tmdb(new(_ => throw new InvalidOperationException())),
                Tvmaze(new(_ => response), true), state, new(), useTmdb: false, useTvmaze: true);
            await Assert.ThrowsAsync<ExternalApiException>(() => service.RunOnceAsync(TestContext.Current.CancellationToken));
            Assert.Null(await state.GetAsync("tvmaze", ProviderCacheScope.Global, "show-updates", TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TvmazeRecoveryUsesWiderWindowAndFencesUnknownReservationsBeforeKnownIds()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("""{"123":1778925600}"""));
        var state = new StateStore();
        await state.SaveAsync(new("tvmaze", ProviderCacheScope.Global, "show-updates", Now.AddDays(-5), null, "day", 0, null), TestContext.Current.CancellationToken);
        var items = new ItemStore { KnownTvmaze = [123] };
        await Service(Tmdb(new(_ => throw new InvalidOperationException())), Tvmaze(handler, true), state, items,
            useTmdb: false, useTvmaze: true).RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Contains("since=week", Assert.Single(handler.Requests).Uri.Query);
        Assert.Equal(["unmapped", "known"], items.TvmazeOrder);
    }

    [Fact]
    public async Task CheckedTvmazeCoverageBypassesOptionalCachedFeed()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            ++calls == 1 ? "null" : "{\"123\":1778925600}"));
        var client = Tvmaze(handler, true);
        Assert.Empty(await client.GetShowUpdatesAsync(TvmazeUpdateWindow.Day, TestContext.Current.CancellationToken));
        Assert.Single(await client.GetShowUpdatesCheckedAsync(TvmazeUpdateWindow.Day, TestContext.Current.CancellationToken));
        Assert.Single(await client.GetShowUpdatesCheckedAsync(TvmazeUpdateWindow.Day, TestContext.Current.CancellationToken));
        Assert.Equal(3, calls);
    }

    private static ProviderDeltaSyncService Service(ITmdbClient tmdb, ITvmazeClient tvmaze, StateStore state, ItemStore items,
        bool useTmdb = true, bool useTvmaze = false, Clock? clock = null) => new(tmdb, tvmaze, state,
        new Monitor<ProviderDeltaSyncOptions>(new() { UseTmdbChanges = useTmdb, UseTvmazeUpdates = useTvmaze }),
        clock ?? new Clock(), NullLogger<ProviderDeltaSyncService>.Instance, itemEnrichmentStore: items);

    private static TmdbClient Tmdb(StubHttpMessageHandler handler, int maxPages = 500) => new(
        new HttpClient(handler) { BaseAddress = new("https://api.themoviedb.org/3/") }, new MemoryCache(new MemoryCacheOptions()),
        Microsoft.Extensions.Options.Options.Create(new TmdbOptions { BearerToken = "test", MaxPagesPerQuery = maxPages, MaxUnfilteredPagesPerQuery = maxPages }),
        NullLogger<TmdbClient>.Instance);

    private static TvmazeClient Tvmaze(StubHttpMessageHandler handler, bool enabled) => new(
        new HttpClient(handler) { BaseAddress = new("https://api.tvmaze.com/") }, new MemoryCache(new MemoryCacheOptions()),
        Microsoft.Extensions.Options.Options.Create(new TvmazeOptions { Enabled = enabled }));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
    private sealed class StateStore : IProviderCacheStateStore
    {
        private readonly Dictionary<(string, ProviderCacheScope, string), ProviderCacheState> _rows = [];
        public Task<ProviderCacheState?> GetAsync(string provider, ProviderCacheScope scope, string key, CancellationToken token)
            => Task.FromResult(_rows.GetValueOrDefault((provider, scope, key)));
        public Task SaveAsync(ProviderCacheState state, CancellationToken token) { _rows[(state.Provider, state.Scope, state.Key)] = state; return Task.CompletedTask; }
        public Task<IReadOnlyList<ProviderCacheState>> GetRecentAsync(int take, CancellationToken token) => Task.FromResult<IReadOnlyList<ProviderCacheState>>(_rows.Values.Take(take).ToArray());
        public Task<IReadOnlyList<ProviderCacheState>> GetByProviderAsync(string provider, int take, CancellationToken token) => Task.FromResult<IReadOnlyList<ProviderCacheState>>(_rows.Values.Where(row => row.Provider == provider).Take(take).ToArray());
    }
    private sealed class ItemStore : IItemEnrichmentStore
    {
        public HashSet<int> Known { get; init; } = [];
        public HashSet<int> KnownTvmaze { get; init; } = [];
        public Dictionary<int, DateTimeOffset> Invalidated { get; } = [];
        public List<string> TvmazeOrder { get; } = [];
        public bool FailInvalidation { get; init; }
        public int InvalidationChanges { get; private set; }
        public Task<IReadOnlySet<int>> FindKnownTmdbIdsAsync(PremiereMediaType media, IReadOnlyCollection<int> ids, CancellationToken token) => Task.FromResult<IReadOnlySet<int>>(ids.Where(Known.Contains).ToHashSet());
        public Task<IReadOnlySet<int>> FindKnownTvmazeIdsAsync(IReadOnlyCollection<int> ids, CancellationToken token)
            => Task.FromResult<IReadOnlySet<int>>(ids.Where(KnownTvmaze.Contains).ToHashSet());
        public Task<int> InvalidateTmdbAsync(PremiereMediaType media, IReadOnlyCollection<int> ids, DateTimeOffset changedAt, CancellationToken token)
        {
            if (FailInvalidation) throw new IOException("Simulated interrupted invalidation");
            var count = 0;
            foreach (var id in ids) if (!Invalidated.TryGetValue(id, out var old) || changedAt > old) { Invalidated[id] = changedAt; count++; }
            InvalidationChanges += count;
            return Task.FromResult(count);
        }
        public Task<int> FenceUnmappedTvmazeReservationsAsync(DateTimeOffset epoch, CancellationToken token) { TvmazeOrder.Add("unmapped"); return Task.FromResult(0); }
        public Task<int> InvalidateTvmazeAsync(IReadOnlyCollection<int> ids, DateTimeOffset changed, CancellationToken token) { TvmazeOrder.Add("known"); return Task.FromResult(0); }
        public Task<int> CleanupAsync(DateTimeOffset cutoff, CancellationToken token) => Task.FromResult(0);
        public Task<IReadOnlyDictionary<ItemEnrichmentIdentity, ItemEnrichmentRecord>> ReadManyAsync(string p, IReadOnlyCollection<ItemEnrichmentIdentity> ids, bool reserve, CancellationToken token) => throw new NotSupportedException();
        public Task<int> WriteManyAsync(string p, IReadOnlyList<ItemEnrichmentWrite> writes, CancellationToken token) => throw new NotSupportedException();
    }
}
