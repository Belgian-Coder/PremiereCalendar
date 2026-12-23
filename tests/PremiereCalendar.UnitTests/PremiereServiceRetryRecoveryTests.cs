using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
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
        {
            Assert.Equal(asked, session.ComponentRetryAllowed(identity, "tvmaze"));
            // Once it fails again, the other sources of the same title do not ask a second time.
            session.RecordComponentOutcome(identity, "tvmaze", false);
            Assert.False(session.ComponentRetryAllowed(identity, "tvmaze"));
        }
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
    public async Task ARefreshDuringAWatchmodeWaitKeepsTheNewNetwork()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var watchmode = new FakeWatchmodeClient { SourcesOutcomeSuccessful = false };
        async Task<PremiereItem> LoadAsync(string network)
        {
            var tmdb = OptionalOwnershipTmdb(date, true, null);
            tmdb.TvDetailsById[901] = tmdb.TvDetailsById[901] with { Networks = [new TmdbNetwork { Id = network.Length, Name = network }] };
            return Assert.Single(await CreateService(tmdb, omdb: ItemCacheOmdb("7.1"), watchmode: watchmode, itemEnrichmentCache: coordinator)
                .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: new CalendarFilters { ShowMovies = false }));
        }
        await LoadAsync("Old channel");
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Series, [901], clock.GetUtcNow(), TestContext.Current.CancellationToken);

        Assert.Contains("A new channel", (await LoadAsync("A new channel")).SourceNames);
    }

    [Theory]
    [InlineData("TMDb poster", "https://tmdb.example/new.jpg")]
    [InlineData("TMDb backdrop", "https://assets.fanart.tv/poster.jpg")]
    public void ARecoveredCoverReplacesOnlyAFallbackOfAnOlderSnapshot(string snapshotSource, string expected)
    {
        var clock = new ItemCacheClock();
        var read = clock.GetUtcNow();
        var record = new ItemEnrichmentRecord(new(PremiereMediaType.Movie, 901), "{}", null, read, null, read, 1, null, null)
            with { MetadataRevision = 2 };
        var stored = new ItemEnrichmentMetadata
        {
            Title = "Cached movie", PosterUrl = "https://assets.fanart.tv/poster.jpg", ImageSource = "Fanart.tv",
            ArtworkFetchedUtc = read.AddSeconds(2)
        };
        var item = ItemCacheLegacyItem(new DateOnly(2026, 11, 2), clock) with
        {
            PosterUrl = "https://tmdb.example/new.jpg", ImageSource = snapshotSource,
            EnrichmentVersion = new(1, 1, read, null, null)
        };

        Assert.Equal(expected, new ItemEnrichmentSnapshot(record, stored, null).Rebase(item, metadataChanged: false).PosterUrl);
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(true, 0, 1)]
    public async Task OnlyAnAskedRefreshInsistsOnANewOmdbAnswer(bool asked, int routine, int forced)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        clock.Advance(TimeSpan.FromHours(25));
        var omdb = new RoutineCountingOmdb();

        await CreateService(ItemCacheMovie(date), omdb: omdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, forceRefresh: asked, filters: filters);

        Assert.Equal((routine, forced), (omdb.Routine, omdb.Forced));
    }

    [Theory]
    [InlineData(75, 75)]
    [InlineData(null, 60)]    // nothing found there now: the saved OMDb score stays
    public async Task ASavedOmdbScoreDoesNotHideARottenTomatoesScoreReadSince(int? direct, int expected)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"),
            rottenTomatoes: new ComponentTomatoesClient { Result = new(70, 90) }, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        clock.Advance(TimeSpan.FromHours(25));
        var omdb = new RoutineCountingOmdb { SavedCritic = 60, SavedAtUtc = clock.GetUtcNow().AddDays(-3) };
        var tomatoes = new ComponentTomatoesClient { Result = new(direct, direct is null ? null : 91) };

        for (var load = 0; load < 2; load++)
        {
            var item = Assert.Single(await CreateService(ItemCacheMovie(date), omdb: omdb, rottenTomatoes: tomatoes,
                itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters));
            Assert.Equal(expected, item.RottenTomatoesScore);
        }
        Assert.Equal(1, omdb.Routine);
        Assert.Equal(1, tomatoes.Calls);
    }

    private sealed class RoutineCountingOmdb : IOmdbClient
    {
        public int Routine;
        public int Forced;
        public int? SavedCritic;
        public DateTimeOffset? SavedAtUtc;

        public Task<OmdbItem?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            if (forceRefresh) Interlocked.Increment(ref Forced);
            return Task.FromResult<OmdbItem?>(new OmdbItem { Response = "True", ImdbRating = "7.2" });
        }

        public Task<ProviderRefreshResult<OmdbItem?>> RefreshByImdbIdAsync(string imdbId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Routine);
            return Task.FromResult(new ProviderRefreshResult<OmdbItem?>(new OmdbItem
            {
                Response = "True", ImdbRating = "7.2", SavedAtUtc = SavedAtUtc,
                Ratings = SavedCritic is { } critic ? [new() { Source = "Rotten Tomatoes", Value = $"{critic}%" }] : []
            }, true));
        }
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
