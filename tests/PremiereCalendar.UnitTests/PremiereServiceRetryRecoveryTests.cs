using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Theory]
    [InlineData("watchmode")]
    [InlineData("fanart")]
    [InlineData("thetvdb")]
    public async Task AKeyThatIsAddedLaterRefreshesTheTitles(string source)
    {
        var settings = new ItemCacheSettingsStore();
        var sources = settings.Settings.Sources;
        sources.Watchmode.Enabled = sources.Fanart.Enabled = sources.TheTvdb.Enabled = true;
        var clock = new ItemCacheClock();
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock, settings);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        await using (var without = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken))
        {
            without.RecordComponentOutcome(identity, "artwork", false);
            Assert.False(without.ComponentRetryAllowed(identity, "artwork"));
        }

        if (source == "watchmode") sources.Watchmode.ApiKey = "added";
        else if (source == "fanart") sources.Fanart.ApiKey = "added";
        else sources.TheTvdb.ApiKey = "added";

        // Another cache partition: nothing of the keyless one is carried over.
        await using var with = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken);
        Assert.True(with.ComponentRetryAllowed(identity, "artwork"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnAskedRefreshSkipsTheWaitAfterAFailure(bool asked)
    {
        var clock = new ItemCacheClock();
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        await using var session = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken);
        session.RecordComponentOutcome(identity, "tvmaze", false);

        using (ProviderRefreshScope.Use(ProviderRefreshScope.Create(asked)))
            Assert.Equal(asked, session.ComponentRetryAllowed(identity, "tvmaze"));
        Assert.False(session.ComponentRetryAllowed(identity, "tvmaze"));
    }

    [Fact]
    public async Task ALongWatchmodeWaitStartsNoAvailabilityWorkBeforeItEnds()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        await coordinator.ImportAsync([ItemCacheLegacyItem(date, clock)], TestContext.Current.CancellationToken);
        SetOptionalOwnershipMetadata(store, metadata => metadata with { AvailabilityComplete = false });
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        await using var session = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken);
        await session.PrepareAsync([identity], null, TestContext.Current.CancellationToken);
        session.RecordComponentOutcome(identity, "watchmode", false, clock.GetUtcNow().AddHours(1));

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(session.AvailabilityRefreshNeeded(identity));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(session.AvailabilityRefreshNeeded(identity));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACoverThatFailedIsStillRecoveredAndStays(bool refreshedDuringTheWait)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var artwork = new OptionalOwnershipArtwork { Successful = false };
        var tmdb = ItemCacheMovie(date);
        tmdb.MovieDetailsById[901] = tmdb.MovieDetailsById[901] with { BackdropPath = "/back.jpg" };
        var cache = new FakeCalendarCache();
        var service = CreateService(tmdb, omdb: ItemCacheOmdb("7.1"), artworkProviders: [artwork],
            calendarCache: cache, itemEnrichmentCache: coordinator);
        async Task<PremiereItem> LoadAsync() => Assert.Single(await service.GetPremieresAsync(date, date,
            TestContext.Current.CancellationToken, filters: new CalendarFilters { ShowSeries = false }));
        const string poster = "https://assets.fanart.tv/poster.jpg";
        Assert.NotEqual(poster, (await LoadAsync()).PosterUrl);
        if (refreshedDuringTheWait)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), TestContext.Current.CancellationToken);
            await LoadAsync();
        }

        artwork.Successful = true;
        artwork.Candidate = new(poster, "Fanart.tv");
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(poster, (await LoadAsync()).PosterUrl);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(poster, (await LoadAsync()).PosterUrl);
    }

    [Fact]
    public async Task ATitleThatGetsAnImdbIdDuringAnOmdbWaitIsStillAskedLater()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var unnamed = ItemCacheMovie(date);
        unnamed.MovieDetailsById[901] = unnamed.MovieDetailsById[901] with { ExternalIds = new TmdbExternalIds() };
        await CreateService(unnamed, omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);

        clock.Advance(TimeSpan.FromHours(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), TestContext.Current.CancellationToken);
        await CreateService(ItemCacheMovie(date), omdb: new FakeOmdbClient { ThrowOnGet = true }, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        // Another refresh of the title while OMDb still waits; this time the IMDb dataset answers.
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        var dataset = new EnrichmentReliabilityTests.FakeImdbRatingsStore
        {
            Ratings = new Dictionary<string, ImdbRatingRecord> { ["tt0000901"] = new("tt0000901", 6.5, 100, DateTimeOffset.UnixEpoch) }
        };
        await CreateService(ItemCacheMovie(date), omdb: new FakeOmdbClient { ThrowOnGet = true }, imdbRatingsStore: dataset,
            itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);

        clock.Advance(TimeSpan.FromDays(2));
        var omdb = ItemCacheOmdb("7.1");
        await CreateService(ItemCacheMovie(date), omdb: omdb, imdbRatingsStore: dataset, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        Assert.Equal("tt0000901", Assert.Single(omdb.Calls));
    }
}
