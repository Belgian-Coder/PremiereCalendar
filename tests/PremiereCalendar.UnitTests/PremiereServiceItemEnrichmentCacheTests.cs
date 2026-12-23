using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Fact]
    public async Task ForeignVoteOnlyRevisionPreservesFreshDiscoveryFieldsAcrossCachedFileSessions()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var old = ItemCacheLegacyItem(date, clock) with
        {
            Title = "Old global title", Overview = "Old global overview", PosterUrl = "https://old.example/poster.jpg",
            TmdbScore = 6.5, TmdbVoteCount = 100
        };
        await coordinator.ImportAsync([old], CancellationToken.None);
        var metadataClock = Assert.Single(store.Records.Values).MetadataFetchedUtc;
        var identity = new ItemEnrichmentIdentity(old.MediaType, old.TmdbId);
        var sessionA = await coordinator.CreateSessionAsync(CancellationToken.None);
        await sessionA.PrepareAsync([identity], null, CancellationToken.None);
        var fresh = old with { Title = "Fresh discovery title", Overview = "Fresh discovery overview",
            PosterUrl = "https://fresh.example/poster.jpg", TmdbScore = 7, TmdbVoteCount = 150 };
        var first = await sessionA.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null, null)),
            CancellationToken.None, ratingsInputs: fresh);
        await sessionA.FlushAsync(CancellationToken.None);
        var firstReconciliation = await sessionA.ReconcileAsync([first.Apply(fresh)], true, CancellationToken.None);
        var cachedFile = JsonSerializer.Deserialize<PremiereItem>(JsonSerializer.Serialize(Assert.Single(firstReconciliation.Items)))!;
        clock.Advance(TimeSpan.FromHours(1));
        var sessionB = await coordinator.CreateSessionAsync(CancellationToken.None);
        await sessionB.PrepareAsync([identity], null, CancellationToken.None);
        await sessionB.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null, null)),
            CancellationToken.None, ratingsInputs: old with { TmdbScore = 8, TmdbVoteCount = 200 });
        await sessionB.FlushAsync(CancellationToken.None);
        var sessionC = await coordinator.CreateSessionAsync(CancellationToken.None);
        await sessionC.PrepareAsync([identity], null, CancellationToken.None);

        var final = await sessionC.ReconcileAsync([cachedFile], false, CancellationToken.None);

        var item = Assert.Single(final.Items);
        Assert.Empty(final.DirtyMedia);
        Assert.Equal("Fresh discovery title", item.Title);
        Assert.Equal("Fresh discovery overview", item.Overview);
        Assert.Equal("https://fresh.example/poster.jpg", item.PosterUrl);
        Assert.Equal(8, item.TmdbScore);
        Assert.Equal(200, item.TmdbVoteCount);
        Assert.Equal(metadataClock, item.EnrichmentVersion?.MetadataFetchedUtc);
        Assert.True(item.EnrichmentVersion?.MetadataRevision > cachedFile.EnrichmentVersion?.MetadataRevision);
        Assert.Equal("Old global title", JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!)?.Title);
    }

    [Fact]
    public async Task MaintenanceMergesDifferentScoreDeltasAcrossOccurrencesAndHidesUnknownUiClock()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var first = ItemCacheLegacyItem(date, clock) with
        {
            CanonicalId = PremiereIdentity.SeriesEpisodeCanonicalId(901, date, 1, 1), MediaType = PremiereMediaType.Series,
            Type = PremiereItemType.SeriesEpisode, ImdbScore = null, SeasonNumber = 1, EpisodeNumber = 1
        };
        var second = first with { CanonicalId = PremiereIdentity.SeriesEpisodeCanonicalId(901, date.AddDays(7), 1, 2), PremiereDate = date.AddDays(7), EpisodeNumber = 2 };
        await coordinator.ImportAsync([first, second], CancellationToken.None);
        var metadataClock = Assert.Single(store.Records.Values).MetadataFetchedUtc;

        await coordinator.SynchronizeMaintainedProjectionAsync([first, second],
            [first with { ImdbScore = 8.8 }, second with { MetacriticScore = 88 }], CalendarCacheMaintenanceKind.Scores, CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!);
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(record.RatingsJson!);
        Assert.Equal(8.8, ratings?.ImdbScore);
        Assert.Equal(88, ratings?.MetacriticScore);
        Assert.Equal(DateTimeOffset.MinValue, record.RatingsFetchedUtc);
        Assert.False(ratings?.FreshnessVerified);
        var snapshot = new ItemEnrichmentSnapshot(record, metadata, ratings);
        Assert.Equal(metadataClock, snapshot.Apply(first).LastUpdatedUtc);
        Assert.Equal(metadataClock, snapshot.Rebase(first, metadataChanged: true).LastUpdatedUtc);
    }

    [Fact]
    public async Task FillingMissingScoresAfterASourceChangeKeepsTheScoresThatWereThere()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var coordinator = ItemCacheCoordinator(store, clock, settings);
        var original = ItemCacheLegacyItem(date, clock) with { ImdbScore = null, RottenTomatoesScore = 80 };
        await coordinator.ImportAsync([original], CancellationToken.None);
        var oldPartition = Assert.Single(store.Records.Keys).Partition;
        settings.Settings.Sources.Tvmaze.Enabled = !settings.Settings.Sources.Tvmaze.Enabled;

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [original with { ImdbScore = 8.1 }],
            CalendarCacheMaintenanceKind.Scores, CancellationToken.None);

        var record = Assert.Single(store.Records, pair => pair.Key.Partition != oldPartition).Value;
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(record.RatingsJson!)!;
        Assert.Equal((8.1, 80), (ratings.ImdbScore, ratings.RottenTomatoesScore));
        Assert.False(ratings.FreshnessVerified);
    }

    [Fact]
    public async Task RepairingIdsAfterASourceChangeDoesNotStoreAHollowTitle()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var coordinator = ItemCacheCoordinator(store, clock, settings);
        var original = ItemCacheLegacyItem(date, clock);
        await coordinator.ImportAsync([original], CancellationToken.None);
        var oldPartition = Assert.Single(store.Records.Keys).Partition;
        settings.Settings.Sources.Tvmaze.Enabled = !settings.Settings.Sources.Tvmaze.Enabled;

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [original with { TvdbId = 92 }],
            CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var record = Assert.Single(store.Records, pair => pair.Key.Partition != oldPartition).Value;
        Assert.Null(record.MetadataJson);
        Assert.Null(record.RatingsJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddingAnImdbIdKeepsTheRottenTomatoesScores(bool tracked)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var original = ItemCacheLegacyItem(date, clock) with
            { ImdbId = null, ImdbScore = null, WikidataId = "Q901", RottenTomatoesScore = 83, RottenTomatoesAudienceScore = 72 };
        await coordinator.ImportAsync([original], CancellationToken.None);
        if (tracked)
        {
            var pair = Assert.Single(store.Records);
            var stored = JsonSerializer.Deserialize<ItemEnrichmentRatings>(pair.Value.RatingsJson!)! with
            {
                ProviderFreshnessTracked = true, TomatoesFetchedUtc = clock.GetUtcNow(),
                TomatoesValues = new(RottenTomatoesScore: 83, RottenTomatoesAudienceScore: 72)
            };
            store.Records[pair.Key] = pair.Value with { RatingsJson = JsonSerializer.Serialize(stored) };
        }

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [original with { ImdbId = "tt0000901" }],
            CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(Assert.Single(store.Records.Values).RatingsJson!)!;
        Assert.Equal(("tt0000901", 83, 72), (ratings.ImdbId, ratings.RottenTomatoesScore, ratings.RottenTomatoesAudienceScore));
        Assert.False(ratings.FreshnessVerified);
        Assert.Equal(tracked ? 83 : null, ratings.TomatoesValues?.RottenTomatoesScore);
        Assert.Equal(tracked, ratings.TomatoesFetchedUtc is not null);
    }

    [Fact]
    public async Task MaintenanceKeepsRatingsAndIdsSavedSinceTheWeekWasWritten()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        // The row already has what another week stored; this week's copy still lacks it.
        await coordinator.ImportAsync([ItemCacheLegacyItem(date, clock) with { ImdbScore = 8.5, TvdbId = 200 }], CancellationToken.None);
        var week = ItemCacheLegacyItem(date, clock) with { ImdbScore = null };
        var pair = Assert.Single(store.Records);
        var stored = JsonSerializer.Deserialize<ItemEnrichmentRatings>(pair.Value.RatingsJson!)! with { ProviderFreshnessTracked = true };
        store.Records[pair.Key] = pair.Value with { RatingsJson = JsonSerializer.Serialize(stored) };

        await coordinator.SynchronizeMaintainedProjectionAsync([week], [week with { ImdbScore = 7.1 }],
            CalendarCacheMaintenanceKind.Scores, CancellationToken.None);
        await coordinator.SynchronizeMaintainedProjectionAsync([week], [week with { TvdbId = 100 }],
            CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        Assert.Equal(8.5, JsonSerializer.Deserialize<ItemEnrichmentRatings>(record.RatingsJson!)!.ImdbScore);
        Assert.Equal(200, JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!)!.TvdbId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceRetriesUnrelatedRevisionRaceButPreservesAChangedTargetField(bool targetChanged)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var original = ItemCacheLegacyItem(date, clock) with { ImdbId = null, ImdbScore = null };
        await coordinator.ImportAsync([original], CancellationToken.None);
        var before = Assert.Single(store.Records.Values);
        store.BeforeWrite = () =>
        {
            var pair = Assert.Single(store.Records);
            var concurrent = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(pair.Value.MetadataJson!)! with
            {
                Title = "Concurrent title", PosterUrl = "https://concurrent.example/poster.jpg",
                ImdbId = targetChanged ? "tt0000999" : null,
                ImdbUrl = targetChanged ? "https://www.imdb.com/title/tt0000999/" : null
            };
            store.Records[pair.Key] = pair.Value with { MetadataJson = JsonSerializer.Serialize(concurrent), MetadataRevision = pair.Value.MetadataRevision + 1 };
        };
        var published = original with { ImdbId = "tt0000901", ImdbUrl = "https://www.imdb.com/title/tt0000901/" };

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [published], CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!);
        Assert.Equal("Concurrent title", metadata?.Title);
        Assert.Equal("https://concurrent.example/poster.jpg", metadata?.PosterUrl);
        Assert.Equal(targetChanged ? "tt0000999" : "tt0000901", metadata?.ImdbId);
        Assert.Equal(targetChanged ? "https://www.imdb.com/title/tt0000999/" : published.ImdbUrl, metadata?.ImdbUrl);
        Assert.Equal(before.MetadataFetchedUtc, record.MetadataFetchedUtc);
        Assert.Equal(before.RatingsFetchedUtc, record.RatingsFetchedUtc);
    }

    [Fact]
    public async Task ExternalIdMaintenanceThatAddsAWikidataIdKeepsTheRatings()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var original = ItemCacheLegacyItem(date, clock) with { WikidataId = null, ImdbScore = 7.4, MetacriticScore = 61 };
        await coordinator.ImportAsync([original], CancellationToken.None);

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [original with { WikidataId = "Q901" }],
            CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(record.RatingsJson!)!;
        Assert.Equal("Q901", JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!)!.WikidataId);
        Assert.Equal((7.4, 61, "Q901"), (ratings.ImdbScore, ratings.MetacriticScore, ratings.WikidataId));
    }

    [Fact]
    public async Task ExternalIdMaintenancePreservesCurrentMetadataAndClearsOldIdentityRatings()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var original = ItemCacheLegacyItem(date, clock) with { PosterUrl = "https://old.example/poster.jpg" };
        await coordinator.ImportAsync([original], CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1));
        var pair = Assert.Single(store.Records);
        var currentMetadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(pair.Value.MetadataJson!)! with
            { Title = "Current database title", PosterUrl = "https://current.example/poster.jpg" };
        store.Records[pair.Key] = pair.Value with { MetadataJson = JsonSerializer.Serialize(currentMetadata),
            MetadataFetchedUtc = clock.GetUtcNow(), MetadataRevision = pair.Value.MetadataRevision + 1 };
        var published = original with { ImdbId = "tt0000902", ImdbUrl = "https://www.imdb.com/title/tt0000902/", TvdbId = 92 };

        await coordinator.SynchronizeMaintainedProjectionAsync([original], [published], CalendarCacheMaintenanceKind.ExternalIds, CancellationToken.None);

        var updated = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(updated.MetadataJson!);
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(updated.RatingsJson!);
        Assert.Equal("Current database title", metadata?.Title);
        Assert.Equal("https://current.example/poster.jpg", metadata?.PosterUrl);
        Assert.Equal("tt0000902", metadata?.ImdbId);
        Assert.Equal(92, metadata?.TvdbId);
        Assert.Equal(clock.GetUtcNow(), updated.MetadataFetchedUtc);
        Assert.Equal(pair.Value.RatingsFetchedUtc, updated.RatingsFetchedUtc);
        Assert.Null(ratings?.ImdbScore);
        Assert.Equal("tt0000902", ratings?.ImdbId);
        Assert.False(ratings?.FreshnessVerified);
    }

    [Fact]
    public async Task FailedRatingsPreserveGoodScoresAndRetryOnlyAfterSeparateCooldown()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var cache = new FakeCalendarCache();
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromHours(25));
        var failed = new FakeOmdbClient { ThrowOnGet = true };
        for (var visit = 0; visit < 2; visit++)
        {
            var result = Assert.Single(await CreateService(new FakeTmdbClient(), omdb: failed, calendarCache: cache, itemEnrichmentCache: coordinator)
                .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));
            Assert.Equal(7.1, result.ImdbScore);
        }
        Assert.Single(failed.Calls);
        clock.Advance(TimeSpan.FromMinutes(6));
        await CreateService(new FakeTmdbClient(), omdb: failed, calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        Assert.Equal(2, failed.Calls.Count);
        Assert.Equal(before.RatingsFetchedUtc, Assert.Single(store.Records.Values).RatingsFetchedUtc);
        Assert.Equal(before.RatingsJson, Assert.Single(store.Records.Values).RatingsJson);
    }

    [Fact]
    public async Task ColdOptionalMetadataFailureKeepsDiscoveryCompleteAndRetriesOnlyAfterCooldown()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var tmdb = ItemCacheMovie(date);
        var watchmode = new FakeWatchmodeClient { SourcesOutcomeSuccessful = false };
        var cache = new FakeCalendarCache();
        var omdb = ItemCacheOmdb("7.1");
        var updates = new List<PremiereLoadProgress>();
        await foreach (var update in CreateService(tmdb, omdb: omdb, watchmode: watchmode, calendarCache: cache, itemEnrichmentCache: coordinator)
            .StreamCoreAsync(date, date, filters: new CalendarFilters { ShowSeries = false }, cancellationToken: TestContext.Current.CancellationToken)) updates.Add(update);

        Assert.False(Assert.Single(updates, update => update.IsFinal).HasSourceErrors);
        Assert.Equal(112, Assert.Single(updates.Last().Items).RuntimeMinutes);
        Assert.Single(cache.SetCalls);
        Assert.Equal(clock.GetUtcNow(), Assert.Single(store.Records.Values).MetadataFetchedUtc);
        var coreMetadataClock = Assert.Single(store.Records.Values).MetadataFetchedUtc;
        Assert.Single(tmdb.MovieDetailCalls);
        Assert.Single(watchmode.SourceCalls);
        await CreateService(tmdb, omdb: omdb, watchmode: watchmode, calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        Assert.Single(tmdb.MovieDetailCalls);
        Assert.Single(watchmode.SourceCalls);
        clock.Advance(TimeSpan.FromMinutes(6));
        var retried = await CreateService(tmdb, omdb: omdb, watchmode: watchmode, calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        Assert.Single(retried);
        Assert.Single(tmdb.MovieDetailCalls);
        Assert.Equal(2, watchmode.SourceCalls.Count);
        Assert.Single(tmdb.MovieCalls);
        Assert.Equal(coreMetadataClock, Assert.Single(store.Records.Values).MetadataFetchedUtc);
    }

    [Fact]
    public async Task OptionalFailureAcceptsMatchingNewIdentityMetadataAndRatingsTogether()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("8.0"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromDays(8));
        var tmdb = ItemCacheMovie(date.AddDays(7));
        tmdb.MovieDetailsById[901] = tmdb.MovieDetailsById[901] with { ExternalIds = new TmdbExternalIds { ImdbId = "tt0000902" } };
        var omdb = new FakeOmdbClient();
        omdb.ItemsByImdbId["tt0000902"] = new OmdbItem { Response = "True", ImdbRating = "9.5" };

        var result = Assert.Single(await CreateService(tmdb, omdb: omdb,
            watchmode: new FakeWatchmodeClient { SourcesOutcomeSuccessful = false }, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal("tt0000902", result.ImdbId);
        Assert.Equal(9.5, result.ImdbScore);
        Assert.Equal("tt0000902", Assert.Single(omdb.Calls));
        var after = Assert.Single(store.Records.Values);
        Assert.Equal("tt0000902", JsonSerializer.Deserialize<ItemEnrichmentMetadata>(after.MetadataJson!)?.ImdbId);
        Assert.Equal("tt0000902", JsonSerializer.Deserialize<ItemEnrichmentRatings>(after.RatingsJson!)?.ImdbId);
        Assert.Equal(clock.GetUtcNow(), after.MetadataFetchedUtc);
        Assert.Equal(clock.GetUtcNow(), after.RatingsFetchedUtc);
    }

    [Fact]
    public async Task PendingLegacySeedThenObservationWritesMatchingJsonAndColumnClocks()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var item = ItemCacheLegacyItem(date, clock) with { TmdbScore = 6.5, TmdbVoteCount = 100 };
        var identity = new ItemEnrichmentIdentity(item.MediaType, item.TmdbId);
        var session = await coordinator.CreateSessionAsync(CancellationToken.None);
        await session.PrepareAsync([identity], [item], CancellationToken.None);
        await session.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null, null)),
            CancellationToken.None, ratingsInputs: item with { TmdbScore = 9.2, TmdbVoteCount = 250 });
        await session.FlushAsync(CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!);
        Assert.Equal(clock.GetUtcNow(), metadata?.TmdbVotes?.TmdbObservedUtc);
        Assert.Equal(metadata?.TmdbVotes?.TmdbObservedUtc, record.TmdbObservedUtc);
        Assert.Equal(9.2, metadata?.TmdbVotes?.TmdbScore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionalTvmazeFailurePreservesFieldsAndClockWhileVerifiedAbsenceCanRefresh(bool fail)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        FakeTmdbClient Tmdb()
        {
            var client = new FakeTmdbClient { TvItems = [new TmdbTvDiscoverItem { Id = 901, Name = "Optional TVmaze", FirstAirDate = date.ToString("yyyy-MM-dd") }] };
            client.TvDetailsById[901] = new TmdbDetailsWithExtras { Id = 901, ExternalIds = new TmdbExternalIds { ImdbId = "tt0000901" } };
            client.SeasonOneEpisodeOneDatesById[901] = date;
            return client;
        }
        var healthy = new FakeTvmazeClient { LookupResult = new TvmazeShow
        {
            Id = 91, Network = new TvmazeChannel { Name = "Previous network" }, AverageRuntime = 47,
            OfficialSite = "https://previous.example/", Url = "https://www.tvmaze.com/shows/91/optional",
            Image = new TvmazeImage { Original = "https://previous.example/poster.jpg" }
        } };
        await CreateService(Tmdb(), tvmaze: healthy, omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowMovies = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromDays(8));

        var result = Assert.Single(await CreateService(Tmdb(), tvmaze: new FakeTvmazeClient { ThrowOnLookup = fail, ThrowOnSearch = fail },
            omdb: ItemCacheOmdb("8.4"), itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, CancellationToken.None,
            filters: new CalendarFilters { ShowMovies = false }));

        var after = Assert.Single(store.Records.Values);
        Assert.Equal(clock.GetUtcNow(), after.MetadataFetchedUtc);
        if (fail)
        {
            Assert.Equal("Previous network", result.NetworkName);
            Assert.Equal(47, result.RuntimeMinutes);
            Assert.Equal("https://previous.example/", result.OfficialSiteUrl);
            Assert.Equal("https://previous.example/poster.jpg", result.PosterUrl);
            Assert.Contains("Previous network", result.SourceNames);
            Assert.False(JsonSerializer.Deserialize<ItemEnrichmentMetadata>(after.MetadataJson!)?.OptionalMetadataComplete);
            Assert.Equal(JsonSerializer.Deserialize<ItemEnrichmentMetadata>(before.MetadataJson!)?.TvmazeFetchedUtc,
                JsonSerializer.Deserialize<ItemEnrichmentMetadata>(after.MetadataJson!)?.TvmazeFetchedUtc);
            Assert.Equal(before.MetadataFetchedUtc, result.LastUpdatedUtc);
            clock.Advance(TimeSpan.FromMinutes(6));
            var retryTmdb = Tmdb();
            var retried = Assert.Single(await CreateService(retryTmdb, tvmaze: new FakeTvmazeClient { LookupResult = new TvmazeShow
                { Id = 91, Network = new TvmazeChannel { Name = "Recovered network" }, AverageRuntime = 52 } },
                omdb: ItemCacheOmdb("8.4"), itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, CancellationToken.None,
                filters: new CalendarFilters { ShowMovies = false }));
            Assert.Empty(retryTmdb.TvDetailCalls);
            Assert.Equal("Recovered network", retried.NetworkName);
            Assert.Equal(52, retried.RuntimeMinutes);
            Assert.Equal(after.MetadataFetchedUtc, Assert.Single(store.Records.Values).MetadataFetchedUtc);
        }
        else Assert.Null(result.NetworkName);
    }

    [Fact]
    public async Task OptionalWatchmodeFailurePreservesAvailabilityAndAcceptsIndependentMetadataCorrections()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var watchmode = new FakeWatchmodeClient { Sources = [new PremiereSource { Name = "Prior streaming", Kind = "flatrate", Id = 91 }] };
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), watchmode: watchmode, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromDays(8));
        var tmdb = ItemCacheMovie(date.AddDays(7));
        tmdb.MovieDetailsById[901] = tmdb.MovieDetailsById[901] with { Runtime = 144 };

        var result = Assert.Single(await CreateService(tmdb, omdb: ItemCacheOmdb("8.4"),
            watchmode: new FakeWatchmodeClient { ThrowOnSources = true }, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Contains("Prior streaming", result.SourceNames);
        Assert.Equal(144, result.RuntimeMinutes);
        Assert.Equal(clock.GetUtcNow(), Assert.Single(store.Records.Values).MetadataFetchedUtc);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!);
        Assert.False(metadata?.AvailabilityComplete);
        Assert.Equal(144, metadata?.RuntimeMinutes);
        Assert.Equal(JsonSerializer.Deserialize<ItemEnrichmentMetadata>(before.MetadataJson!)?.AvailabilityFetchedUtc, metadata?.AvailabilityFetchedUtc);
        Assert.Equal(before.MetadataFetchedUtc, result.LastUpdatedUtc);
    }

    [Fact]
    public async Task ExternalFirstGlobalMetadataHasTheSameAvailabilityCoverageAsTmdbDiscovery()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var tmdb = new FakeTmdbClient();
        tmdb.MovieDetailsById[901] = ItemCacheMovie(date).MovieDetailsById[901];
        var watchmode = new FakeWatchmodeClient { Sources = [new PremiereSource { Name = "Uniform streaming", Kind = "flatrate", Id = 91 }] };
        var external = new FakeDiscoveryProvider { Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Cached movie", 901, "tt0000901", null, "External schedule")] };
        await CreateService(tmdb, omdb: ItemCacheOmdb("7.1"), watchmode: watchmode, discoveryProviders: [external], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var reusedWatchmode = new FakeWatchmodeClient();

        var result = Assert.Single(await CreateService(ItemCacheMovie(date.AddDays(7)), watchmode: reusedWatchmode, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Single(watchmode.SourceCalls);
        Assert.Empty(reusedWatchmode.SourceCalls);
        Assert.Contains("Uniform streaming", result.SourceNames);
        Assert.True(JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!)?.AvailabilityComplete);
    }

    [Fact]
    public async Task InvalidationAfterSuccessfulBatchFlushPreventsCompleteWeekPublication()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var cache = new FakeCalendarCache();
        var service = CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache, itemEnrichmentCache: ItemCacheCoordinator(store, clock));
        PremiereLoadProgress? final = null;
        var invalidated = false;
        await foreach (var update in service.StreamCoreAsync(date, date, filters: new CalendarFilters { ShowSeries = false }, cancellationToken: TestContext.Current.CancellationToken))
        {
            if (!invalidated && !update.IsFinal && update.Items.Any(item => item.RuntimeMinutes == 112))
            {
                invalidated = true;
                clock.Advance(TimeSpan.FromMinutes(1));
                await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None);
            }
            if (update.IsFinal) final = update;
        }
        Assert.True(invalidated);
        Assert.True(final?.HasSourceErrors);
        Assert.Empty(cache.SetCalls);
    }

    [Fact]
    public async Task InvalidatedCompleteWeekRediscoveryRemovesMovedItemsAndBypassesDiscoveryCache()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var cache = new FakeCalendarCache();
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        clock.Advance(TimeSpan.FromHours(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None);
        var tmdb = new FakeTmdbClient();

        var result = await CreateService(tmdb, calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });

        Assert.Empty(result);
        Assert.True(Assert.Single(tmdb.MovieCalls).ForceRefresh);
        Assert.Empty(cache.SetCalls.Last().Items);
    }

    [Fact]
    public async Task CompleteWeekReadOverlaysNewerAcceptedMetadataAndRatingsWithoutHttp()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var cache = new FakeCalendarCache();
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        clock.Advance(TimeSpan.FromHours(1));
        var pair = Assert.Single(store.Records);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(pair.Value.MetadataJson!)! with { RuntimeMinutes = 144 };
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(pair.Value.RatingsJson!)! with { ImdbScore = 8.8 };
        store.Records[pair.Key] = pair.Value with { MetadataJson = JsonSerializer.Serialize(metadata), RatingsJson = JsonSerializer.Serialize(ratings),
            MetadataFetchedUtc = clock.GetUtcNow(), RatingsFetchedUtc = clock.GetUtcNow(), MetadataRevision = pair.Value.MetadataRevision + 1 };
        var tmdb = new FakeTmdbClient();

        var result = Assert.Single(await CreateService(tmdb, calendarCache: cache, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal(144, result.RuntimeMinutes);
        Assert.Equal(8.8, result.ImdbScore);
        Assert.Empty(tmdb.MovieCalls);
        Assert.Empty(tmdb.MovieDetailCalls);
    }

    [Fact]
    public async Task OlderSameGenerationRefreshRebasesToAcceptedNewerMetadataBeforePublication()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var item = ItemCacheLegacyItem(date, clock);
        await coordinator.ImportAsync([item], CancellationToken.None);
        var identity = new ItemEnrichmentIdentity(item.MediaType, item.TmdbId);
        clock.Advance(TimeSpan.FromHours(1));
        var older = await coordinator.CreateSessionAsync(CancellationToken.None);
        await older.PrepareAsync([identity], null, CancellationToken.None);
        var oldResult = await older.GetAsync(identity, true, (previous, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(previous.Metadata! with { RuntimeMinutes = 111 }, null)), CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1));
        var newer = await coordinator.CreateSessionAsync(CancellationToken.None);
        await newer.PrepareAsync([identity], null, CancellationToken.None);
        await newer.GetAsync(identity, true, (previous, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(previous.Metadata! with { RuntimeMinutes = 222 }, null)), CancellationToken.None);
        await newer.FlushAsync(CancellationToken.None);
        await older.FlushAsync(CancellationToken.None);

        var final = await older.ReconcileAsync([oldResult.Apply(item)], true, CancellationToken.None);

        Assert.Empty(final.DirtyMedia);
        Assert.Equal(222, Assert.Single(final.Items).RuntimeMinutes);
        Assert.Equal(222, JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!)?.RuntimeMinutes);
    }

    [Fact]
    public async Task OlderVoteObservationCannotRegressNewerSameClockMetadata()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var item = ItemCacheLegacyItem(date, clock) with { TmdbScore = 6.5, TmdbVoteCount = 100 };
        await coordinator.ImportAsync([item], CancellationToken.None);
        var identity = new ItemEnrichmentIdentity(item.MediaType, item.TmdbId);
        var originalClock = Assert.Single(store.Records.Values).MetadataFetchedUtc;
        clock.Advance(TimeSpan.FromHours(1));
        var older = await coordinator.CreateSessionAsync(CancellationToken.None);
        await older.PrepareAsync([identity], null, CancellationToken.None);
        var oldResult = await older.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null, null)),
            CancellationToken.None, ratingsInputs: item with { TmdbScore = 7, TmdbVoteCount = 150 });
        clock.Advance(TimeSpan.FromHours(1));
        var newer = await coordinator.CreateSessionAsync(CancellationToken.None);
        await newer.PrepareAsync([identity], null, CancellationToken.None);
        await newer.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null, null)),
            CancellationToken.None, ratingsInputs: item with { TmdbScore = 8, TmdbVoteCount = 200 });
        await newer.FlushAsync(CancellationToken.None);
        await older.FlushAsync(CancellationToken.None);

        var final = await older.ReconcileAsync([oldResult.Apply(item)], true, CancellationToken.None);
        var accepted = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!);
        Assert.Equal(8, accepted?.TmdbVotes?.TmdbScore);
        Assert.Equal(200, accepted?.TmdbVotes?.TmdbVoteCount);
        Assert.Equal(clock.GetUtcNow(), accepted?.TmdbVotes?.TmdbObservedUtc);
        Assert.Equal(originalClock, Assert.Single(store.Records.Values).MetadataFetchedUtc);
        Assert.Equal(8, Assert.Single(final.Items).TmdbScore);
    }

    [Fact]
    public async Task GlobalItemCacheReusesMetadataAcrossWeeksCriteriaAndCoordinatorRestart()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var omdb = ItemCacheOmdb("7.1");
        var firstTmdb = ItemCacheMovie(date);
        var first = Assert.Single(await CreateService(firstTmdb, omdb: omdb,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock)).GetPremieresAsync(date, date,
            CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));
        var originalRecord = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromHours(4));
        var secondTmdb = ItemCacheMovie(date.AddDays(8));
        var second = Assert.Single(await CreateService(secondTmdb, omdb: omdb,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock)).GetPremieresAsync(date.AddDays(8), date.AddDays(8),
            CancellationToken.None, filters: new CalendarFilters { ShowSeries = false, MovieFilters = { OriginalLanguages = ["en"] } }));

        Assert.Single(firstTmdb.MovieDetailCalls);
        Assert.Empty(secondTmdb.MovieDetailCalls);
        Assert.Single(omdb.Calls);
        Assert.Equal(first.RuntimeMinutes, second.RuntimeMinutes);
        Assert.Equal(first.ImdbScore, second.ImdbScore);
        Assert.Equal(date.AddDays(8), second.PremiereDate);
        Assert.Equal(second.PremiereDate, second.DateSemantics?.ChosenDate);
        Assert.Equal(originalRecord.MetadataFetchedUtc, Assert.Single(store.Records.Values).MetadataFetchedUtc);
        Assert.Equal(originalRecord.RatingsFetchedUtc, Assert.Single(store.Records.Values).RatingsFetchedUtc);
        Assert.Equal(clock.GetUtcNow(), Assert.Single(store.Records.Values).LastSeenUtc);
    }

    [Fact]
    public async Task GlobalItemCacheRefreshesOnlyScoresAfterTwentyFourHours()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var omdb = ItemCacheOmdb("7.1");
        var artwork = new RecordingArtworkProvider();
        await CreateService(ItemCacheMovie(date), omdb: omdb, artworkProviders: [artwork], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var original = Assert.Single(store.Records.Values);
        var artCalls = artwork.Calls.Count;
        clock.Advance(TimeSpan.FromHours(25));
        omdb.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True", ImdbRating = "8.4", Poster = "https://changed.example/new.jpg", Plot = "Ratings must not change metadata" };
        var tmdb = ItemCacheMovie(date.AddDays(7));

        var result = Assert.Single(await CreateService(tmdb, omdb: omdb, artworkProviders: [artwork], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Empty(tmdb.MovieDetailCalls);
        Assert.Equal(artCalls, artwork.Calls.Count);
        Assert.Equal(2, omdb.Calls.Count);
        Assert.Equal(8.4, result.ImdbScore);
        Assert.DoesNotContain("Ratings must not", result.Overview ?? "");
        var refreshed = Assert.Single(store.Records.Values);
        Assert.Equal(original.MetadataFetchedUtc, refreshed.MetadataFetchedUtc);
        Assert.Equal(clock.GetUtcNow(), refreshed.RatingsFetchedUtc);
    }

    [Fact]
    public async Task InvalidatedMetadataBypassesOnlyMetadataAndKeepsRatingsSuccessClock()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var omdb = ItemCacheOmdb("7.1");
        await CreateService(ItemCacheMovie(date), omdb: omdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromHours(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None);
        var tmdb = ItemCacheMovie(date.AddDays(1));
        tmdb.MovieDetailsById[901] = tmdb.MovieDetailsById[901] with { Runtime = 144 };

        var result = Assert.Single(await CreateService(tmdb, omdb: omdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(1), date.AddDays(1), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.True(Assert.Single(tmdb.MovieDetailCalls).ForceRefresh);
        Assert.Single(omdb.Calls);
        Assert.Equal(144, result.RuntimeMinutes);
        Assert.Equal(before.RatingsFetchedUtc, Assert.Single(store.Records.Values).RatingsFetchedUtc);
        Assert.Equal(clock.GetUtcNow(), Assert.Single(store.Records.Values).MetadataFetchedUtc);
    }

    [Fact]
    public async Task FailedMetadataAndRatingsKeepLastGoodPayloadsAndSuccessClocks()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromDays(8));
        var failedTmdb = new FakeTmdbClient
        {
            MovieItems = [new TmdbMovieDiscoverItem { Id = 901, Title = "Cached movie", ReleaseDate = date.AddDays(9).ToString("yyyy-MM-dd") }],
            MovieDetailExceptions = { [901] = new ExternalApiException("Provider unavailable") }
        };
        var result = Assert.Single(await CreateService(failedTmdb, omdb: new FakeOmdbClient { ThrowOnGet = true }, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(9), date.AddDays(9), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal(112, result.RuntimeMinutes);
        Assert.Equal(7.1, result.ImdbScore);
        var after = Assert.Single(store.Records.Values);
        Assert.Equal(before.MetadataJson, after.MetadataJson);
        Assert.Equal(before.RatingsJson, after.RatingsJson);
        Assert.Equal(before.MetadataFetchedUtc, after.MetadataFetchedUtc);
        Assert.Equal(before.RatingsFetchedUtc, after.RatingsFetchedUtc);
    }

    [Fact]
    public async Task GlobalItemCacheNeverCopiesEpisodeIdentityOrOldScheduleProvenance()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var firstTmdb = new FakeTmdbClient();
        firstTmdb.TvDetailsById[901] = new TmdbDetailsWithExtras { Id = 901, EpisodeRunTime = [45], ExternalIds = new TmdbExternalIds { ImdbId = "tt0000901" } };
        var firstFeed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Series, date, "Cached show", 901, "tt0000901", null, "Old schedule")
                { SeasonNumber = 2, EpisodeNumber = 3, EpisodeTitle = "Old episode", ExternalProviderId = "old-id", ExternalUrl = "https://old.example/episode" }]
        };
        var filters = new CalendarFilters { ShowMovies = false, SeriesFilters = { SeriesDateMode = SeriesDateMode.AllEpisodes } };
        await CreateService(firstTmdb, omdb: ItemCacheOmdb("7.1"), discoveryProviders: [firstFeed], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: filters);
        var tmdb = new FakeTmdbClient();
        var newFeed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Series, date.AddDays(7), "Cached show", 901, "tt0000901", null, "New schedule")]
        };

        var result = Assert.Single(await CreateService(tmdb, omdb: ItemCacheOmdb("7.1"), discoveryProviders: [newFeed], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: filters));

        Assert.Empty(tmdb.TvDetailCalls);
        Assert.Equal(PremiereIdentity.SeriesEpisodeCanonicalId(901, date.AddDays(7), null, null), result.CanonicalId);
        Assert.Null(result.SeasonNumber);
        Assert.Null(result.EpisodeNumber);
        Assert.Null(result.EpisodeTitle);
        Assert.DoesNotContain(result.Sources, source => source.Name == "Old schedule");
        Assert.DoesNotContain(result.MergeContributions, source => source.Source == "Old schedule");
        Assert.Contains(result.Sources, source => source.Name == "New schedule");
        Assert.Equal(date.AddDays(7), result.PremiereDate);
    }

    [Fact]
    public async Task GlobalItemCacheReusesCanonicalDebutDateButInvalidationRevalidatesIt()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var item = new TmdbTvDiscoverItem { Id = 901, Name = "First debut", FirstAirDate = date.ToString("yyyy-MM-dd") };
        var firstTmdb = new FakeTmdbClient { TvItems = [item] };
        firstTmdb.SeasonOneEpisodeOneDatesById[901] = date;
        await CreateService(firstTmdb, omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowMovies = false });
        var secondTmdb = new FakeTmdbClient { TvItems = [item with { FirstAirDate = date.AddDays(1).ToString("yyyy-MM-dd") }] };
        var reused = Assert.Single(await CreateService(secondTmdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date.AddDays(2), CancellationToken.None, filters: new CalendarFilters { ShowMovies = false }));
        Assert.Empty(secondTmdb.TvSeasonDetailCalls);
        Assert.Equal(date, reused.PremiereDate);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Series, [901], clock.GetUtcNow(), CancellationToken.None);
        secondTmdb.SeasonOneEpisodeOneDatesById[901] = date.AddYears(-3);

        var removed = await CreateService(secondTmdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date.AddDays(2), CancellationToken.None, filters: new CalendarFilters { ShowMovies = false });

        Assert.Empty(removed);
        Assert.True(Assert.Single(secondTmdb.TvSeasonDetailCalls).ForceRefresh);
    }

    [Fact]
    public async Task RepeatedDiscoveryCohortsAndExternalTmdbResolutionShareOneEnrichment()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var tmdb = ItemCacheMovie(date, duplicate: true);
        tmdb.FindResults[(PremiereMediaType.Movie, "imdb_id", "tt0000901")] = 901;
        var external = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Cached movie", null, "tt0000901", null, "External schedule")]
        };
        var omdb = ItemCacheOmdb("7.1");

        var result = Assert.Single(await CreateService(tmdb, omdb: omdb, discoveryProviders: [external],
            itemEnrichmentCache: ItemCacheCoordinator(store, clock)).GetPremieresAsync(date, date,
            CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Single(tmdb.MovieDetailCalls);
        Assert.Single(omdb.Calls);
        Assert.Single(store.Records);
        Assert.All(store.ReadBatches, batch => Assert.Single(batch));
        Assert.Contains(result.MergeContributions, contribution => contribution.Source == "External schedule");
    }

    [Fact]
    public async Task ConcurrentWeeksShareTheSameConfiguredItemRefresh()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var diagnosticDirectory = Path.Combine(Path.GetTempPath(), "premiere-calendar-flight", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(diagnosticDirectory);
        using var diagnosticStore = new PerformanceDiagnosticStore(new TelemetryOptions(), diagnosticDirectory);
        var telemetry = new PremiereTelemetry(diagnosticStore);
        var coordinator = ItemCacheCoordinator(store, clock, telemetry: telemetry);
        var item = new TmdbMovieDiscoverItem { Id = 901, Title = "Shared flight", ReleaseDate = date.ToString("yyyy-MM-dd") };
        var firstTmdb = new FakeTmdbClient { MovieItems = [item], MovieDetailDelay = TimeSpan.FromMilliseconds(150) };
        var secondTmdb = new FakeTmdbClient { MovieItems = [item with { ReleaseDate = date.AddDays(7).ToString("yyyy-MM-dd") }], MovieDetailDelay = TimeSpan.FromMilliseconds(150) };
        foreach (var tmdb in new[] { firstTmdb, secondTmdb })
            tmdb.MovieDetailsById[901] = new TmdbDetailsWithExtras { Id = 901, Runtime = 112, ExternalIds = new TmdbExternalIds { ImdbId = "tt0000901" } };
        var omdb = ItemCacheOmdb("7.1");

        try
        {
            var loads = await Task.WhenAll(
                CreateService(firstTmdb, omdb: omdb, itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, CancellationToken.None,
                    filters: new CalendarFilters { ShowSeries = false }),
                CreateService(secondTmdb, omdb: omdb, itemEnrichmentCache: coordinator).GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None,
                    filters: new CalendarFilters { ShowSeries = false }));

            Assert.Equal(1, firstTmdb.MovieDetailCalls.Count + secondTmdb.MovieDetailCalls.Count);
            Assert.Single(omdb.Calls);
            Assert.Equal(date, Assert.Single(loads[0]).PremiereDate);
            Assert.Equal(date.AddDays(7), Assert.Single(loads[1]).PremiereDate);
            Assert.Equal(0, coordinator.RetainedCoreProposalCohortCount);
        }
        finally
        {
            telemetry.FlushDiagnostics();
            diagnosticStore.Dispose();
            foreach (var file in Directory.GetFiles(Path.Combine(diagnosticDirectory, "App_Data", "logs", "performance")))
                foreach (var line in File.ReadLines(file))
                    if (line.Contains("\"item_cache.flight\"", StringComparison.Ordinal)) _evidence.WriteLine(line);
            Directory.Delete(diagnosticDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentWeeksShareOptionalProposalBeforeEitherFullWriteIsAccepted()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var directory = Path.Combine(Path.GetTempPath(), "premiere-calendar-proposal-flight", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var diagnostics = new PerformanceDiagnosticStore(new TelemetryOptions(), directory);
        var telemetry = new PremiereTelemetry(diagnostics);
        var coordinator = ItemCacheCoordinator(store, clock, telemetry: telemetry);
        var firstFullWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFullWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullWrites = 0;
        var coreWrites = 0;
        store.BeforeWriteBatch = async (writes, token) =>
        {
            if (writes.Any(write => write.MetadataJson is { } coreJson
                && JsonSerializer.Deserialize<ItemEnrichmentMetadata>(coreJson) is { CoreMetadataOnly: true })
                && Interlocked.Increment(ref coreWrites) == 2)
            {
                // Keep the peer behind its core flush until the first optional
                // producer has ended and reached its still-unaccepted full write.
                await firstFullWrite.Task.WaitAsync(token);
            }
            if (!writes.Any(write => write.MetadataJson is { } json
                && JsonSerializer.Deserialize<ItemEnrichmentMetadata>(json) is { CoreMetadataOnly: false })) return;
            if (Interlocked.Increment(ref fullWrites) == 1)
            {
                firstFullWrite.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
            }
            else secondFullWrite.TrySetResult();
        };
        var item = new TmdbMovieDiscoverItem { Id = 901, Title = "Shared flight", ReleaseDate = date.ToString("yyyy-MM-dd") };
        var firstTmdb = new FakeTmdbClient { MovieItems = [item], MovieDetailDelay = TimeSpan.FromMilliseconds(150) };
        var secondTmdb = new FakeTmdbClient { MovieItems = [item with { ReleaseDate = date.AddDays(7).ToString("yyyy-MM-dd") }], MovieDetailDelay = TimeSpan.FromMilliseconds(150) };
        foreach (var tmdb in new[] { firstTmdb, secondTmdb })
            tmdb.MovieDetailsById[901] = new TmdbDetailsWithExtras
            { Id = 901, Runtime = 112, ExternalIds = new TmdbExternalIds { ImdbId = "tt0000901" } };
        var omdb = ItemCacheOmdb("7.1");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var loads = Task.WhenAll(
            CreateService(firstTmdb, omdb: omdb, itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, budget.Token,
                filters: new CalendarFilters { ShowSeries = false }),
            CreateService(secondTmdb, omdb: omdb, itemEnrichmentCache: coordinator).GetPremieresAsync(date.AddDays(7), date.AddDays(7), budget.Token,
                filters: new CalendarFilters { ShowSeries = false }));
        try
        {
            await firstFullWrite.Task.WaitAsync(budget.Token);
            await secondFullWrite.Task.WaitAsync(budget.Token);
            releaseFirst.TrySetResult();
            var results = await loads.WaitAsync(budget.Token);
            Assert.Equal(1, firstTmdb.MovieDetailCalls.Count + secondTmdb.MovieDetailCalls.Count);
            Assert.Single(omdb.Calls);
            Assert.Equal(date, Assert.Single(results[0]).PremiereDate);
            Assert.Equal(date.AddDays(7), Assert.Single(results[1]).PremiereDate);
            Assert.All(results, result => Assert.Equal(7.1, Assert.Single(result).ImdbScore));
            Assert.Equal(0, coordinator.RetainedCoreProposalCohortCount);
        }
        finally
        {
            firstFullWrite.TrySetResult();
            releaseFirst.TrySetResult();
            try { await loads.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); } catch { }
            telemetry.FlushDiagnostics();
            diagnostics.Dispose();
            foreach (var file in Directory.GetFiles(Path.Combine(directory, "App_Data", "logs", "performance")))
                foreach (var line in File.ReadLines(file))
                    if (line.Contains("\"item_cache.flight\"", StringComparison.Ordinal)) _evidence.WriteLine(line);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SharedCoreProposalLeaseSurvivesIndependentCallerCancellationAndAlwaysReleases()
    {
        var clock = new ItemCacheClock();
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        using var canceledCaller = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = await coordinator.CreateSessionAsync(canceledCaller.Token);
        var second = await coordinator.CreateSessionAsync(budget.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<ItemEnrichmentRefresh> Core(ItemEnrichmentSnapshot _, bool __, bool ___, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new(new ItemEnrichmentMetadata { Title = "Leased core", CoreMetadataOnly = true }, null, RefreshRatingsClock: false);
        }
        try
        {
            await first.PrepareAsync([identity], null, budget.Token);
            await second.PrepareAsync([identity], null, budget.Token);
            var firstRead = first.GetAsync(identity, false, Core, canceledCaller.Token, metadataOnly: true);
            await started.Task.WaitAsync(budget.Token);
            var secondRead = second.GetAsync(identity, false, Core, budget.Token, metadataOnly: true);
            await canceledCaller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead);
            await first.DisposeAsync();
            Assert.Equal(1, coordinator.RetainedCoreProposalCohortCount);
            release.TrySetResult();
            Assert.NotNull((await secondRead.WaitAsync(budget.Token)).Metadata);
            Assert.Equal(1, calls);
        }
        finally
        {
            release.TrySetResult();
            await first.DisposeAsync();
            await second.DisposeAsync();
        }
        Assert.Equal(0, coordinator.RetainedCoreProposalCohortCount);
    }

    [Fact]
    public async Task CoreProposalLeaseReleasesEvenWhenItsPendingCoreFlushFails()
    {
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        var session = await coordinator.CreateSessionAsync(CancellationToken.None);
        try
        {
            await session.PrepareAsync([identity], null, CancellationToken.None);
            await session.GetAsync(identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(
                new ItemEnrichmentMetadata { Title = "Leased core", CoreMetadataOnly = true }, null, RefreshRatingsClock: false)),
                CancellationToken.None, metadataOnly: true);
            store.BeforeWriteBatch = (_, _) => throw new IOException("Fixture core write outage");
            await session.FlushAsync(CancellationToken.None);
            Assert.True(session.HasPendingWrites);
            Assert.Equal(1, coordinator.RetainedCoreProposalCohortCount);
        }
        finally { await session.DisposeAsync(); }
        Assert.Equal(0, coordinator.RetainedCoreProposalCohortCount);
    }

    [Fact]
    public async Task DiscoveryCohortReservesAllItemsWithOneDatabaseRead()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var raw = Enumerable.Range(1, 30).Select(id => new TmdbMovieDiscoverItem
            { Id = id, Title = $"Movie {id}", ReleaseDate = date.ToString("yyyy-MM-dd") }).ToArray();
        var tmdb = new FakeTmdbClient { MovieItems = raw };
        foreach (var item in raw) tmdb.MovieDetailsById[item.Id] = new TmdbDetailsWithExtras { Id = item.Id, Runtime = 90 };

        var items = await CreateService(tmdb, itemEnrichmentCache: ItemCacheCoordinator(store, clock))
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });

        Assert.Equal(30, items.Count);
        Assert.Equal(30, Assert.Single(store.ReservedBatches).Length);
        Assert.Equal(30, tmdb.MovieDetailCalls.Count);
    }

    [Fact]
    public async Task LegacyWeekImportUsesOriginalTimestampWithoutExternalCalls()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var seededAt = clock.GetUtcNow().AddHours(-20);
        var cached = new PremiereItem
        {
            CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Legacy",
            PremiereDate = date, RuntimeMinutes = 112, ImdbId = "tt0000901", ImdbScore = 7.1, LastUpdatedUtc = seededAt
        };
        var tmdb = new FakeTmdbClient();
        var omdb = ItemCacheOmdb("9.9");

        var result = Assert.Single(await CreateService(tmdb, omdb: omdb, calendarCache: new FakeCalendarCache { Items = [cached] },
            itemEnrichmentCache: ItemCacheCoordinator(store, clock)).GetPremieresAsync(date, date, CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false }));

        Assert.Empty(tmdb.MovieCalls);
        Assert.Empty(tmdb.MovieDetailCalls);
        Assert.Empty(omdb.Calls);
        var imported = Assert.Single(store.Records.Values);
        Assert.Equal(seededAt, imported.MetadataFetchedUtc);
        Assert.Equal(seededAt, imported.RatingsFetchedUtc);
        Assert.Equal(7.1, result.ImdbScore);
    }

    [Fact]
    public async Task ConcurrentInvalidationRejectsProviderResultAndNeverPublishesCompleteWeek()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var cache = new FakeCalendarCache();
        store.BeforeWrite = () => store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None).GetAwaiter().GetResult();
        var updates = new List<PremiereLoadProgress>();
        var service = CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock));

        await foreach (var update in service.StreamCoreAsync(date, date, filters: new CalendarFilters { ShowSeries = false }, cancellationToken: TestContext.Current.CancellationToken)) updates.Add(update);

        Assert.True(Assert.Single(updates, update => update.IsFinal).HasSourceErrors);
        Assert.Empty(cache.SetCalls);
        Assert.Null(Assert.Single(store.Records.Values).MetadataFetchedUtc);
        Assert.Null(Assert.Single(store.Records.Values).RatingsFetchedUtc);
    }

    [Fact]
    public async Task LegacyTmdbVotesRemainAvailableAcrossExternalOnlyRatingsRefresh()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var seededAt = clock.GetUtcNow().AddHours(-2);
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var legacy = new PremiereItem
        {
            CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Cached movie",
            PremiereDate = date, RuntimeMinutes = 112, ImdbId = "tt0000901", ImdbScore = 7.1,
            TmdbScore = 6.5, TmdbVoteCount = 100, LastUpdatedUtc = seededAt
        };
        await coordinator.ImportAsync([legacy], CancellationToken.None);
        var imported = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(Assert.Single(store.Records.Values).MetadataJson!);
        Assert.Equal(6.5, imported?.TmdbVotes?.TmdbScore);
        Assert.Equal(100, imported?.TmdbVotes?.TmdbVoteCount);
        Assert.Equal(seededAt, imported?.TmdbVotes?.TmdbObservedUtc);
        clock.Advance(TimeSpan.FromHours(25));
        var tmdb = new FakeTmdbClient();
        var feed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date.AddDays(7), legacy.Title, 901, legacy.ImdbId, null, "External schedule")]
        };

        var result = Assert.Single(await CreateService(tmdb, omdb: ItemCacheOmdb("8.4"), discoveryProviders: [feed], itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Empty(tmdb.MovieDetailCalls);
        Assert.Equal(8.4, result.ImdbScore);
        Assert.Equal(6.5, result.TmdbScore);
        Assert.Equal(100, result.TmdbVoteCount);
        var refreshed = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(refreshed.MetadataJson!);
        Assert.Equal(seededAt, metadata?.TmdbVotes?.TmdbObservedUtc);
        Assert.Equal(seededAt, refreshed.MetadataFetchedUtc);
        Assert.Equal(clock.GetUtcNow(), refreshed.RatingsFetchedUtc);
    }

    [Fact]
    public async Task FreshDiscoveryVotesOverrideStoredFallbackAndPersistTheirOwnObservationClock()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var seededAt = clock.GetUtcNow().AddHours(-2);
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        await coordinator.ImportAsync([new PremiereItem
        {
            CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Cached movie",
            PremiereDate = date, RuntimeMinutes = 112, ImdbId = "tt0000901", ImdbScore = 7.1,
            TmdbScore = 6.5, TmdbVoteCount = 100, LastUpdatedUtc = seededAt
        }], CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1));
        var tmdb = new FakeTmdbClient
        {
            MovieItems = [new TmdbMovieDiscoverItem
                { Id = 901, Title = "Fresh discovery title", PosterPath = "/fresh-discovery.jpg", ReleaseDate = date.AddDays(7).ToString("yyyy-MM-dd"), VoteAverage = 9.2, VoteCount = 250 }]
        };

        var result = Assert.Single(await CreateService(tmdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Empty(tmdb.MovieDetailCalls);
        Assert.Equal(9.2, result.TmdbScore);
        Assert.Equal(250, result.TmdbVoteCount);
        Assert.Equal("Fresh discovery title", result.Title);
        Assert.EndsWith("/fresh-discovery.jpg", result.PosterUrl);
        var record = Assert.Single(store.Records.Values);
        var metadata = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!);
        Assert.Equal(9.2, metadata?.TmdbVotes?.TmdbScore);
        Assert.Equal(250, metadata?.TmdbVotes?.TmdbVoteCount);
        Assert.Equal(clock.GetUtcNow(), metadata?.TmdbVotes?.TmdbObservedUtc);
        Assert.Equal(metadata?.TmdbVotes?.TmdbObservedUtc, record.TmdbObservedUtc);
        Assert.Equal(seededAt, record.MetadataFetchedUtc);
        Assert.Equal(seededAt, record.RatingsFetchedUtc);
    }

    [Fact]
    public async Task LegacyImportDoesNotInventSuccessfulRatingsForMetadataOnlyRows()
    {
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var item = new PremiereItem
        {
            CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Metadata only",
            PremiereDate = new DateOnly(2026, 11, 2), RuntimeMinutes = 112, LastUpdatedUtc = clock.GetUtcNow().AddDays(-2),
            TmdbScore = 6.5, TmdbVoteCount = 100
        };

        await ItemCacheCoordinator(store, clock).ImportAsync([item], CancellationToken.None);

        var record = Assert.Single(store.Records.Values);
        Assert.Equal(item.LastUpdatedUtc, record.MetadataFetchedUtc);
        Assert.Null(record.RatingsJson);
        Assert.Null(record.RatingsFetchedUtc);
        var observation = JsonSerializer.Deserialize<ItemEnrichmentMetadata>(record.MetadataJson!)?.TmdbVotes;
        Assert.Equal(6.5, observation?.TmdbScore);
        Assert.Equal(100, observation?.TmdbVoteCount);
        Assert.Equal(item.LastUpdatedUtc, observation?.TmdbObservedUtc);
    }

    [Fact]
    public async Task RestartCannotImportOldWeekDataIntoChangedProviderSettingsPartition()
    {
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var state = new ItemCacheAppStateStore();
        var item = new PremiereItem
        {
            CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Legacy configuration",
            PremiereDate = new DateOnly(2026, 11, 2), RuntimeMinutes = 112, ImdbScore = 7.1, ImdbId = "tt0000901",
            LastUpdatedUtc = clock.GetUtcNow().AddHours(-2)
        };
        await ItemCacheCoordinator(store, clock, settings, state).ImportAsync([item], CancellationToken.None);
        settings.Settings.Sources.Wikimedia.Enabled = false;

        await ItemCacheCoordinator(store, clock, settings, state).ImportAsync([item], CancellationToken.None);

        Assert.Equal(2, store.Records.Count);
        Assert.Single(store.Records.Values, row => row.MetadataJson is not null);
        var newPartition = Assert.Single(store.Records.Values, row => row.MetadataJson is null);
        Assert.Null(newPartition.MetadataFetchedUtc);
        Assert.Null(newPartition.RatingsFetchedUtc);
    }

    [Fact]
    public async Task FinalBackfillProjectionUpdatesGlobalPayloadWithoutResettingSuccessClocks()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var started = clock.GetUtcNow();
        var store = new MemoryItemEnrichmentStore(clock);
        var omdb = ItemCacheOmdb("N/A");
        var backfill = new ScoreBackfillService(null, omdb, new RatingMapper(), null, NullLogger<ScoreBackfillService>.Instance);
        var service = CreateService(ItemCacheMovie(date), omdb: omdb, scoreBackfill: backfill,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock));
        PremiereItem? final = null;
        var changed = false;

        await foreach (var update in service.StreamCoreAsync(date, date, forceRefresh: true, filters: new CalendarFilters { ShowSeries = false }, cancellationToken: TestContext.Current.CancellationToken))
        {
            if (!changed && !update.IsFinal && update.Items.Any(item => item.RuntimeMinutes == 112 && item.ImdbId is not null))
            {
                changed = true;
                clock.Advance(TimeSpan.FromHours(1));
                omdb.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True", ImdbRating = "8.8", ImdbVotes = "1,000" };
            }
            if (update.IsFinal) final = Assert.Single(update.Items);
        }

        Assert.Equal(8.8, final?.ImdbScore);
        var record = Assert.Single(store.Records.Values);
        Assert.Equal(8.8, JsonSerializer.Deserialize<ItemEnrichmentRatings>(record.RatingsJson!)?.ImdbScore);
        Assert.Equal(started, record.MetadataFetchedUtc);
        Assert.Equal(started, record.RatingsFetchedUtc);
    }

    [Fact]
    public async Task ChangedMetadataIdsCannotReuseOrFreshenScoresFromPreviousIdentity()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        var before = Assert.Single(store.Records.Values);
        clock.Advance(TimeSpan.FromHours(1));
        await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None);
        var tmdb = ItemCacheMovie(date.AddDays(1));
        tmdb.MovieDetailsById[901] = tmdb.MovieDetailsById[901] with
            { ExternalIds = new TmdbExternalIds { ImdbId = "tt0000902", WikidataId = "Q902" } };
        var failedOmdb = new FakeOmdbClient { ThrowOnGet = true };

        var result = Assert.Single(await CreateService(tmdb, omdb: failedOmdb, itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(1), date.AddDays(1), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal("tt0000902", result.ImdbId);
        Assert.Null(result.ImdbScore);
        Assert.Single(failedOmdb.Calls);
        Assert.Equal("tt0000902", Assert.Single(failedOmdb.Calls));
        Assert.Equal(before.RatingsFetchedUtc, Assert.Single(store.Records.Values).RatingsFetchedUtc);
        Assert.Equal(before.RatingsJson, Assert.Single(store.Records.Values).RatingsJson);
    }

    [Fact]
    public async Task SuccessClocksReflectReservationBeforeProviderWorkRatherThanCompletion()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var started = clock.GetUtcNow();
        var store = new MemoryItemEnrichmentStore(clock) { BeforeWrite = () => clock.Advance(TimeSpan.FromHours(2)) };

        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: ItemCacheCoordinator(store, clock))
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });

        var record = Assert.Single(store.Records.Values);
        Assert.Equal(started, record.MetadataFetchedUtc);
        Assert.Equal(started, record.RatingsFetchedUtc);
        Assert.True(clock.GetUtcNow() > record.MetadataFetchedUtc);
    }

    [Fact]
    public async Task EffectiveProviderSettingsPartitionGlobalReuse()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var coordinator = ItemCacheCoordinator(store, clock, settings);
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });
        settings.Settings.Sources.Wikimedia.Enabled = false;
        var tmdb = ItemCacheMovie(date.AddDays(7));

        await CreateService(tmdb, omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date.AddDays(7), date.AddDays(7), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false });

        Assert.Single(tmdb.MovieDetailCalls);
        Assert.Equal(2, store.Records.Count);
        Assert.Equal(2, settings.Reads);
    }

    [Fact]
    public async Task AFullListOfWaitsKeepsTheWaitOfASourceThatJustFailed()
    {
        var clock = new ItemCacheClock();
        var session = await ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock).CreateSessionAsync(CancellationToken.None);
        var failed = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 1);
        session.RecordComponentOutcome(failed, "omdb", false);
        for (var id = 2; id <= 8_300; id++)
            session.RecordComponentOutcome(new(PremiereMediaType.Movie, id), "rottentomatoes", false, clock.GetUtcNow().AddDays(1));

        Assert.False(session.ComponentRetryAllowed(failed, "omdb"));
        // Of the long waits the oldest go, not the ones just added: their titles are on screen now.
        clock.Advance(TimeSpan.FromMinutes(1));
        session.RecordComponentOutcome(failed, "omdb", false);
        var newest = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 8_301);
        session.RecordComponentOutcome(newest, "rottentomatoes", false, clock.GetUtcNow().AddDays(1));
        Assert.False(session.ComponentRetryAllowed(newest, "rottentomatoes"));
        Assert.False(session.ComponentRetryAllowed(failed, "omdb"));
        Assert.Contains(Enumerable.Range(2, 8_299), id => session.ComponentRetryAllowed(new(PremiereMediaType.Movie, id), "rottentomatoes"));
    }

    [Fact]
    public async Task ASavedWeekReadsItsTitlesFromTheDatabaseOnce()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var coordinator = ItemCacheCoordinator(store, clock, settings);
        var filters = new CalendarFilters { ShowSeries = false };
        var week = await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
            .GetPremieresAsync(date, date, CancellationToken.None, filters: filters);
        var scheduler = new RecordingWorkScheduler([]);
        var service = CreateService(new FakeTmdbClient(), calendarCache: new FakeCalendarCache { Items = week },
            itemEnrichmentCache: coordinator, workScheduler: scheduler);
        store.ReservedBatches.Clear();
        settings.Reads = 0;

        var result = await service.GetPremieresAsync(date, date, CancellationToken.None, filters: filters);

        Assert.Equal(week.Select(item => (item.CanonicalId, item.ImdbScore)), result.Select(item => (item.CanonicalId, item.ImdbScore)));
        Assert.Equal(0, scheduler.EnqueueCount);
        Assert.Single(store.ReservedBatches);
        Assert.Equal(1, settings.Reads);
    }

    [Fact]
    public async Task AnOmdbKeyThatIsAddedLaterRefreshesTheRatings()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        settings.Settings.Sources.Omdb.Enabled = true;
        var coordinator = ItemCacheCoordinator(store, clock, settings);

        foreach (var (key, partitions) in new[] { ("", 1), ("first-key", 2), ("second-key", 2) })
        {
            settings.Settings.Sources.Omdb.ApiKey = key;
            await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), itemEnrichmentCache: coordinator)
                .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: new CalendarFilters { ShowSeries = false });
            Assert.Equal(partitions, store.Records.Count);
            date = date.AddDays(7);
        }
    }

    [Fact]
    public async Task AFailedRottenTomatoesLookupWaitsUnderTheTitleTheCardShows()
    {
        var clock = new ItemCacheClock();
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);
        await using var session = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken);
        await session.PrepareAsync([identity], null, TestContext.Current.CancellationToken);
        var metadata = new ItemEnrichmentMetadata { Title = "Old title", ImdbId = "tt0000901", RuntimeMinutes = 100, AvailabilityComplete = true };
        var ratings = new ItemEnrichmentRatings(7.4, 740, null, null, null, ImdbId: "tt0000901", Title: "New title", Year: 2026)
        {
            ProviderFreshnessTracked = true, ExternalFetchedUtc = clock.GetUtcNow(), ExternalValues = new(ImdbScore: 7.4, ImdbVoteCount: 740)
        };
        await session.GetAsync(identity, true, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(metadata, ratings)),
            TestContext.Current.CancellationToken);
        var card = new PremiereItem
        {
            CanonicalId = "movie:901", TmdbId = 901, MediaType = PremiereMediaType.Movie, Type = PremiereItemType.MovieFirstRelease,
            Title = "New title", PremiereDate = new DateOnly(2026, 11, 2), ImdbId = "tt0000901"
        };

        session.RecordComponentOutcome(identity, "rottentomatoes", false, componentIdentity: ":NEW TITLE:2026");

        Assert.False(session.RatingsRefreshNeeded(identity, card));
    }

    [Fact]
    public async Task ACachedWeekKeepsTmdbScoresAfterASourceSettingChanged()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var settings = new ItemCacheSettingsStore();
        var state = new ItemCacheAppStateStore();
        var cache = new FakeCalendarCache();
        var tmdb = new FakeTmdbClient
        {
            MovieItems = [new TmdbMovieDiscoverItem { Id = 901, Title = "Cached movie", ReleaseDate = date.ToString("yyyy-MM-dd"),
                OriginalLanguage = "en", VoteAverage = 7.5, VoteCount = 200 }]
        };
        tmdb.MovieDetailsById[901] = ItemCacheMovie(date).MovieDetailsById[901];
        var filters = new CalendarFilters { ShowSeries = false };
        async Task<PremiereItem> Load() => Assert.Single(await CreateService(tmdb, calendarCache: cache,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock, settings, state))
            .GetPremieresAsync(date, date, CancellationToken.None, filters: filters));
        Assert.Equal(7.5, (await Load()).TmdbScore);
        settings.Settings.Sources.Wikimedia.Enabled = false;
        clock.Advance(TimeSpan.FromMinutes(5));
        await Load();
        clock.Advance(TimeSpan.FromMinutes(5));

        var after = await Load();

        Assert.Equal(7.5, after.TmdbScore);
        Assert.Equal(200, after.TmdbVoteCount);
    }

    [Fact]
    public async Task AnInvalidationWhileACachedWeekIsCompletedDoesNotFailTheLoad()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var cache = new FakeCalendarCache();
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var service = CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache, itemEnrichmentCache: coordinator);
        await service.GetPremieresAsync(date, date, CancellationToken.None, filters: filters);
        clock.Advance(TimeSpan.FromHours(25));
        store.BeforeWrite = () => store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None).GetAwaiter().GetResult();
        var updates = new List<PremiereLoadProgress>();

        await foreach (var update in service.StreamCoreAsync(date, date, filters: filters, cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Single(updates, update => update.IsFinal);
    }

    [Fact]
    public async Task AFenceThatChangesNoInvalidationTimeKeepsTheWeekFromBeingSavedAsComplete()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var cache = new FakeCalendarCache();
        var filters = new CalendarFilters { ShowSeries = false };
        var service = CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), calendarCache: cache,
            itemEnrichmentCache: ItemCacheCoordinator(store, clock));
        await service.GetPremieresAsync(date, date, CancellationToken.None, filters: filters);
        var saved = cache.SetCalls.Count;
        clock.Advance(TimeSpan.FromHours(25));
        store.BeforeWrite = () =>
        {
            foreach (var entry in store.Records.ToArray()) store.Records[entry.Key] = entry.Value with { Generation = entry.Value.Generation + 1 };
        };
        var updates = new List<PremiereLoadProgress>();

        await foreach (var update in service.StreamCoreAsync(date, date, filters: filters, cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.True(Assert.Single(updates, update => update.IsFinal).HasSourceErrors);
        Assert.Equal(saved, cache.SetCalls.Count);
    }

    [Fact]
    public async Task TheTmdbMovieDateWinsOverATraktDate()
    {
        var date = new DateOnly(2026, 11, 2);
        var feed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date.AddDays(1), "Cached movie", 901, "tt0000901", null, "Trakt")]
        };

        var item = Assert.Single(await CreateService(ItemCacheMovie(date), discoveryProviders: [feed])
            .GetPremieresAsync(date, date.AddDays(1), CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal(date, item.PremiereDate);
        // The page follows a listed card by this key while the week streams in.
        Assert.NotNull(item.ExternalCandidateKey);
    }

    [Fact]
    public async Task TheTmdbRowKeepsThePosterOnlyTheTraktRowFound()
    {
        var date = new DateOnly(2026, 11, 2);
        var tmdb = ItemCacheMovie(date);
        tmdb.MovieDetailsById[901] = new TmdbDetailsWithExtras { Id = 901, Title = "Cached movie", Runtime = 112, OriginalLanguage = "en" };
        var omdb = ItemCacheOmdb("7.1");
        omdb.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True", ImdbRating = "7.1", Poster = "https://example.test/omdb.jpg" };
        var feed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Cached movie", 901, "tt0000901", null, "Trakt")]
        };

        var item = Assert.Single(await CreateService(tmdb, omdb: omdb, discoveryProviders: [feed])
            .GetPremieresAsync(date, date, CancellationToken.None, filters: new CalendarFilters { ShowSeries = false }));

        Assert.Equal("https://example.test/omdb.jpg", item.PosterUrl);
    }

    private static FakeTmdbClient ItemCacheMovie(DateOnly date, bool duplicate = false)
    {
        var item = new TmdbMovieDiscoverItem { Id = 901, Title = "Cached movie", ReleaseDate = date.ToString("yyyy-MM-dd"), OriginalLanguage = "en" };
        var client = new FakeTmdbClient
        {
            MovieItems = [item],
            MovieStreamBatches = duplicate ? [new(1, 1, 2, 2, [item]), new(2, 2, 2, 2, [item])] : null
        };
        client.MovieDetailsById[901] = new TmdbDetailsWithExtras
        {
            Id = 901, Title = item.Title, Runtime = 112, Overview = "Stable metadata overview", OriginalLanguage = "en",
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000901", WikidataId = "Q901" },
            Genres = [new TmdbGenre { Id = 18, Name = "Drama" }]
        };
        return client;
    }

    private static PremiereItem ItemCacheLegacyItem(DateOnly date, ItemCacheClock clock) => new()
    {
        CanonicalId = "movie:901", MediaType = PremiereMediaType.Movie, TmdbId = 901, Title = "Cached movie", PremiereDate = date,
        RuntimeMinutes = 112, ImdbId = "tt0000901", ImdbScore = 7.1, LastUpdatedUtc = clock.GetUtcNow().AddHours(-2)
    };

    private static FakeOmdbClient ItemCacheOmdb(string score)
    {
        var client = new FakeOmdbClient();
        client.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True", ImdbRating = score, ImdbVotes = "1,000" };
        return client;
    }

    [Fact]
    public async Task AWaitAfterAFailedOmdbKeyDoesNotHoldBackANewKey()
    {
        var clock = new ItemCacheClock();
        var settings = new ItemCacheSettingsStore();
        settings.Settings.Sources.Omdb.ApiKey = "used-up";
        var coordinator = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock, settings);
        var identity = new ItemEnrichmentIdentity(PremiereMediaType.Movie, 901);

        await using (var session = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken))
        {
            session.RecordComponentOutcome(identity, "omdb", false, componentIdentity: "TT0000901");
            Assert.False(session.ComponentRetryAllowed(identity, "omdb", "TT0000901"));
        }

        await using (var sameKey = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken))
            Assert.False(sameKey.ComponentRetryAllowed(identity, "omdb", "TT0000901"));

        settings.Settings.Sources.Omdb.ApiKey = "new-key";
        await using var afterChange = await coordinator.CreateSessionAsync(TestContext.Current.CancellationToken);
        Assert.True(afterChange.ComponentRetryAllowed(identity, "omdb", "TT0000901"));
    }

    private static ItemEnrichmentCacheCoordinator ItemCacheCoordinator(MemoryItemEnrichmentStore store, ItemCacheClock clock,
        IIntegrationSettingsStore? settings = null, IAppStateStore? state = null, PremiereTelemetry? telemetry = null,
        ItemEnrichmentCacheOptions? cacheOptions = null) => new(store, Microsoft.Extensions.Options.Options.Create(cacheOptions ?? new ItemEnrichmentCacheOptions()),
        Microsoft.Extensions.Options.Options.Create(new TmdbOptions()), NullLogger<ItemEnrichmentCacheCoordinator>.Instance, timeProvider: clock,
        integrationSettingsStore: settings, appStateStore: state, telemetry: telemetry);

    private sealed class ItemCacheClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class ItemCacheSettingsStore : IIntegrationSettingsStore
    {
        public IntegrationSettings Settings { get; } = new();
        public int Reads;
        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default) { Reads++; return Task.FromResult(Settings); }
        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ItemCacheAppStateStore : IAppStateStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken) { _values[key] = value; return Task.CompletedTask; }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken) { _values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(_values.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary());
    }

    private sealed class MemoryItemEnrichmentStore(TimeProvider clock) : IItemEnrichmentStore
    {
        public ConcurrentDictionary<(string Partition, ItemEnrichmentIdentity Identity), ItemEnrichmentRecord> Records { get; } = new();
        public ConcurrentBag<ItemEnrichmentIdentity[]> ReadBatches { get; } = [];
        public ConcurrentBag<ItemEnrichmentIdentity[]> ReservedBatches { get; } = [];
        public Action? BeforeWrite;
        public Func<IReadOnlyList<ItemEnrichmentWrite>, CancellationToken, Task>? BeforeWriteBatch;
        // Runs before every validation read; lets a test inject a foreign write at an exact point.
        public Action<IReadOnlyCollection<ItemEnrichmentIdentity>>? BeforeCurrentRead;
        private readonly object _gate = new();

        public Task<IReadOnlyDictionary<ItemEnrichmentIdentity, ItemEnrichmentRecord>> ReadCurrentManyAsync(string partition,
            IReadOnlyCollection<ItemEnrichmentIdentity> identities, CancellationToken cancellationToken)
        {
            BeforeCurrentRead?.Invoke(identities);
            return ReadManyAsync(partition, identities, false, cancellationToken);
        }

        public Task<IReadOnlyDictionary<ItemEnrichmentIdentity, ItemEnrichmentRecord>> ReadManyAsync(string partition,
            IReadOnlyCollection<ItemEnrichmentIdentity> identities, bool reserveMissing, CancellationToken cancellationToken)
        {
            ReadBatches.Add(identities.ToArray());
            if (reserveMissing) ReservedBatches.Add(identities.ToArray());
            lock (_gate)
            {
                var results = new Dictionary<ItemEnrichmentIdentity, ItemEnrichmentRecord>();
                foreach (var identity in identities)
                {
                    var key = (partition, identity);
                    if (!Records.TryGetValue(key, out var record) && reserveMissing)
                        record = new(identity, null, null, null, null, clock.GetUtcNow(), 0, null, null);
                    if (record is null) continue;
                    Records[key] = record = record with { LastSeenUtc = clock.GetUtcNow() };
                    results[identity] = record;
                }
                return Task.FromResult<IReadOnlyDictionary<ItemEnrichmentIdentity, ItemEnrichmentRecord>>(results);
            }
        }

        public async Task<int> WriteManyAsync(string partition, IReadOnlyList<ItemEnrichmentWrite> writes, CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref BeforeWrite, null)?.Invoke();
            if (BeforeWriteBatch is { } beforeWrite) await beforeWrite(writes, cancellationToken);
            var updated = 0;
            lock (_gate)
            {
                foreach (var requestedWrite in writes)
                {
                    var write = requestedWrite;
                    var key = (partition, write.Identity);
                    if (!Records.TryGetValue(key, out var record) || record.Generation != write.ExpectedGeneration) continue;
                    write = ItemEnrichmentRatingsMerger.Merge(record, write, out var providerRevisionAuthorized);
                    var metadata = write.MetadataJson is not null && write.MetadataFetchedUtc is { } metadataUtc
                        && (record.MetadataFetchedUtc is null || metadataUtc >= record.MetadataFetchedUtc)
                        && (record.TmdbObservedUtc is null || write.TmdbObservedUtc >= record.TmdbObservedUtc)
                        && (write.ExpectedMetadataRevision is { } revision ? revision == record.MetadataRevision
                            : record.MetadataFetchedUtc is null || metadataUtc > record.MetadataFetchedUtc);
                    var ratings = write.RatingsJson is not null && write.RatingsFetchedUtc is { } ratingsUtc
                        && (record.RatingsFetchedUtc is null || ratingsUtc >= record.RatingsFetchedUtc)
                        && (providerRevisionAuthorized || write.ExpectedMetadataRevision is null || write.ExpectedMetadataRevision == record.MetadataRevision);
                    if (!metadata && !ratings) continue;
                    Records[key] = record with
                    {
                        MetadataJson = metadata ? write.MetadataJson : record.MetadataJson,
                        RatingsJson = ratings ? write.RatingsJson : record.RatingsJson,
                        MetadataFetchedUtc = metadata ? write.MetadataFetchedUtc : record.MetadataFetchedUtc,
                        RatingsFetchedUtc = ratings ? write.RatingsFetchedUtc : record.RatingsFetchedUtc,
                        TvmazeShowId = metadata ? write.TvmazeShowId ?? record.TvmazeShowId : record.TvmazeShowId,
                        TmdbObservedUtc = metadata ? write.TmdbObservedUtc : record.TmdbObservedUtc,
                        MetadataRevision = metadata ? record.MetadataRevision + 1 : record.MetadataRevision
                    };
                    updated++;
                }
            }
            return updated;
        }

        public Task<int> InvalidateTmdbAsync(PremiereMediaType mediaType, IReadOnlyCollection<int> tmdbIds,
            DateTimeOffset changedAtUtc, CancellationToken cancellationToken)
        {
            var count = 0;
            lock (_gate)
            {
                foreach (var key in Records.Keys.Where(key => key.Identity.MediaType == mediaType && tmdbIds.Contains(key.Identity.TmdbId)))
                {
                    var row = Records[key];
                    Records[key] = row with { Generation = row.Generation + 1, MetadataInvalidatedUtc = changedAtUtc };
                    count++;
                }
            }
            return Task.FromResult(count);
        }
        public Task<int> InvalidateTvmazeAsync(IReadOnlyCollection<int> showIds, DateTimeOffset changedAtUtc, CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<int> CleanupAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
