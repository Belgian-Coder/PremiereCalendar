using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScoresThatCameWithASourceImdbIdOutliveTheFinalItemCheck(bool tmdbHasImdbId)
    {
        var date = new DateOnly(2026, 11, 2);
        var tmdb = ItemCacheMovie(date);
        tmdb.MovieDetailsById[901] = new TmdbDetailsWithExtras
        {
            Id = 901, Runtime = 100, ExternalIds = tmdbHasImdbId ? new TmdbExternalIds { ImdbId = "tt0000901" } : null
        };
        var omdb = new FakeOmdbClient();
        if (!tmdbHasImdbId) omdb.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True", Metascore = "66" };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Candidate", 901, "tt0000901", null,
                "Simkl", ImdbScore: 7.6, ImdbVoteCount: 987)]
        };
        var clock = new ItemCacheClock();
        var service = CreateService(tmdb, omdb: omdb, discoveryProviders: [discovery], imdbRatingsStore: new FakeImdbRatingsStore(),
            itemEnrichmentCache: ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock));

        var item = Assert.Single((await DegradedFinalAsync(service, date, filters: new CalendarFilters { ShowSeries = false })).Items);

        Assert.Equal(7.6, item.ImdbScore);
        Assert.Equal(987, item.ImdbVoteCount);
        if (!tmdbHasImdbId) Assert.Equal(66, item.MetacriticScore);
    }

    [Fact]
    public async Task AScoreThatOnlyAFailedSourceSuppliedStaysWhenAnotherSourceListsTheTitleAgain()
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        var tmdb = ItemCacheMovie(date);
        tmdb.MovieDetailsById[901] = new TmdbDetailsWithExtras { Id = 901, Runtime = 100 };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Candidate", 901, "tt0000901", null,
                "Simkl", ImdbScore: 7.6, ImdbVoteCount: 987)]
        };
        var clock = new ItemCacheClock();
        var filters = new CalendarFilters { ShowSeries = false };
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock);
        PremiereService Service(INamedPremiereDiscoveryProvider source) => CreateService(tmdb, calendarCache: files.CreateCache(),
            discoveryProviders: [source], itemEnrichmentCache: coordinator);
        await DegradedFinalAsync(Service(discovery), date, filters: filters);

        var denied = new DegradedThrowingProvider("Simkl", new ProviderRequestException("simkl",
            new ProviderFailure("authentication_denied", 403, DateTimeOffset.UtcNow.AddMinutes(15))));
        var item = Assert.Single((await DegradedFinalAsync(Service(denied), date, forceRefresh: true, filters: filters)).Items);

        Assert.Equal(7.6, item.ImdbScore);
        Assert.Equal(987, item.ImdbVoteCount);
    }

    [Fact]
    public async Task TheAllViewShowsTheCachedMediaWeekWhenTheOtherOneFailsToLoad()
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        var series = new FakeTmdbClient { TvItems = [new() { Id = 905, Name = "Cached show", FirstAirDate = date.ToString("yyyy-MM-dd") }] };
        await DegradedFinalAsync(CreateService(series, calendarCache: files.CreateCache()), date,
            filters: new CalendarFilters { ShowMovies = false });

        var failing = new FakeTmdbClient { MovieDiscoveryException = new ExternalApiException("TMDb movies failed.") };
        var final = await DegradedFinalAsync(CreateService(failing, calendarCache: files.CreateCache()), date,
            filters: new CalendarFilters());

        Assert.True(final.HasSourceErrors);
        Assert.Equal(905, Assert.Single(final.Items).TmdbId);
    }

    [Fact]
    public async Task ATitleFoundByASourceKeepsTmdbsOriginalTitle()
    {
        var date = new DateOnly(2026, 11, 2);
        var tmdb = new FakeTmdbClient();
        tmdb.MovieDetailsById[906] = new TmdbDetailsWithExtras { Id = 906, Title = "The Host", OriginalTitle = "괴물" };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "The Host", 906, null, null, "Simkl")]
        };

        var final = await DegradedFinalAsync(CreateService(tmdb, discoveryProviders: [discovery]), date,
            filters: new CalendarFilters { ShowSeries = false });

        Assert.Equal("괴물", Assert.Single(final.Items).OriginalTitle);
    }

    [Fact]
    public async Task ALoadThatStartedEarlierDoesNotReplaceANewerCompleteWeek()
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        ICalendarCache cache = files.CreateCache();
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var item = ItemCacheLegacyItem(date, new ItemCacheClock());
        await cache.SetWeekAsync(date, date, "week", [item with { Title = "Newer" }], CancellationToken.None);

        await cache.SetWeekAsync(date, date, "week", [item with { Title = "Older" }], started, CancellationToken.None);

        Assert.Equal("Newer", Assert.Single((await cache.GetWeekAsync(date, date, "week", CancellationToken.None))!).Title);
    }

    [Fact]
    public async Task ARefreshIsSavedOverAWeekThatAnotherLoadFinishedMeanwhile()
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        var filters = new CalendarFilters { ShowSeries = false };
        FakeTmdbClient Movie(string title) => new()
        {
            MovieItems = [new() { Id = 901, Title = title, ReleaseDate = date.ToString("yyyy-MM-dd") }]
        };
        var meanwhile = new CallbackProvider(() => DegradedFinalAsync(
            CreateService(Movie("Older"), calendarCache: files.CreateCache()), date, filters: filters));

        await DegradedFinalAsync(CreateService(Movie("Refreshed"), calendarCache: files.CreateCache(),
            discoveryProviders: [meanwhile]), date, forceRefresh: true, filters: filters);

        var reopened = await DegradedFinalAsync(CreateService(Movie("Unused"), calendarCache: files.CreateCache()), date,
            filters: filters);
        Assert.Equal("Refreshed", Assert.Single(reopened.Items).Title);
    }

    private sealed class CallbackProvider(Func<Task> callback) : INamedPremiereDiscoveryProvider
    {
        public string DisplayName => "Simkl";
        public async Task<IReadOnlyList<ExternalPremiereCandidate>> GetCandidatesAsync(DateOnly start, DateOnly end,
            CancellationToken cancellationToken, bool forceRefresh = false)
        {
            await callback();
            return [];
        }
    }
}
