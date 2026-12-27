using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetPremieresAsync_NullAndFactoryDefaultsApplyTheSameLanguageRuntimeAndDebutFilters(bool explicitDefaults)
    {
        var date = new DateOnly(2026, 5, 4);
        PremiereItem Movie(int id, string language, int runtime) => new()
        {
            CanonicalId = $"movie:{id}", TmdbId = id, Title = $"Movie {id}",
            MediaType = PremiereMediaType.Movie, Type = PremiereItemType.MovieFirstRelease,
            PremiereDate = date, OriginalLanguage = language, RuntimeMinutes = runtime
        };
        var cache = new FakeCalendarCache
        {
            Items =
            [
                Movie(1, "en", 90), Movie(2, "fr", 90), Movie(3, "en", 20),
                new PremiereItem
                {
                    CanonicalId = "tv:4", TmdbId = 4, Title = "New Dutch Series",
                    MediaType = PremiereMediaType.Series, Type = PremiereItemType.SeriesPremiere,
                    PremiereDate = date, OriginalLanguage = "nl"
                },
                new PremiereItem
                {
                    CanonicalId = "tv:5:s02e01", TmdbId = 5, Title = "Returning Series",
                    MediaType = PremiereMediaType.Series, Type = PremiereItemType.SeriesEpisode,
                    PremiereDate = date, OriginalLanguage = "en", SeasonNumber = 2, EpisodeNumber = 1
                }
            ]
        };
        var tmdb = new FakeTmdbClient();
        var service = CreateService(tmdb, calendarCache: cache);

        var items = await service.GetPremieresAsync(date, date.AddDays(6), CancellationToken.None,
            filters: explicitDefaults ? CalendarFilters.CreateDefault() : null);

        Assert.Equal(["movie:1", "tv:4"], items.Select(item => item.CanonicalId).Order().ToArray());
        Assert.Empty(tmdb.TvCalls);
        Assert.Empty(tmdb.MovieCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_DeduplicatesSameMediaTypeAndTmdbIdAcrossQueries()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 10,
                    Name = "Shared Premiere",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    VoteAverage = 7.1,
                    VoteCount = 12
                }
            ]
        };
        var service = CreateService(tmdb);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("Shared Premiere", item.Title);
        Assert.Equal("tv:10", item.CanonicalId);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
        Assert.Equal(PremiereMediaType.Series, item.MediaType);
        var call = Assert.Single(tmdb.TvCalls);
        Assert.Empty(call.Filters.OriginalLanguage);
        Assert.Empty(call.Filters.OriginCountries);
    }

    [Fact]
    public async Task GetPremieresAsync_DefaultsToNewSeriesDiscoveryForTheWholeWindow()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 15,
                    Name = "New Series",
                    FirstAirDate = "2026-05-06",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var service = CreateService(tmdb);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None);

        var item = Assert.Single(items);
        Assert.Equal("tv:15", item.CanonicalId);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
        Assert.Equal(new DateOnly(2026, 5, 6), item.PremiereDate);
        Assert.Equal(2, tmdb.TvCalls.Count);
        Assert.All(tmdb.TvCalls, call => Assert.False(call.Filters.UseEpisodeAirDate));
    }

    [Fact]
    public async Task GetPremieresAsync_UsesEstablishedEnglishDutchDefaultsForSeriesAndMovies()
    {
        var tmdb = new FakeTmdbClient();
        var service = CreateService(tmdb);

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None);

        Assert.Equal(2, tmdb.TvCalls.Count);
        Assert.All(tmdb.TvCalls, tvCall =>
        {
            Assert.False(tvCall.Filters.UseEpisodeAirDate);
            Assert.Contains(tvCall.Filters.OriginalLanguage, new[] { "en", "nl" });
            Assert.Empty(tvCall.Filters.OriginCountries);
        });
        Assert.Empty(tmdb.TvNetworkCalls);

        Assert.Equal(14, tmdb.MovieCalls.Count);
        Assert.All(tmdb.MovieCalls, movieCall =>
        {
            Assert.Contains(movieCall.Filters.OriginalLanguage, new[] { "en", "nl" });
            Assert.Equal(45, movieCall.Filters.RuntimeMinMinutes);
            Assert.Empty(movieCall.Filters.OriginCountries);
        });
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsSourceProgress()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Progress Show",
                    FirstAirDate = "2026-05-04"
                }
            ],
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 202,
                    Title = "Progress Movie",
                    ReleaseDate = "2026-05-05"
                }
            ]
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(tmdb);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters());

        Assert.Equal(2, items.Count);
        Assert.Contains(reports, report => report.SourceName.StartsWith("TMDb series", StringComparison.Ordinal) && report.SourceItemCount == 1);
        Assert.Contains(reports, report => report.SourceName.StartsWith("TMDb movies", StringComparison.Ordinal) && report.SourceItemCount == 1);
        Assert.Contains(reports, report => report is { SourceName: "Complete", IsFinal: true, TotalItemCount: 2 });
    }

    [Fact]
    public async Task GetPremieresAsync_StreamsLargeTmdbBatchesInSmallerEnrichedProgressChunks()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems = Enumerable.Range(1, 45)
                .Select(index => new TmdbTvDiscoverItem
                {
                    Id = index,
                    Name = $"Chunked Show {index}",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                })
                .ToArray()
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            enrichmentProgressBatchSize: 10);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: NewSeriesOnlyFilters());

        Assert.Equal(45, items.Count);
        var tmdbSeriesUpdates = reports
            .Where(report => report.SourceName == "TMDb series"
                && !report.IsFinal
                && report.Phase != "complete"
                && report.ProgressText?.Contains("processed", StringComparison.OrdinalIgnoreCase) == true)
            .Select(report => report.CompletedWork ?? 0)
            .ToArray();
        Assert.Equal([10, 20, 30, 40, 45], tmdbSeriesUpdates);
        Assert.Single(reports, report => report.SourceName == "TMDb series" && report.Phase == "complete");
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsTmdbPageProgressDetails()
    {
        var firstBatchItems = Enumerable.Range(1, 12)
            .Select(index => new TmdbTvDiscoverItem
            {
                Id = index,
                Name = $"Paged Show {index}",
                FirstAirDate = "2026-05-04",
                OriginalLanguage = "en",
                OriginCountry = ["US"]
            })
            .ToArray();
        var secondBatchItems = Enumerable.Range(13, 8)
            .Select(index => new TmdbTvDiscoverItem
            {
                Id = index,
                Name = $"Paged Show {index}",
                FirstAirDate = "2026-05-04",
                OriginalLanguage = "en",
                OriginCountry = ["US"]
            })
            .ToArray();
        var tmdb = new FakeTmdbClient
        {
            TvStreamBatches =
            [
                new TmdbDiscoverBatch<TmdbTvDiscoverItem>(1, 1, 2, 20, firstBatchItems),
                new TmdbDiscoverBatch<TmdbTvDiscoverItem>(2, 2, 2, 20, secondBatchItems)
            ]
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            enrichmentProgressBatchSize: 5);

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: NewSeriesOnlyFilters());

        var tmdbSeriesUpdates = reports
            .Where(report => report.SourceName == "TMDb series" && !report.IsFinal)
            .ToArray();

        Assert.Contains(tmdbSeriesUpdates, report =>
            report.ProgressText?.Contains("pages 1-1 of 2", StringComparison.OrdinalIgnoreCase) == true
            && report.CompletedWork == 5
            && report.TotalWork == 20);
        Assert.Contains(tmdbSeriesUpdates, report =>
            report.ProgressText?.Contains("pages 2-2 of 2", StringComparison.OrdinalIgnoreCase) == true
            && report.CompletedWork == 20
            && report.TotalWork == 20);
    }

    [Fact]
    public async Task StreamPremieresAsync_YieldsDiscoverMetadataBeforeDetailEnrichment()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Fast Metadata Show",
                    FirstAirDate = "2026-05-04",
                    Overview = "Discover overview",
                    PosterPath = "/fast.jpg",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    VoteAverage = 7.1,
                    VoteCount = 12
                }
            ],
            TvDetailDelay = TimeSpan.FromMilliseconds(200)
        };
        var service = CreateService(tmdb);

        await using var enumerator = service.StreamPremieresAsync(
                new DateOnly(2026, 5, 4),
                new DateOnly(2026, 5, 10),
                filters: NewSeriesOnlyFilters(),
                cancellationToken: CancellationToken.None)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        PremiereLoadProgress? firstTmdbUpdate = null;
        while (await enumerator.MoveNextAsync())
        {
            if (enumerator.Current.SourceName == "TMDb series"
                && enumerator.Current.SourceItemCount > 0)
            {
                firstTmdbUpdate = enumerator.Current;
                break;
            }
        }

        Assert.NotNull(firstTmdbUpdate);
        var item = Assert.Single(firstTmdbUpdate.SourceItems);
        Assert.Equal("Fast Metadata Show", item.Title);
        Assert.Equal("Discover overview", item.Overview);
        Assert.Equal("TMDb poster", item.ImageSource);
        Assert.Null(item.TrailerUrl);
        Assert.Contains("metadata", firstTmdbUpdate.ProgressText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamPremieresAsync_DisposesCleanlyWhileAnotherSourceIsStillMoving()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Fast Source Show",
                    FirstAirDate = "2026-05-04"
                }
            ]
        };
        var slowProvider = new FakeDiscoveryProvider
        {
            DisplayName = "Slow external source",
            Delay = TimeSpan.FromSeconds(10)
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [slowProvider],
            sourceFetchConcurrency: 2);
        using var cancellation = new CancellationTokenSource();
        var enumerator = service.StreamPremieresAsync(
                new DateOnly(2026, 5, 4),
                new DateOnly(2026, 5, 10),
                filters: NewSeriesOnlyFilters(),
                cancellationToken: cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token);

        while (await enumerator.MoveNextAsync())
        {
            if (enumerator.Current.SourceName == "TMDb series"
                && enumerator.Current.SourceItemCount > 0)
            {
                break;
            }
        }

        cancellation.Cancel();
        var exception = await Record.ExceptionAsync(async () => await enumerator.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task StreamPremieresAsync_PrioritizesSelectedDaySources()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 105,
                    Name = "Tuesday First",
                    FirstAirDate = "2026-05-05"
                },
                new TmdbTvDiscoverItem
                {
                    Id = 104,
                    Name = "Monday Second",
                    FirstAirDate = "2026-05-04"
                }
            ]
        };
        var filters = new CalendarFilters
        {
            PriorityDate = new DateOnly(2026, 5, 5)
        };
        filters.SeriesFilters.SeriesDateMode = SeriesDateMode.AllEpisodes;
        var service = CreateService(
            tmdb,
            sourceFetchConcurrency: 1);

        await using var enumerator = service.StreamPremieresAsync(
                new DateOnly(2026, 5, 4),
                new DateOnly(2026, 5, 10),
                filters: filters,
                cancellationToken: CancellationToken.None)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        PremiereLoadProgress? firstTmdbUpdate = null;
        while (await enumerator.MoveNextAsync())
        {
            if (enumerator.Current.SourceName.StartsWith("TMDb series", StringComparison.Ordinal)
                && enumerator.Current.SourceItemCount > 0)
            {
                firstTmdbUpdate = enumerator.Current;
                break;
            }
        }

        Assert.NotNull(firstTmdbUpdate);
        Assert.Contains("Tue 05 May", firstTmdbUpdate.SourceName);
        Assert.Equal("Tuesday First", Assert.Single(firstTmdbUpdate.SourceItems).Title);
    }

    [Fact]
    public async Task StreamPremieresAsync_ReusesWeekCacheForFreshEnrichmentDuringForcedRefresh()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "tv:110",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 110,
            ImdbId = "tt110",
            TvdbId = 1110,
            Title = "Cached Fast Show",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            OriginCountries = ["US"],
            SourceNames = ["Cached Network"],
            Sources = [new PremiereSource { Name = "Cached Network", Kind = "network" }],
            Genres = ["Drama"],
            GenreIds = [18],
            RuntimeMinutes = 44,
            TrailerUrl = "https://www.youtube.com/watch?v=cached",
            PosterUrl = "https://image.tmdb.org/t/p/w185/cached.jpg",
            ImageSource = "TMDb poster",
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 110,
                    Name = "Cached Fast Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    PosterPath = "/fresh.jpg"
                }
            ],
            TvDetailDelay = TimeSpan.FromSeconds(5)
        };
        var cache = new FakeCalendarCache
        {
            Items = [cachedItem]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        var updates = new List<PremiereLoadProgress>();
        await foreach (var update in service.StreamPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            forceRefresh: true,
            filters: NewSeriesOnlyFilters(),
            cancellationToken: CancellationToken.None))
        {
            updates.Add(update);
        }

        Assert.Empty(tmdb.TvDetailCalls);
        var complete = Assert.Single(updates, update => update.IsFinal);
        var item = Assert.Single(complete.Items);
        Assert.Equal("Cached Network", Assert.Single(item.SourceNames));
        Assert.Equal("https://image.tmdb.org/t/p/w185/fresh.jpg", item.PosterUrl);
        Assert.Equal("https://www.youtube.com/watch?v=cached", item.TrailerUrl);
    }

    [Fact]
    public async Task StreamPremieresAsync_UsesExpiredWeekCacheAsEnrichmentSeedAfterFreshMiss()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "tv:111",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 111,
            ImdbId = "tt111",
            TvdbId = 1111,
            Title = "Stale Fast Show",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            OriginCountries = ["US"],
            SourceNames = ["Cached Network"],
            Sources = [new PremiereSource { Name = "Cached Network", Kind = "network" }],
            Genres = ["Drama"],
            GenreIds = [18],
            RuntimeMinutes = 44,
            TrailerUrl = "https://www.youtube.com/watch?v=stale",
            PosterUrl = "https://image.tmdb.org/t/p/w185/stale.jpg",
            ImageSource = "TMDb poster",
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 111,
                    Name = "Stale Fast Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    PosterPath = "/fresh.jpg"
                }
            ]
        };
        var cache = new FakeCalendarCache
        {
            ExpiredItems = [cachedItem]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        var updates = new List<PremiereLoadProgress>();
        await foreach (var update in service.StreamPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            filters: NewSeriesOnlyFilters(),
            cancellationToken: CancellationToken.None))
        {
            updates.Add(update);
        }

        var staleCache = Assert.IsType<PremiereLoadProgress>(updates.First());
        Assert.Equal("Expired week cache", staleCache.SourceName);
        Assert.True(staleCache.FromCache);
        Assert.True(staleCache.IsStaleCache);
        Assert.False(staleCache.IsFinal);
        Assert.Equal("Stale Fast Show", Assert.Single(staleCache.Items).Title);
        Assert.Empty(tmdb.TvDetailCalls);
        var complete = Assert.Single(updates, update => update.IsFinal);
        var item = Assert.Single(complete.Items);
        Assert.Equal("Cached Network", Assert.Single(item.SourceNames));
        Assert.Equal("https://image.tmdb.org/t/p/w185/fresh.jpg", item.PosterUrl);
        Assert.Equal("https://www.youtube.com/watch?v=stale", item.TrailerUrl);
    }

    [Fact]
    public async Task StreamPremieresAsync_DoesNotKeepTitlesMissingFromSuccessfulRefresh()
    {
        var start = new DateOnly(2026, 5, 4);
        var staleMovie = new PremiereItem
        {
            CanonicalId = "movie:201",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 201,
            Title = "No Longer Scheduled",
            PremiereDate = start,
            OriginalLanguage = "en",
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 202,
                    Title = "Freshly Scheduled",
                    ReleaseDate = "2026-05-05",
                    OriginalLanguage = "en"
                }
            ]
        };
        var cache = new FakeCalendarCache { ExpiredItems = [staleMovie] };
        var service = CreateService(tmdb, calendarCache: cache);

        var updates = new List<PremiereLoadProgress>();
        await foreach (var update in service.StreamPremieresAsync(
            start,
            start.AddDays(6),
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true },
            cancellationToken: CancellationToken.None))
        {
            updates.Add(update);
        }

        Assert.Equal("No Longer Scheduled", Assert.Single(updates.First().Items).Title);
        var final = Assert.Single(updates, update => update.IsFinal);
        Assert.Equal("Freshly Scheduled", Assert.Single(final.Items).Title);
        Assert.DoesNotContain(final.Items, item => item.CanonicalId == staleMovie.CanonicalId);
        Assert.DoesNotContain(cache.SetCalls.SelectMany(call => call.Items), item => item.CanonicalId == staleMovie.CanonicalId);
    }

    [Fact]
    public async Task StreamPremieresAsync_ReusesWeekCacheForExternalCandidateResolutionDuringForcedRefresh()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "tv:120:s01e01",
            Type = PremiereItemType.SeriesEpisode,
            MediaType = PremiereMediaType.Series,
            TmdbId = 120,
            TvdbId = 2120,
            Title = "Cached External Show",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            OriginCountries = ["US"],
            SourceNames = ["Cached Schedule"],
            Sources = [new PremiereSource { Name = "Cached Schedule", Kind = "network" }],
            SeasonNumber = 1,
            EpisodeNumber = 1,
            EpisodeTitle = "Pilot",
            EpisodeSource = "Cached Schedule",
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Cached External Show",
                    null,
                    null,
                    2120,
                    "Fresh Schedule",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Pilot",
                    SeasonNumber: 1,
                    EpisodeNumber: 1)
            ]
        };
        var tmdb = new FakeTmdbClient();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            calendarCache: new FakeCalendarCache { Items = [cachedItem] });

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            forceRefresh: true,
            filters: new CalendarFilters { SeriesFilters = { SeriesDateMode = SeriesDateMode.AllEpisodes } });

        var item = Assert.Single(items);
        Assert.Equal("tv:120:s01e01", item.CanonicalId);
        Assert.Empty(tmdb.FindCalls);
        Assert.Equal("Fresh Schedule", item.EpisodeSource);
    }

    [Fact]
    public async Task GetPremieresAsync_StreamsExternalProviderResultsAsEachProviderCompletes()
    {
        var fastDiscovery = new FakeDiscoveryProvider
        {
            DisplayName = "Fast provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Fast External Show",
                    81,
                    null,
                    null,
                    "Fast")
            ]
        };
        var slowDiscovery = new FakeDiscoveryProvider
        {
            DisplayName = "Slow provider",
            Delay = TimeSpan.FromMilliseconds(100),
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Slow External Show",
                    82,
                    null,
                    null,
                    "Slow")
            ]
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [slowDiscovery, fastDiscovery],
            enrichmentProgressBatchSize: 1);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters());

        Assert.Equal(2, items.Count);
        var externalUpdates = reports
            .Where(report => (report.SourceName == "Fast provider" || report.SourceName == "Slow provider") && !report.IsFinal)
            .Select(report => report.SourceName)
            .ToArray();
        Assert.Contains("Fast provider", externalUpdates);
        Assert.Contains("Slow provider", externalUpdates);
        Assert.Equal("Fast provider", externalUpdates.First());
        Assert.DoesNotContain(reports, report => report.SourceName == "External calendars");
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsExternalCandidateResolutionProgress()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Progress provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "External Progress One",
                    81,
                    null,
                    null,
                    "Fast"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 5),
                    "External Progress Two",
                    82,
                    null,
                    null,
                    "Fast")
            ]
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [discovery],
            enrichmentProgressBatchSize: 1);

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add));

        var externalUpdates = reports
            .Where(report => report.SourceName == "Progress provider" && !report.IsFinal)
            .ToArray();

        Assert.Contains(externalUpdates, report =>
            report.ProgressText?.Contains("resolved 1 of 2 candidates", StringComparison.OrdinalIgnoreCase) == true
            && report.CompletedWork == 1
            && report.TotalWork == 2);
        Assert.Contains(externalUpdates, report =>
            report.ProgressText?.Contains("resolved 2 of 2 candidates", StringComparison.OrdinalIgnoreCase) == true
            && report.CompletedWork == 2
            && report.TotalWork == 2);
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsResolvedExternalCardsFilteredAfterEnrichment()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "TVmaze schedules",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "English External",
                    81,
                    null,
                    null,
                    "TVmaze",
                    OriginalLanguage: "en"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Resolved Japanese External",
                    82,
                    null,
                    null,
                    "TVmaze")
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.TvDetailsById[82] = new TmdbDetailsWithExtras
        {
            Id = 82,
            OriginalLanguage = "ja"
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            enrichmentProgressBatchSize: 2);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                OriginalLanguages = { "en" }
            }
        };

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: filters);

        var item = Assert.Single(items);
        Assert.Equal("English External", item.Title);
        Assert.Contains(
            reports,
            report => report.SourceName == "TVmaze schedules"
                && report.Phase == "complete"
                && report.SourceItemCount == 1
                && report.ProgressText?.Contains("resolved 2 of 2 candidates", StringComparison.OrdinalIgnoreCase) == true
                && report.ProgressText.Contains("1 filtered by active filters", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsExternalCandidatesWithKnownMismatchedLanguageBeforeTmdbResolution()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Language provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "English External",
                    null,
                    null,
                    81,
                    "Language provider",
                    OriginalLanguage: "en"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Japanese External",
                    null,
                    null,
                    82,
                    "Language provider",
                    OriginalLanguage: "ja")
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "81")] = 181;
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "82")] = 182;
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            enrichmentProgressBatchSize: 1);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                OriginalLanguages = { "en" }
            }
        };

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Single(items);
        Assert.Contains(tmdb.FindCalls, call => call.ExternalId == "81");
        Assert.DoesNotContain(tmdb.FindCalls, call => call.ExternalId == "82");
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsWhenExternalCandidatesDoNotMatchRequestFilters()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Language provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Japanese External",
                    null,
                    null,
                    82,
                    "Language provider",
                    OriginalLanguage: "ja")
            ]
        };
        var tmdb = new FakeTmdbClient();
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                OriginalLanguages = { "en" }
            }
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: filters);

        var providerReport = Assert.Single(reports, report => report.SourceName == "Language provider");
        Assert.Equal(0, providerReport.SourceItemCount);
        Assert.Equal(1, providerReport.CompletedWork);
        Assert.Equal(1, providerReport.TotalWork);
        Assert.Contains("0 of 1 candidates matched request filters", providerReport.ProgressText);
        Assert.Empty(tmdb.FindCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsExternalProviderCompletionWhenNoCardsMatch()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "TVmaze schedules",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Japanese External",
                    null,
                    null,
                    82,
                    "TVmaze",
                    OriginalLanguage: "ja")
            ]
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [discovery]);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                OriginalLanguages = { "en" }
            }
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: filters);

        Assert.Contains(
            reports,
            report => report.SourceName == "TVmaze schedules"
                && report.Phase == "complete"
                && report.SourceItemCount == 0
                && report.ProgressText?.Contains("Done", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task GetPremieresAsync_TrustsExternalCandidateTmdbIdWithoutExtraExternalIdResolution()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Trakt",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Trakt Show",
                    84,
                    "tt0000084",
                    9000,
                    "Trakt",
                    OriginalLanguage: "en")
            ]
        };
        var tmdb = new FakeTmdbClient();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = true, ShowMovies = false });

        var item = Assert.Single(items);
        Assert.Equal(84, item.TmdbId);
        Assert.Empty(tmdb.FindCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_MergesTraktCandidatesWithExistingTmdbItems()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 601,
                    Name = "Existing Trakt Show",
                    FirstAirDate = "2026-05-25",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ],
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 701,
                    Title = "Existing Trakt Movie",
                    ReleaseDate = "2026-05-25",
                    PrimaryReleaseDate = "2026-05-25",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var trakt = new TraktDiscoveryProvider(new FakeTraktClient
        {
            ShowItems =
            [
                new TraktShowCalendarItem
                {
                    FirstAired = "2026-05-25T20:00:00.000Z",
                    Show = new TraktShow
                    {
                        Title = "Existing Trakt Show",
                        Ids = new TraktIds { Tmdb = 601, Imdb = "tt0000601", Tvdb = 9601 }
                    }
                }
            ],
            MovieItems =
            [
                new TraktMovieCalendarItem
                {
                    Released = "2026-05-25",
                    Movie = new TraktMovie
                    {
                        Title = "Existing Trakt Movie",
                        Ids = new TraktIds { Tmdb = 701, Imdb = "tt0000701" }
                    }
                }
            ]
        });
        var service = CreateService(tmdb, discoveryProviders: [trakt]);
        var filters = NewSeriesOnlyFilters();

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(2, items.Count);
        var show = Assert.Single(items, item => item.MediaType == PremiereMediaType.Series);
        Assert.Equal("tv:601", show.CanonicalId);
        Assert.Equal("tt0000601", show.ImdbId);
        Assert.Equal(9601, show.TvdbId);
        Assert.Contains(show.MergeContributions, contribution => contribution.Source == "TMDb");
        Assert.Contains(show.MergeContributions, contribution => contribution.Source == "Trakt" && contribution.MatchMethod == "TMDb ID");

        var movie = Assert.Single(items, item => item.MediaType == PremiereMediaType.Movie);
        Assert.Equal("movie:701", movie.CanonicalId);
        Assert.Equal("tt0000701", movie.ImdbId);
        Assert.Contains(movie.MergeContributions, contribution => contribution.Source == "TMDb");
        Assert.Contains(movie.MergeContributions, contribution => contribution.Source == "Trakt" && contribution.MatchMethod == "TMDb ID");
    }

    [Fact]
    public async Task GetPremieresAsync_IncludesTraktOnlyCandidatesAfterTmdbDiscoveryMiss()
    {
        var trakt = new TraktDiscoveryProvider(new FakeTraktClient
        {
            ShowItems =
            [
                new TraktShowCalendarItem
                {
                    FirstAired = "2026-05-26T20:00:00.000Z",
                    Show = new TraktShow
                    {
                        Title = "Trakt Only Show",
                        Ids = new TraktIds { Tmdb = 602, Imdb = "tt0000602", Tvdb = 9602 }
                    }
                }
            ],
            MovieItems =
            [
                new TraktMovieCalendarItem
                {
                    Released = "2026-05-27",
                    Movie = new TraktMovie
                    {
                        Title = "Trakt Only Movie",
                        Ids = new TraktIds { Tmdb = 702, Imdb = "tt0000702" }
                    }
                }
            ]
        });
        var service = CreateService(new FakeTmdbClient(), discoveryProviders: [trakt]);
        var filters = NewSeriesOnlyFilters();

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(2, items.Count);
        var show = Assert.Single(items, item => item.MediaType == PremiereMediaType.Series);
        Assert.Equal("Trakt Only Show", show.Title);
        Assert.Equal(602, show.TmdbId);
        Assert.Equal("tt0000602", show.ImdbId);
        Assert.Equal(9602, show.TvdbId);
        Assert.Equal(new DateOnly(2026, 5, 26), show.PremiereDate);

        var movie = Assert.Single(items, item => item.MediaType == PremiereMediaType.Movie);
        Assert.Equal("Trakt Only Movie", movie.Title);
        Assert.Equal(702, movie.TmdbId);
        Assert.Equal("tt0000702", movie.ImdbId);
        Assert.Equal(new DateOnly(2026, 5, 27), movie.PremiereDate);
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlyUsesSeasonOneEpisodeOneDateForExternalTmdbCandidate()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 29),
                    "External Shifted Premiere",
                    603,
                    "tt0000603",
                    null,
                    "Simkl")
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.SeasonOneEpisodeOneDatesById[603] = new DateOnly(2026, 5, 28);
        var service = CreateService(tmdb, discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("External Shifted Premiere", item.Title);
        Assert.Equal(new DateOnly(2026, 5, 28), item.PremiereDate);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
        Assert.NotNull(item.DateSemantics);
        Assert.Equal(PremiereDateSourceKind.TmdbSeasonOneEpisodeOne, item.DateSemantics.SourceKind);
        Assert.Equal(PremiereDataConfidence.High, item.DateSemantics.Confidence);
        Assert.Contains("Season 1 episode 1", item.DateSemantics.Reason);
        Assert.Contains(item.MergeContributions, contribution => contribution.Source == "Simkl");
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlyExcludesExternalTmdbCandidateWhenSeasonOneEpisodeOneFallsOutsideRequestedWindow()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 31),
                    "External Boundary Premiere",
                    604,
                    "tt0000604",
                    null,
                    "Simkl")
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.SeasonOneEpisodeOneDatesById[604] = new DateOnly(2026, 6, 1);
        var service = CreateService(tmdb, discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        Assert.Empty(items);
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlyAcceptsExternalSeasonOneEpisodeOneAsPremiere()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Schedule provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "External Premiere",
                    90,
                    null,
                    null,
                    "Schedule provider",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Pilot",
                    SeasonNumber: 1,
                    EpisodeNumber: 1)
            ]
        };
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
        Assert.Equal("External Premiere", item.Title);
        Assert.Equal("Pilot", item.EpisodeTitle);
        Assert.Equal(1, item.SeasonNumber);
        Assert.Equal(1, item.EpisodeNumber);
        Assert.Equal("Schedule provider", item.EpisodeSource);
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlySkipsExternalLaterEpisodesBeforeTmdbResolution()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Schedule provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Later Episode",
                    null,
                    null,
                    82,
                    "Schedule provider",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Episode Two",
                    SeasonNumber: 1,
                    EpisodeNumber: 2)
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "82")] = 182;
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        Assert.Empty(items);
        Assert.Empty(tmdb.FindCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlySkipsExternalPilotWhenSeriesPremieredOnAnotherDate()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Schedule provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Delayed Pilot Airing",
                    90,
                    null,
                    null,
                    "Schedule provider",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Pilot",
                    SeasonNumber: 1,
                    EpisodeNumber: 1,
                    SeriesPremiereDate: new DateOnly(2026, 1, 10))
            ]
        };
        var tmdb = new FakeTmdbClient();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        Assert.Empty(items);
        Assert.Empty(tmdb.FindCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsExternalCandidateWhenExternalIdsResolveToDifferentTmdbItems()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Conflicting provider",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Conflicting IDs",
                    null,
                    "tt0000001",
                    82,
                    "Conflicting provider",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Pilot",
                    SeasonNumber: 1,
                    EpisodeNumber: 1)
            ]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "82")] = 182;
        tmdb.FindResults[(PremiereMediaType.Series, "imdb_id", "tt0000001")] = 190;
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        Assert.Empty(items);
        Assert.Contains(tmdb.FindCalls, call => call.ExternalSource == "tvdb_id");
        Assert.Contains(tmdb.FindCalls, call => call.ExternalSource == "imdb_id");
    }

    [Fact]
    public async Task GetPremieresAsync_CompletesWhenOneSourceTimesOut()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Fast Show",
                    FirstAirDate = "2026-05-04"
                }
            ],
            MovieDelay = TimeSpan.FromSeconds(5)
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(tmdb, sourceTimeoutSeconds: 1);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters());

        Assert.Equal("Fast Show", Assert.Single(items).Title);
        Assert.Contains(reports, report => report.SourceName.StartsWith("TMDb movies", StringComparison.Ordinal)
            && report.SourceItemCount == 0
            && report.Phase == "complete"
            && report.ProgressText?.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(reports, report => report is { SourceName: "Complete", IsFinal: true, TotalItemCount: 1 });
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotPersistPartialResultsWhenSourceTimesOut()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Fast Show",
                    FirstAirDate = "2026-05-04"
                }
            ],
            MovieDelay = TimeSpan.FromSeconds(5)
        };
        var cache = new FakeCalendarCache();
        var service = CreateService(tmdb, calendarCache: cache, sourceTimeoutSeconds: 1);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        Assert.Equal("Fast Show", Assert.Single(items).Title);
        Assert.Empty(cache.SetCalls);
    }

    [Fact]
    public async Task StreamPremieresAsync_ComposesAllViewFromSharedSeriesAndMovieCaches()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var filters = new CalendarFilters { ShowSeries = true, ShowMovies = true };
        var seriesKey = CacheKeyForPageMode(filters, CalendarPageMode.Series);
        var movieKey = CacheKeyForPageMode(filters, CalendarPageMode.Movies);
        var cache = new FakeCalendarCache();
        cache.ItemsByKey[(start, end, seriesKey)] =
        [
            new PremiereItem
            {
                CanonicalId = "series:101",
                Type = PremiereItemType.SeriesPremiere,
                MediaType = PremiereMediaType.Series,
                TmdbId = 101,
                Title = "Cached Series",
                PremiereDate = start,
                OriginalLanguage = "en"
            }
        ];
        cache.ItemsByKey[(start, end, movieKey)] =
        [
            new PremiereItem
            {
                CanonicalId = "movie:201",
                Type = PremiereItemType.MovieFirstRelease,
                MediaType = PremiereMediaType.Movie,
                TmdbId = 201,
                Title = "Cached Movie",
                PremiereDate = start.AddDays(1),
                OriginalLanguage = "en"
            }
        ];
        var tmdb = new FakeTmdbClient();
        var service = CreateService(tmdb, calendarCache: cache);

        var items = await service.GetPremieresAsync(start, end, CancellationToken.None, filters: filters);

        Assert.Equal(["Cached Series", "Cached Movie"], items.Select(item => item.Title));
        Assert.Empty(tmdb.TvCalls);
        Assert.Empty(tmdb.MovieCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_HydratesCachedItemsWithCurrentImdbDatasetBeforeFiltering()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "movie:66",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 66,
            ImdbId = "tt0000066",
            Title = "Cached Rated Movie",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            RuntimeMinutes = 90,
            ImdbScore = 4.1,
            ImdbVoteCount = 12,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var imdbRatings = new FakeImdbRatingsStore();
        imdbRatings.Items["tt0000066"] = new ImdbRatingRecord(
            "tt0000066",
            8.3,
            12345,
            new DateTimeOffset(2026, 5, 23, 19, 12, 0, TimeSpan.Zero));
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [cachedItem] },
            imdbRatingsStore: imdbRatings);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = false,
                ShowMovies = true,
                ScoreSource = ScoreSource.Imdb,
                MinScore = 8,
                MaxScore = 10,
                IncludeUnknownScores = false
            });

        var item = Assert.Single(items);
        Assert.Equal(8.3, item.ImdbScore);
        Assert.Equal(12345, item.ImdbVoteCount);
    }

    [Fact]
    public async Task GetPremieresAsync_HydratesCachedItemsWithCurrentRottenTomatoesScoreBeforeFiltering()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "movie:67",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 67,
            ImdbId = "tt0000067",
            WikidataId = "Q67",
            Title = "Cached Tomatoes Movie",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            RuntimeMinutes = 90,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var rottenTomatoes = new FakeRottenTomatoesClient();
        rottenTomatoes.Scores[(PremiereMediaType.Movie, "Cached Tomatoes Movie", 2026, "Q67")] = new RottenTomatoesScores(88, null);
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [cachedItem] },
            rottenTomatoes: rottenTomatoes);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = false,
                ShowMovies = true,
                ScoreSource = ScoreSource.RottenTomatoes,
                MinScore = 8,
                MaxScore = 10,
                IncludeUnknownScores = false
            });

        var item = Assert.Single(items);
        Assert.Equal(88, item.RottenTomatoesScore);
        var call = Assert.Single(rottenTomatoes.Calls);
        Assert.Equal(PremiereMediaType.Movie, call.MediaType);
        Assert.Equal("Cached Tomatoes Movie", call.Title);
        Assert.Equal(2026, call.Year);
        Assert.Equal("Q67", call.WikidataId);
        Assert.False(call.ForceRefresh);
    }

    [Fact]
    public async Task GetPremieresAsync_HydratesCachedItemsWithInMemoryRottenTomatoesAudienceScore()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "movie:74",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 74,
            ImdbId = "tt0000074",
            WikidataId = "Q74",
            Title = "Cached Audience Movie",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            RuntimeMinutes = 90,
            RottenTomatoesScore = 80,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var rottenTomatoes = new FakeRottenTomatoesClient();
        rottenTomatoes.CachedScores[(PremiereMediaType.Movie, "Cached Audience Movie", 2026, "Q74")] = new RottenTomatoesScores(82, 91);
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [cachedItem] },
            rottenTomatoes: rottenTomatoes);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(80, item.RottenTomatoesScore);
        Assert.Equal(91, item.RottenTomatoesAudienceScore);
        Assert.Empty(rottenTomatoes.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotFetchMissingRottenTomatoesScoresOnWeekCacheHit()
    {
        var cachedItem = new PremiereItem
        {
            CanonicalId = "movie:75",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 75,
            Title = "Fast Cached Movie",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "en",
            RuntimeMinutes = 95,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var rottenTomatoes = new FakeRottenTomatoesClient();
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [cachedItem] },
            rottenTomatoes: rottenTomatoes);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        Assert.Equal("Fast Cached Movie", Assert.Single(items).Title);
        Assert.Empty(rottenTomatoes.Calls);
    }

    [Fact]
    public async Task StreamPremieresAsync_AllViewFetchesOnlyMissingSharedMediaCache()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var filters = new CalendarFilters { ShowSeries = true, ShowMovies = true };
        var seriesKey = CacheKeyForPageMode(filters, CalendarPageMode.Series);
        var cache = new FakeCalendarCache();
        cache.ItemsByKey[(start, end, seriesKey)] =
        [
            new PremiereItem
            {
                CanonicalId = "series:101",
                Type = PremiereItemType.SeriesPremiere,
                MediaType = PremiereMediaType.Series,
                TmdbId = 101,
                Title = "Cached Series",
                PremiereDate = start,
                OriginalLanguage = "en"
            }
        ];
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 201,
                    Title = "Fresh Movie",
                    OriginalTitle = "Fresh Movie",
                    ReleaseDate = "2026-05-05",
                    PrimaryReleaseDate = "2026-05-05",
                    OriginalLanguage = "en"
                }
            ]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        var progress = new List<PremiereLoadProgress>();
        var items = await service.GetPremieresAsync(
            start,
            end,
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(progress.Add),
            filters: filters);

        Assert.Equal(["Cached Series", "Fresh Movie"], items.Select(item => item.Title));
        Assert.Empty(tmdb.TvCalls);
        Assert.NotEmpty(tmdb.MovieCalls);
        Assert.Contains(progress, update => update.FromCache && update.Items.Any(item => item.Title == "Cached Series"));
        // The series week was not fetched, so it keeps its own saving time.
        Assert.DoesNotContain(cache.SetCalls, call => call.CacheKey == seriesKey);
    }

    [Fact]
    public async Task AFailedMovieFetchFromTheAllViewLeavesTheSeriesWeekAlone()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var filters = new CalendarFilters { ShowSeries = true, ShowMovies = true };
        var seriesKey = CacheKeyForPageMode(filters, CalendarPageMode.Series);
        var cache = new FakeCalendarCache();
        cache.ItemsByKey[(start, end, seriesKey)] =
        [
            new PremiereItem
            {
                CanonicalId = "series:101",
                Type = PremiereItemType.SeriesPremiere,
                MediaType = PremiereMediaType.Series,
                TmdbId = 101,
                Title = "Cached Series",
                PremiereDate = start,
                OriginalLanguage = "en"
            }
        ];
        var tmdb = new FakeTmdbClient
        {
            MovieDetailExceptions = { [201] = new HttpRequestException("down") },
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 201,
                    Title = "Fresh Movie",
                    OriginalTitle = "Fresh Movie",
                    ReleaseDate = "2026-05-05",
                    PrimaryReleaseDate = "2026-05-05",
                    OriginalLanguage = "en"
                }
            ]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        await service.GetPremieresAsync(start, end, CancellationToken.None, filters: filters);

        Assert.DoesNotContain(seriesKey, cache.PartialKeys);
        Assert.DoesNotContain(cache.SetCalls, call => call.CacheKey == seriesKey);
        Assert.NotEmpty(cache.PartialKeys);
    }

    [Fact]
    public async Task GetPremieresAsync_WritesAllViewResultsToSharedSeriesAndMovieCaches()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var filters = new CalendarFilters { ShowSeries = true, ShowMovies = true };
        var seriesKey = CacheKeyForPageMode(filters, CalendarPageMode.Series);
        var movieKey = CacheKeyForPageMode(filters, CalendarPageMode.Movies);
        var allKey = PremiereDiscoveryCriteria.FromFilters(filters).CacheKey();
        var cache = new FakeCalendarCache();
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 101,
                    Name = "Fresh Series",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ],
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 201,
                    Title = "Fresh Movie",
                    ReleaseDate = "2026-05-05",
                    PrimaryReleaseDate = "2026-05-05",
                    OriginalLanguage = "en"
                }
            ]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        var items = await service.GetPremieresAsync(start, end, CancellationToken.None, filters: filters);

        Assert.Contains(items, item => item.Title == "Fresh Series");
        Assert.Contains(items, item => item.Title == "Fresh Movie");
        var seriesCall = Assert.Single(cache.SetCalls, call => call.CacheKey == seriesKey);
        var movieCall = Assert.Single(cache.SetCalls, call => call.CacheKey == movieKey);
        Assert.DoesNotContain(cache.SetCalls, call => call.CacheKey == allKey);
        Assert.All(seriesCall.Items, item => Assert.Equal(PremiereMediaType.Series, item.MediaType));
        Assert.All(movieCall.Items, item => Assert.Equal(PremiereMediaType.Movie, item.MediaType));
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotReuseCacheAcrossDifferentLegacyLanguageFilters()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var cache = new FakeCalendarCache();
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 301,
                    Name = "English Cache Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en"
                },
                new TmdbTvDiscoverItem
                {
                    Id = 302,
                    Name = "Dutch Cache Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "nl"
                }
            ]
        };
        var service = CreateService(tmdb, calendarCache: cache);

        var englishItems = await service.GetPremieresAsync(
            start,
            end,
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = true,
                ShowMovies = false,
                Language = LanguageFilter.English
            });
        var dutchItems = await service.GetPremieresAsync(
            start,
            end,
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = true,
                ShowMovies = false,
                Language = LanguageFilter.Dutch
            });

        Assert.Equal("English Cache Show", Assert.Single(englishItems).Title);
        Assert.Equal("Dutch Cache Show", Assert.Single(dutchItems).Title);
        Assert.Equal(2, cache.SetCalls.Select(call => call.CacheKey).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotReuseCacheAcrossDifferentLocalScoreRanges()
    {
        var start = new DateOnly(2026, 5, 4);
        var end = new DateOnly(2026, 5, 10);
        var cache = new FakeCalendarCache();
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 401,
                    Title = "High IMDb Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                },
                new TmdbMovieDiscoverItem
                {
                    Id = 402,
                    Title = "Mid IMDb Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        tmdb.MovieDetailsById[401] = new TmdbDetailsWithExtras
        {
            Id = 401,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000401" }
        };
        tmdb.MovieDetailsById[402] = new TmdbDetailsWithExtras
        {
            Id = 402,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000402" }
        };
        var omdb = new FakeOmdbClient();
        omdb.ItemsByImdbId["tt0000401"] = new OmdbItem { Response = "True", ImdbRating = "8.6" };
        omdb.ItemsByImdbId["tt0000402"] = new OmdbItem { Response = "True", ImdbRating = "6.2" };
        var service = CreateService(tmdb, omdb: omdb, calendarCache: cache);

        var highScoreItems = await service.GetPremieresAsync(
            start,
            end,
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = false,
                ShowMovies = true,
                ScoreSource = ScoreSource.Imdb,
                MinScore = 8
            });
        var midScoreItems = await service.GetPremieresAsync(
            start,
            end,
            CancellationToken.None,
            filters: new CalendarFilters
            {
                ShowSeries = false,
                ShowMovies = true,
                ScoreSource = ScoreSource.Imdb,
                MinScore = 5
            });

        Assert.Equal("High IMDb Movie", Assert.Single(highScoreItems).Title);
        Assert.Equal(["High IMDb Movie", "Mid IMDb Movie"], midScoreItems.Select(item => item.Title).Order());
        Assert.Equal(2, cache.SetCalls.Select(call => call.CacheKey).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task GetPremieresAsync_LimitsDaySourceFetchConcurrency()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieDelay = TimeSpan.FromMilliseconds(200)
        };
        var service = CreateService(tmdb, sourceFetchConcurrency: 2);
        var filters = new CalendarFilters
        {
            ShowSeries = false,
            ShowMovies = true
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(7, tmdb.MovieCalls.Count);
        Assert.InRange(tmdb.MaxConcurrentMovieDiscoveries, 1, 2);
    }

    [Fact]
    public async Task GetPremieresAsync_StartsExternalProvidersWhenPriorityTmdbMovieSlicesAreStillLoading()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieDelay = TimeSpan.FromSeconds(5)
        };
        var externalProvider = new FakeDiscoveryProvider();
        var service = CreateService(
            tmdb,
            discoveryProviders: [externalProvider],
            sourceTimeoutSeconds: 10,
            sourceFetchConcurrency: 2);
        var filters = new CalendarFilters
        {
            ShowSeries = false,
            ShowMovies = true,
            PriorityDate = new DateOnly(2026, 5, 4),
            MovieFilters =
            {
                OriginalLanguages = ["en", "nl"]
            }
        };
        using var cancellation = new CancellationTokenSource();

        var loadTask = service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            cancellation.Token,
            filters: filters);
        var startedTask = await Task.WhenAny(
            externalProvider.Started.Task,
            Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));

        await cancellation.CancelAsync();
        try
        {
            await loadTask;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Same(externalProvider.Started.Task, startedTask);
    }

    [Fact]
    public async Task GetPremieresAsync_CapsTmdbMovieSourceConcurrencyBelowBroadSourceConcurrency()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieDelay = TimeSpan.FromMilliseconds(200)
        };
        var service = CreateService(tmdb, sourceFetchConcurrency: 8);
        var filters = new CalendarFilters
        {
            ShowSeries = false,
            ShowMovies = true
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(7, tmdb.MovieCalls.Count);
        Assert.InRange(tmdb.MaxConcurrentMovieDiscoveries, 1, 2);
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotStartTvmazeScheduleDiscoveryForMovieOnlyLoads()
    {
        var tmdb = new FakeTmdbClient();
        var tvmaze = new FakeTvmazeClient();
        var service = CreateService(
            tmdb,
            tvmaze,
            discoveryProviders:
            [
                new TvmazeScheduleDiscoveryProvider(
                    tvmaze,
                    Microsoft.Extensions.Options.Options.Create(new TvmazeOptions
                    {
                        Enabled = true,
                        EnableScheduleDiscovery = true,
                        ScheduleCountries = ["US"]
                    }))
            ]);
        var filters = new CalendarFilters
        {
            ShowSeries = false,
            ShowMovies = true
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Empty(tvmaze.ScheduleCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_PassesSavedFiltersToTmdbDiscover()
    {
        var tmdb = new FakeTmdbClient
        {
            KeywordResults = [new TmdbKeyword { Id = 900, Name = "crime" }]
        };
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SortMode = PremiereSortMode.Score,
            SortDirection = SortDirection.Descending,
            ScoreSource = ScoreSource.Tmdb,
            MinScore = 6.5,
            MaxScore = 9,
            MinVoteCount = 25,
            SeriesFilters =
            {
                OriginalLanguages = ["nl"],
                GenreIds = [18],
                WatchRegion = "BE",
                SelectedSources = [SourceFilterValue.Provider(337, "Disney Plus")],
                MonetizationTypes = ["flatrate"],
                RuntimeMinMinutes = 20,
                RuntimeMaxMinutes = 80,
                KeywordText = "crime"
            }
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Single(tmdb.TvCalls);
        var call = tmdb.TvCalls.First();
        Assert.Empty(tmdb.MovieCalls);
        Assert.False(call.Filters.UseEpisodeAirDate);
        Assert.Equal("nl", call.Filters.OriginalLanguage);
        Assert.Equal("first_air_date.asc", call.Filters.SortBy);
        Assert.Equal([18], call.Filters.GenreIds);
        Assert.Equal("BE", call.Filters.WatchRegion);
        Assert.Equal([337], call.Filters.WatchProviderIds);
        Assert.Equal(["flatrate"], call.Filters.WatchMonetizationTypes);
        Assert.Equal(6.5, call.Filters.MinVoteAverage);
        Assert.Equal(9, call.Filters.MaxVoteAverage);
        Assert.Equal(25, call.Filters.MinVoteCount);
        Assert.Equal(20, call.Filters.RuntimeMinMinutes);
        Assert.Equal(80, call.Filters.RuntimeMaxMinutes);
        Assert.Equal([900], call.Filters.KeywordIds);
    }

    [Fact]
    public async Task GetPremieresAsync_FansOutTmdbDiscoveryForMultipleOriginalLanguages()
    {
        var tmdb = new FakeTmdbClient();
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly,
                OriginalLanguages = ["en", "nl"]
            }
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(["en", "nl"], tmdb.TvCalls.Select(call => call.Filters.OriginalLanguage).Order());
        Assert.Empty(tmdb.MovieCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_MergesNewSeriesResultsAcrossMultipleOriginalLanguages()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItemsByOriginalLanguage =
            {
                ["en"] =
                [
                    new TmdbTvDiscoverItem
                    {
                        Id = 101,
                        Name = "English Premiere",
                        FirstAirDate = "2026-05-04",
                        OriginalLanguage = "en",
                        OriginCountry = ["US"]
                    }
                ],
                ["nl"] =
                [
                    new TmdbTvDiscoverItem
                    {
                        Id = 102,
                        Name = "Dutch Premiere",
                        FirstAirDate = "2026-05-04",
                        OriginalLanguage = "nl",
                        OriginCountry = ["NL"]
                    }
                ]
            }
        };
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly,
                OriginalLanguages = ["en", "nl"]
            }
        };

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(["Dutch Premiere", "English Premiere"], items.Select(item => item.Title).Order());
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlyUsesSeasonOneEpisodeOneDateWhenItDiffersFromFirstAirDate()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 501,
                    Name = "Shifted Premiere",
                    FirstAirDate = "2026-05-25",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.SeasonOneEpisodeOneDatesById[501] = new DateOnly(2026, 5, 26);
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly
            }
        };

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: filters);

        var item = Assert.Single(items);
        Assert.Equal("Shifted Premiere", item.Title);
        Assert.Equal(new DateOnly(2026, 5, 26), item.PremiereDate);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
    }

    [Fact]
    public async Task GetPremieresAsync_NewSeriesOnlyExcludesTmdbSeriesWhenSeasonOneEpisodeOneFallsOutsideRequestedWindow()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 502,
                    Name = "Boundary Premiere",
                    FirstAirDate = "2026-05-31",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.SeasonOneEpisodeOneDatesById[502] = new DateOnly(2026, 6, 1);
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly
            }
        };

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 25),
            new DateOnly(2026, 5, 31),
            CancellationToken.None,
            filters: filters);

        Assert.Empty(items);
    }

    [Fact]
    public async Task GetPremieresAsync_FansOutEpisodeDiscoveryPerDayForMultipleOriginalLanguages()
    {
        var tmdb = new FakeTmdbClient();
        var service = CreateService(tmdb);
        var filters = new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.AllEpisodes,
                OriginalLanguages = ["en", "nl"]
            }
        };

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: filters);

        Assert.Equal(14, tmdb.TvCalls.Count);
        Assert.Equal(7, tmdb.TvCalls.Count(call => call.Filters.OriginalLanguage == "en"));
        Assert.Equal(7, tmdb.TvCalls.Count(call => call.Filters.OriginalLanguage == "nl"));
        Assert.All(tmdb.TvCalls, call => Assert.True(call.Filters.UseEpisodeAirDate));
        Assert.Empty(tmdb.MovieCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_TakesNothingFromAnOlderShowWithTheSameName()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems = [new TmdbTvDiscoverItem { Id = 12, Name = "Utopia", FirstAirDate = "2026-05-04", OriginalLanguage = "en" }]
        };
        tmdb.TvDetailsById[12] = new TmdbDetailsWithExtras { Id = 12, FirstAirDate = "2026-05-04", EpisodeRunTime = [45] };
        tmdb.SeasonOneEpisodeOneDatesById[12] = new DateOnly(2026, 5, 4);
        var tvmaze = new FakeTvmazeClient
        {
            TitleSearchResult = new TvmazeShow
            {
                Id = 5, Name = "Utopia", Premiered = "2013-01-15", Url = "https://www.tvmaze.com/shows/5/utopia",
                Image = new TvmazeImage { Original = "https://static.tvmaze.com/uploads/images/original_untouched/1/1.jpg" }
            }
        };
        var service = CreateService(tmdb, tvmaze: tvmaze);

        var item = Assert.Single(await service.GetPremieresAsync(new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 10),
            CancellationToken.None, filters: NewSeriesOnlyFilters()));

        Assert.Null(item.TvmazeUrl);
        Assert.Null(item.PosterUrl);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesTvmazeTitleSearchForSeriesArtworkWhenIdsAreMissing()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 11,
                    Name = "No Poster Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    VoteAverage = 6.5,
                    VoteCount = 4
                }
            ]
        };
        var tvmaze = new FakeTvmazeClient
        {
            TitleSearchResult = new TvmazeShow
            {
                Name = "No Poster Show",
                Image = new TvmazeImage
                {
                    Original = "https://static.tvmaze.com/uploads/images/original_untouched/1/1.jpg"
                }
            }
        };
        var service = CreateService(tmdb, tvmaze: tvmaze);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("https://static.tvmaze.com/uploads/images/original_untouched/1/1.jpg", item.PosterUrl);
        Assert.Equal("TVmaze image", item.ImageSource);
        Assert.Contains(tvmaze.SearchCalls, call => call.Title == "No Poster Show");
    }

    [Fact]
    public async Task GetPremieresAsync_ForwardsForceRefreshToSourceClients()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 12,
                    Name = "Force Refresh Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"],
                    VoteAverage = 7.2,
                    VoteCount = 9
                }
            ]
        };
        var tvmaze = new FakeTvmazeClient
        {
            TitleSearchResult = new TvmazeShow { Name = "Force Refresh Show" }
        };
        var service = CreateService(tmdb, tvmaze: tvmaze);

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            forceRefresh: true);

        Assert.All(tmdb.TvCalls, call => Assert.True(call.ForceRefresh));
        Assert.All(tmdb.TvDetailCalls, call => Assert.True(call.ForceRefresh));
        Assert.All(tvmaze.SearchCalls, call => Assert.True(call.ForceRefresh));
    }

    [Fact]
    public async Task GetPremieresAsync_KeepsExternalDiscoveryRowsThatCannotResolveToTmdbAsUnverified()
    {
        var tmdb = new FakeTmdbClient();
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Unmapped Show",
                    null,
                    "tt-unmapped",
                    9000,
                    "Fake")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Unverified, item.VerificationState);
        Assert.StartsWith("unverified:series:", item.CanonicalId, StringComparison.Ordinal);
        Assert.Equal("Unmapped Show", item.Title);
        Assert.Equal(new DateOnly(2026, 5, 4), item.PremiereDate);
        Assert.Equal(0, item.TmdbId);
        Assert.Equal("Could not match to TMDb yet", item.VerificationNote);
        Assert.Contains("Fake", item.SourceNames);
        Assert.Contains(tmdb.FindCalls, call => call.ExternalSource == "tvdb_id" && call.ExternalId == "9000");
        Assert.Contains(tmdb.FindCalls, call => call.ExternalSource == "imdb_id" && call.ExternalId == "tt-unmapped");
    }

    [Fact]
    public async Task GetPremieresAsync_AHiddenUnverifiedSeriesStaysHiddenWhenTmdbFindsIt()
    {
        var discovery = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Series, new DateOnly(2026, 5, 4), "Late Match", null, null, 9000, "Fake")]
        };
        var tmdb = new FakeTmdbClient();
        async Task<PremiereItem> LoadAsync() => Assert.Single(await CreateService(tmdb, discoveryProviders: [discovery]).GetPremieresAsync(
            new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 10), CancellationToken.None, filters: NewSeriesOnlyFilters()));

        var unverified = await LoadAsync();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "9000")] = 190;
        var verified = await LoadAsync();

        Assert.Equal(190, verified.TmdbId);
        var keys = HiddenTitleService.Keys([new HiddenTitle(HiddenTitleService.KeyFor(unverified), unverified.Title, unverified.ExternalCandidateKey)]);
        Assert.True(HiddenTitleService.IsHidden(verified, keys));
    }

    [Fact]
    public async Task GetPremieresAsync_AHiddenUnverifiedSeriesKeepsItsKeyWhenAnotherSourceKnowsTheTmdbNumber()
    {
        var day = new DateOnly(2026, 5, 4);
        ExternalPremiereCandidate Show(int? tmdbId, string source) => new(PremiereMediaType.Series, day, "Late Match", tmdbId, null, 9000, source);
        var schedule = new FakeDiscoveryProvider { DisplayName = "Schedule", Candidates = [Show(null, "TVmaze schedule")] };
        var simkl = new FakeDiscoveryProvider { DisplayName = "SIMKL", Candidates = [Show(190, "Simkl")] };
        var tmdb = new FakeTmdbClient();
        async Task<PremiereItem> LoadAsync(params IPremiereDiscoveryProvider[] providers) => Assert.Single(await CreateService(tmdb, discoveryProviders: providers)
            .GetPremieresAsync(day, day.AddDays(6), CancellationToken.None, filters: NewSeriesOnlyFilters()));

        var unverified = await LoadAsync(schedule);
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "9000")] = 190;
        var verified = await LoadAsync(schedule, simkl);

        Assert.Equal(unverified.ExternalCandidateKey, verified.ExternalCandidateKey);
    }

    [Fact]
    public async Task GetPremieresAsync_AHiddenUnverifiedSeriesStaysHiddenAfterItsDetailsAreCompleted()
    {
        var day = new DateOnly(2026, 5, 4);
        var discovery = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Series, day, "Late Match", null, null, 9000, "Fake")]
        };
        var tmdb = new FakeTmdbClient();
        tmdb.SeasonOneEpisodeOneDatesById[190] = day;
        var clock = new ItemCacheClock();
        var cache = ItemCacheCoordinator(new MemoryItemEnrichmentStore(clock), clock);
        async Task<PremiereItem> LoadAsync() => Assert.Single(await CreateService(tmdb, discoveryProviders: [discovery], itemEnrichmentCache: cache)
            .GetPremieresAsync(day, day.AddDays(6), CancellationToken.None, filters: NewSeriesOnlyFilters()));

        var unverified = await LoadAsync();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "9000")] = 190;
        var verified = await LoadAsync();

        Assert.Equal(190, verified.TmdbId);
        Assert.Equal(unverified.ExternalCandidateKey, verified.ExternalCandidateKey);
    }

    [Fact]
    public async Task GetPremieresAsync_CollapsesEquivalentUnverifiedExternalCandidatesAndUnionsSources()
    {
        var tmdb = new FakeTmdbClient();
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Unmapped Movie",
                    null,
                    null,
                    null,
                    "Watchmode",
                    ExternalProviderId: "watchmode-1"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Unmapped Movie",
                    null,
                    null,
                    null,
                    "Trakt",
                    ExternalProviderId: "trakt-2")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Unverified, item.VerificationState);
        Assert.Equal("Unmapped Movie", item.Title);
        Assert.Contains("Watchmode", item.SourceNames);
        Assert.Contains(item.Sources, source => source.Name == "Watchmode" && source.Kind == "schedule");
        Assert.DoesNotContain("Trakt", item.SourceNames);
        Assert.DoesNotContain(item.Sources, source => source.Name == "Trakt");
    }

    [Fact]
    public async Task GetPremieresAsync_SuppressesUnverifiedExternalCandidateMatchingVerifiedTitleAndDate()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 72,
                    Title = "Shared Title",
                    OriginalTitle = "Shared Title",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Shared Title",
                    null,
                    null,
                    null,
                    "Watchmode")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Verified, item.VerificationState);
        Assert.Equal("movie:72", item.CanonicalId);
        Assert.Contains("Watchmode", item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_SuppressesUnverifiedExternalCandidateMatchingVerifiedImdbId()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 76,
                    Title = "Verified IMDb Movie",
                    OriginalTitle = "Verified IMDb Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        tmdb.MovieDetailsById[76] = new TmdbDetailsWithExtras
        {
            Id = 76,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt-shared-imdb" }
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Provider IMDb Movie",
                    null,
                    "tt-shared-imdb",
                    null,
                    "Watchmode")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Verified, item.VerificationState);
        Assert.Equal("movie:76", item.CanonicalId);
        Assert.Equal("tt-shared-imdb", item.ImdbId);
        Assert.Contains("Watchmode", item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_StrictTitleSearchResolvesSingleExternalCandidateMatch()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieTitleSearchResults =
            [
                new TmdbTitleSearchResult
                {
                    Id = 73,
                    Title = "Fallback Movie",
                    OriginalTitle = "Fallback Movie",
                    ReleaseDate = "2026-05-04"
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Fallback Movie",
                    null,
                    null,
                    null,
                    "Watchmode")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Verified, item.VerificationState);
        Assert.Equal("movie:73", item.CanonicalId);
        Assert.Equal(73, item.TmdbId);
        Assert.Contains(tmdb.TitleSearchCalls, call =>
            call.MediaType == PremiereMediaType.Movie
            && call.Query == "Fallback Movie"
            && call.Year == 2026);
    }

    [Fact]
    public async Task GetPremieresAsync_StrictTitleSearchKeepsAmbiguousExternalCandidateUnverified()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieTitleSearchResults =
            [
                new TmdbTitleSearchResult
                {
                    Id = 74,
                    Title = "Ambiguous Movie",
                    OriginalTitle = "Ambiguous Movie",
                    ReleaseDate = "2026-05-04"
                },
                new TmdbTitleSearchResult
                {
                    Id = 75,
                    Title = "Ambiguous Movie",
                    OriginalTitle = "Ambiguous Movie",
                    ReleaseDate = "2026-07-01"
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Ambiguous Movie",
                    null,
                    null,
                    null,
                    "Watchmode")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Unverified, item.VerificationState);
        Assert.Equal(0, item.TmdbId);
        Assert.StartsWith("unverified:movie:", item.CanonicalId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPremieresAsync_WritesUnverifiedExternalCardsToWeekCache()
    {
        var cache = new FakeCalendarCache();
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Cached Unverified Movie",
                    null,
                    null,
                    null,
                    "Watchmode")
            ]
        };
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [discovery],
            calendarCache: cache);

        await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var setCall = Assert.Single(cache.SetCalls);
        var item = Assert.Single(setCall.Items);
        Assert.Equal(PremiereVerificationState.Unverified, item.VerificationState);
        Assert.Equal("Cached Unverified Movie", item.Title);
    }

    [Fact]
    public async Task GetPremieresAsync_ReportsTimedOutExternalIdResolutionAsAFailedSourceButKeepsTheResolvedCandidates()
    {
        var tmdb = new FakeTmdbClient();
        tmdb.FindResults[(PremiereMediaType.Series, "tvdb_id", "9002")] = 102;
        tmdb.FindExceptions[(PremiereMediaType.Series, "tvdb_id", "9001")] =
            new OperationCanceledException("TMDb find request timed out.");
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "External IDs",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Timed Out Show",
                    null,
                    null,
                    9001,
                    "External IDs"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Resolved Show",
                    null,
                    null,
                    9002,
                    "External IDs")
            ]
        };
        var cache = new FakeCalendarCache();
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            calendarCache: cache,
            enrichmentProgressBatchSize: 1);

        var updates = await CollectStreamAsync(service, new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 10), NewSeriesOnlyFilters());

        // The candidate whose lookup timed out gets no card and the source is reported failed with a retry time,
        // but the other candidate still resolves and stays on screen.
        var final = Assert.Single(updates, update => update.IsFinal);
        Assert.True(final.HasSourceErrors);
        Assert.NotNull(final.RetryAfterUtc);
        Assert.Contains(final.Items, item => item.Title == "Resolved Show" && item.VerificationState == PremiereVerificationState.Verified);
        Assert.DoesNotContain(final.Items, item => item.Title == "Timed Out Show");
        Assert.Empty(cache.SetCalls);
        Assert.Contains(tmdb.FindCalls, call => call.ExternalId == "9001");
        Assert.Contains(tmdb.FindCalls, call => call.ExternalId == "9002");
    }

    [Fact]
    public async Task GetPremieresAsync_DeduplicatesTmdbAndExternalDiscoveryRows()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 50,
                    Name = "Shared TMDb Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Shared External Show",
                    50,
                    null,
                    null,
                    "Fake")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal("tv:50", item.CanonicalId);
        Assert.Equal(PremiereItemType.SeriesPremiere, item.Type);
        Assert.Equal("Shared TMDb Show", item.Title);
        Assert.Contains("Fake", item.SourceNames);
        Assert.Contains(item.Sources, source => source.Name == "Fake" && source.Kind == "schedule");
    }

    [Fact]
    public async Task GetPremieresAsync_DeduplicatesMovieRowsAndKeepsExternalSourceAttribution()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 60,
                    Title = "Shared TMDb Movie",
                    OriginalTitle = "Shared TMDb Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Shared External Movie",
                    60,
                    null,
                    null,
                    "Fake")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal("movie:60", item.CanonicalId);
        Assert.Equal("Shared TMDb Movie", item.Title);
        Assert.Contains("Fake", item.SourceNames);
        Assert.Contains(item.Sources, source => source.Name == "Fake" && source.Kind == "schedule");
    }

    [Fact]
    public async Task GetPremieresAsync_UnionsSourcesFromEquivalentExternalMovieCandidates()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 61,
                    Title = "Shared Provider Movie",
                    OriginalTitle = "Shared Provider Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Watchmode releases",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 5),
                    "Shared Provider Movie",
                    61,
                    null,
                    null,
                    "Apple TV Store"),
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Shared Provider Movie",
                    61,
                    null,
                    null,
                    "Netflix")
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal("movie:61", item.CanonicalId);
        Assert.Equal(new DateOnly(2026, 5, 4), item.PremiereDate);
        Assert.Contains("Apple TV Store", item.SourceNames);
        Assert.Contains("Netflix", item.SourceNames);
        Assert.Contains(item.Sources, source => source.Name == "Apple TV Store" && source.Kind == "schedule");
        Assert.Contains(item.Sources, source => source.Name == "Netflix" && source.Kind == "schedule");
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsSeriesOnlyDiscoveryProviderForMovieOnlyFilters()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 61,
                    Title = "Movie Only",
                    OriginalTitle = "Movie Only",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        var tvmaze = new FakeTvmazeClient
        {
            ScheduleItems =
            [
                new TvmazeScheduleEpisode
                {
                    Airdate = "2026-05-04",
                    Show = new TvmazeShow
                    {
                        Id = 9001,
                        Name = "Series From Schedule",
                        Language = "English",
                        Externals = new TvmazeExternals { TheTvdb = 9001 }
                    }
                }
            ]
        };
        var tvmazeSchedules = new TvmazeScheduleDiscoveryProvider(
            tvmaze,
            Microsoft.Extensions.Options.Options.Create(new TvmazeOptions
            {
                Enabled = true,
                EnableScheduleDiscovery = true,
                ScheduleCountries = ["US"]
            }));
        var service = CreateService(
            tmdb,
            discoveryProviders: [tvmazeSchedules]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        Assert.Equal("Movie Only", Assert.Single(items).Title);
        Assert.Empty(tvmaze.ScheduleCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_RemovesGenericAirDateRowWhenExactEpisodeExistsForSameShowAndDay()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 51,
                    Name = "Shared Episode Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var discovery = new FakeDiscoveryProvider
        {
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Series,
                    new DateOnly(2026, 5, 4),
                    "Shared Episode Show",
                    51,
                    null,
                    null,
                    "Fake schedule",
                    IsSeriesEpisode: true,
                    EpisodeTitle: "Chapter One",
                    SeasonNumber: 1,
                    EpisodeNumber: 9)
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { SeriesFilters = { SeriesDateMode = SeriesDateMode.AllEpisodes } });

        var item = Assert.Single(items);
        Assert.Equal("tv:51:s01e09", item.CanonicalId);
        Assert.Equal(1, item.SeasonNumber);
        Assert.Equal(9, item.EpisodeNumber);
    }

    [Fact]
    public async Task GetPremieresAsync_CleansCachedGenericAirDateRowWhenExactEpisodeExistsForSameShowAndDay()
    {
        var cache = new FakeCalendarCache
        {
            Items =
            [
                new PremiereItem
                {
                    CanonicalId = "tv:52:air:20260504",
                    Type = PremiereItemType.SeriesEpisode,
                    MediaType = PremiereMediaType.Series,
                    TmdbId = 52,
                    Title = "Cached Episode Show",
                    PremiereDate = new DateOnly(2026, 5, 4),
                    EpisodeSource = "TMDb air date"
                },
                new PremiereItem
                {
                    CanonicalId = "tv:52:s01e09",
                    Type = PremiereItemType.SeriesEpisode,
                    MediaType = PremiereMediaType.Series,
                    TmdbId = 52,
                    Title = "Cached Episode Show",
                    PremiereDate = new DateOnly(2026, 5, 4),
                    EpisodeTitle = "Chapter One",
                    SeasonNumber = 1,
                    EpisodeNumber = 9,
                    EpisodeSource = "Fake schedule"
                }
            ]
        };
        var service = CreateService(new FakeTmdbClient(), calendarCache: cache);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { SeriesFilters = { SeriesDateMode = SeriesDateMode.AllEpisodes } });

        var item = Assert.Single(items);
        Assert.Equal("tv:52:s01e09", item.CanonicalId);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsFailedArtworkProviderWithoutBlankingWeek()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 60,
                    Name = "Resilient Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var service = CreateService(
            tmdb,
            artworkProviders: [new ThrowingArtworkProvider()]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("Resilient Show", item.Title);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsFailedOmdbRatingsWithoutDroppingItem()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 63,
                    Title = "Ratings Resilient Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[63] = new TmdbDetailsWithExtras
        {
            Id = 63,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000063" }
        };
        var omdb = new FakeOmdbClient { ThrowOnGet = true };
        var cache = new FakeCalendarCache();
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            omdb: omdb,
            calendarCache: cache);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("Ratings Resilient Movie", item.Title);
        Assert.Null(item.ImdbScore);
        Assert.DoesNotContain(reports, report => report.HasSourceErrors);
        Assert.DoesNotContain(reports, report => report.ProgressText?.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) == true);
        Assert.NotEmpty(cache.SetCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesImdbDatasetRatingsAndKeepsOmdbSupplementalScores()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 65,
                    Title = "Hybrid Rating Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[65] = new TmdbDetailsWithExtras
        {
            Id = 65,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000065" }
        };
        var omdb = new FakeOmdbClient();
        omdb.ItemsByImdbId["tt0000065"] = new OmdbItem
        {
            Response = "True",
            ImdbRating = "5.1",
            ImdbVotes = "100",
            Metascore = "71",
            Ratings =
            [
                new OmdbRating { Source = "Rotten Tomatoes", Value = "82%" }
            ]
        };
        var imdbRatings = new FakeImdbRatingsStore();
        imdbRatings.Items["tt0000065"] = new ImdbRatingRecord(
            "tt0000065",
            8.4,
            123456,
            DateTimeOffset.Parse("2026-05-09T10:00:00Z"));
        var service = CreateService(
            tmdb,
            omdb: omdb,
            imdbRatingsStore: imdbRatings);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(8.4, item.ImdbScore);
        Assert.Equal(123456, item.ImdbVoteCount);
        Assert.Equal(82, item.RottenTomatoesScore);
        Assert.Equal(71, item.MetacriticScore);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesRottenTomatoesFallbackWhenOmdbHasNoTomatometerScore()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 68,
                    Title = "Direct Tomatoes Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        tmdb.MovieDetailsById[68] = new TmdbDetailsWithExtras
        {
            Id = 68,
            ExternalIds = new TmdbExternalIds
            {
                ImdbId = "tt0000068",
                WikidataId = "Q680"
            }
        };
        var omdb = new FakeOmdbClient();
        omdb.ItemsByImdbId["tt0000068"] = new OmdbItem
        {
            Response = "True",
            ImdbRating = "7.1"
        };
        var rottenTomatoes = new FakeRottenTomatoesClient();
        rottenTomatoes.Scores[(PremiereMediaType.Movie, "Direct Tomatoes Movie", 2026, "Q680")] = new RottenTomatoesScores(87, null);
        var service = CreateService(
            tmdb,
            omdb: omdb,
            rottenTomatoes: rottenTomatoes);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(7.1, item.ImdbScore);
        Assert.Equal(87, item.RottenTomatoesScore);
        Assert.NotEmpty(rottenTomatoes.Calls);
        Assert.All(rottenTomatoes.Calls, call =>
        {
            Assert.Equal(PremiereMediaType.Movie, call.MediaType);
            Assert.Equal("Direct Tomatoes Movie", call.Title);
            Assert.Equal(2026, call.Year);
            Assert.Equal("Q680", call.WikidataId);
        });
    }

    [Fact]
    public async Task GetPremieresAsync_KeepsOmdbTomatometerScoreWhenPresent()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 69,
                    Title = "Omdb Tomatoes Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        tmdb.MovieDetailsById[69] = new TmdbDetailsWithExtras
        {
            Id = 69,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000069" }
        };
        var omdb = new FakeOmdbClient();
        omdb.ItemsByImdbId["tt0000069"] = new OmdbItem
        {
            Response = "True",
            Ratings = [new OmdbRating { Source = "Rotten Tomatoes", Value = "73%" }]
        };
        var rottenTomatoes = new FakeRottenTomatoesClient();
        rottenTomatoes.Scores[(PremiereMediaType.Movie, "Omdb Tomatoes Movie", 2026, null)] = new RottenTomatoesScores(91, 64);
        var service = CreateService(
            tmdb,
            omdb: omdb,
            rottenTomatoes: rottenTomatoes);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(73, item.RottenTomatoesScore);
        Assert.Equal(64, item.RottenTomatoesAudienceScore);
        Assert.NotEmpty(rottenTomatoes.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesExternalCandidateImdbRatingWhenRatingStoresHaveNoScore()
    {
        var tmdb = new FakeTmdbClient();
        tmdb.MovieDetailsById[66] = new TmdbDetailsWithExtras
        {
            Id = 66,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000066" }
        };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Candidate Rated Movie",
                    66,
                    "tt0000066",
                    null,
                    "Simkl",
                    ImdbScore: 7.6,
                    ImdbVoteCount: 987)
            ]
        };
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            imdbRatingsStore: new FakeImdbRatingsStore());

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(7.6, item.ImdbScore);
        Assert.Equal(987, item.ImdbVoteCount);
        Assert.DoesNotContain("Simkl", item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesExternalCandidateImdbIdWhenTmdbExternalIdsAreMissing()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 67,
                    Title = "Candidate Identified Movie",
                    ReleaseDate = "2026-05-04",
                    PrimaryReleaseDate = "2026-05-04",
                    OriginalLanguage = "en"
                }
            ]
        };
        tmdb.MovieDetailsById[67] = new TmdbDetailsWithExtras { Id = 67 };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Candidate Identified Movie",
                    67,
                    "tt0000067",
                    null,
                    "Simkl")
            ]
        };
        var imdbRatings = new FakeImdbRatingsStore();
        imdbRatings.Items["tt0000067"] = new ImdbRatingRecord(
            "tt0000067",
            8.1,
            4567,
            DateTimeOffset.Parse("2026-05-09T10:00:00Z"));
        var service = CreateService(
            tmdb,
            discoveryProviders: [discovery],
            imdbRatingsStore: imdbRatings);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("tt0000067", item.ImdbId);
        Assert.Equal("https://www.imdb.com/title/tt0000067/", item.ImdbUrl);
        Assert.Equal(8.1, item.ImdbScore);
        Assert.Equal(4567, item.ImdbVoteCount);
    }

    [Fact]
    public async Task GetPremieresAsync_PreservesImdbDataWhenDuplicateCanonicalItemsMerge()
    {
        var start = new DateOnly(2026, 5, 4);
        var richerCachedItem = new PremiereItem
        {
            CanonicalId = "movie:71",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 71,
            Title = "Duplicate Movie",
            PremiereDate = start,
            OriginalLanguage = "en",
            RuntimeMinutes = 101,
            TrailerUrl = "https://www.youtube.com/watch?v=duplicate",
            SourceNames = ["TMDb"],
            Sources = [new PremiereSource { Name = "TMDb", Kind = "metadata" }],
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var identifiedCachedItem = richerCachedItem with
        {
            ImdbId = "tt0000071",
            ImdbUrl = "https://www.imdb.com/title/tt0000071/",
            ImdbScore = 7.9,
            ImdbVoteCount = 900,
            RottenTomatoesScore = 78,
            MetacriticScore = 66,
            TrailerUrl = null,
            RuntimeMinutes = null,
            SourceNames = ["Simkl"],
            Sources = [new PremiereSource { Name = "Simkl", Kind = "schedule" }]
        };
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [richerCachedItem, identifiedCachedItem] });

        var items = await service.GetPremieresAsync(
            start,
            start.AddDays(6),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("tt0000071", item.ImdbId);
        Assert.Equal("https://www.imdb.com/title/tt0000071/", item.ImdbUrl);
        Assert.Equal(7.9, item.ImdbScore);
        Assert.Equal(900, item.ImdbVoteCount);
        Assert.Equal(78, item.RottenTomatoesScore);
        Assert.Equal(66, item.MetacriticScore);
        Assert.Contains("TMDb", item.SourceNames);
        Assert.Contains("Simkl", item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_PreservesUnverifiedImdbDataWhenMergingIntoVerifiedItem()
    {
        var start = new DateOnly(2026, 5, 4);
        var verifiedItem = new PremiereItem
        {
            CanonicalId = "movie:72",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 72,
            Title = "Provider Matched Movie",
            PremiereDate = start,
            OriginalLanguage = "en",
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var unverifiedItem = new PremiereItem
        {
            CanonicalId = "unverified:movie:provider-matched-movie",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 0,
            ImdbId = "tt0000072",
            ImdbUrl = "https://www.imdb.com/title/tt0000072/",
            VerificationState = PremiereVerificationState.Unverified,
            VerificationNote = "Could not match to TMDb yet",
            Title = "Provider Matched Movie",
            PremiereDate = start,
            OriginalLanguage = "en",
            ImdbScore = 8.2,
            ImdbVoteCount = 1200,
            SourceNames = ["Watchmode"],
            Sources = [new PremiereSource { Name = "Watchmode", Kind = "schedule" }],
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var service = CreateService(
            new FakeTmdbClient(),
            calendarCache: new FakeCalendarCache { Items = [verifiedItem, unverifiedItem] });

        var items = await service.GetPremieresAsync(
            start,
            start.AddDays(6),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal(PremiereVerificationState.Verified, item.VerificationState);
        Assert.Equal("tt0000072", item.ImdbId);
        Assert.Equal("https://www.imdb.com/title/tt0000072/", item.ImdbUrl);
        Assert.Equal(8.2, item.ImdbScore);
        Assert.Equal(1200, item.ImdbVoteCount);
        Assert.Contains("Watchmode", item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_HydratesCandidateImdbIdWhenReusingExpiredCacheEnrichment()
    {
        var start = new DateOnly(2026, 5, 4);
        var cachedItem = new PremiereItem
        {
            CanonicalId = "movie:73",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 73,
            Title = "Reused Cached Movie",
            PremiereDate = start,
            OriginalLanguage = "en",
            RuntimeMinutes = 90,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Simkl",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    start,
                    "Reused Cached Movie",
                    73,
                    "tt0000073",
                    null,
                    "Simkl")
            ]
        };
        var imdbRatings = new FakeImdbRatingsStore();
        imdbRatings.Items["tt0000073"] = new ImdbRatingRecord(
            "tt0000073",
            8.5,
            2222,
            DateTimeOffset.Parse("2026-05-09T10:00:00Z"));
        var service = CreateService(
            new FakeTmdbClient(),
            discoveryProviders: [discovery],
            calendarCache: new FakeCalendarCache { ExpiredItems = [cachedItem] },
            imdbRatingsStore: imdbRatings);

        var items = await service.GetPremieresAsync(
            start,
            start.AddDays(6),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("tt0000073", item.ImdbId);
        Assert.Equal(8.5, item.ImdbScore);
        Assert.Equal(2222, item.ImdbVoteCount);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsFailedTvmazeEnrichmentWithoutDroppingSeries()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 64,
                    Name = "TVmaze Resilient Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.TvDetailsById[64] = new TmdbDetailsWithExtras
        {
            Id = 64,
            ExternalIds = new TmdbExternalIds { TvdbId = 6400 }
        };
        var tvmaze = new FakeTvmazeClient { ThrowOnLookup = true, ThrowOnSearch = true };
        var cache = new FakeCalendarCache();
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(tmdb, tvmaze: tvmaze, calendarCache: cache);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("TVmaze Resilient Show", item.Title);
        Assert.Null(item.TvmazeUrl);
        Assert.DoesNotContain(reports, report => report.HasSourceErrors);
        Assert.DoesNotContain(reports, report => report.ProgressText?.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) == true);
        Assert.NotEmpty(cache.SetCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotCallExternalArtworkProvidersWhenTmdbPosterExists()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 70,
                    Name = "Poster Show",
                    FirstAirDate = "2026-05-04",
                    PosterPath = "/poster.jpg",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var artworkProvider = new RecordingArtworkProvider();
        var service = CreateService(
            tmdb,
            artworkProviders: [artworkProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("TMDb poster", item.ImageSource);
        Assert.Empty(artworkProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesOmdbPosterBeforeExternalArtworkProviders()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 71,
                    Title = "OMDb Poster Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[71] = new TmdbDetailsWithExtras
        {
            Id = 71,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000071" }
        };
        var omdb = new FakeOmdbClient
        {
            ItemsByImdbId =
            {
                ["tt0000071"] = new OmdbItem { Poster = "https://img.omdb.test/poster.jpg" }
            }
        };
        var artworkProvider = new RecordingArtworkProvider();
        var service = CreateService(
            tmdb,
            omdb: omdb,
            artworkProviders: [artworkProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("OMDb poster", item.ImageSource);
        Assert.Equal("https://img.omdb.test/poster.jpg", item.PosterUrl);
        Assert.Empty(artworkProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesTvmazeImageBeforeExternalArtworkProviders()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 72,
                    Name = "TVmaze Poster Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var tvmaze = new FakeTvmazeClient
        {
            TitleSearchResult = new TvmazeShow
            {
                Name = "TVmaze Poster Show",
                Image = new TvmazeImage { Original = "https://static.tvmaze.com/poster.jpg" }
            }
        };
        var artworkProvider = new RecordingArtworkProvider();
        var service = CreateService(
            tmdb,
            tvmaze: tvmaze,
            artworkProviders: [artworkProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(ArtworkSources.TvmazeImage, item.ImageSource);
        Assert.Equal("https://static.tvmaze.com/poster.jpg", item.PosterUrl);
        Assert.Empty(artworkProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_KeepsExactTvmazeMetadataWhenTitleSearchOnlyAddsImage()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 73,
                    Name = "Exact TVmaze Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.TvDetailsById[73] = new TmdbDetailsWithExtras
        {
            Id = 73,
            ExternalIds = new TmdbExternalIds { TvdbId = 7300 }
        };
        var tvmaze = new FakeTvmazeClient
        {
            LookupResult = new TvmazeShow
            {
                Id = 7300,
                Name = "Exact TVmaze Show",
                Network = new TvmazeChannel { Name = "Exact Network" },
                AverageRuntime = 44
            },
            TitleSearchResult = new TvmazeShow
            {
                Id = 9999,
                Name = "Wrong TVmaze Show",
                Network = new TvmazeChannel { Name = "Wrong Network" },
                Image = new TvmazeImage { Original = "https://static.tvmaze.com/exact-poster.jpg" }
            }
        };
        var service = CreateService(tmdb, tvmaze: tvmaze);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("Exact Network", item.NetworkName);
        Assert.Equal(44, item.RuntimeMinutes);
        Assert.Equal("https://static.tvmaze.com/exact-poster.jpg", item.PosterUrl);
        Assert.Equal(ArtworkSources.TvmazeImage, item.ImageSource);
    }

    [Fact]
    public async Task GetPremieresAsync_StopsExternalArtworkLookupAfterFirstCandidate()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 74,
                    Name = "Fallback Poster Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var firstProvider = new RecordingArtworkProvider(new ArtworkCandidate("https://assets.fanart.tv/first.jpg", ArtworkSources.Fanart));
        var secondProvider = new RecordingArtworkProvider(new ArtworkCandidate("https://artworks.thetvdb.com/second.jpg", ArtworkSources.TheTvdb));
        var service = CreateService(
            tmdb,
            artworkProviders: [firstProvider, secondProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(ArtworkSources.Fanart, item.ImageSource);
        Assert.Single(firstProvider.Calls);
        Assert.Empty(secondProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_ContinuesExternalArtworkLookupPastFailureAndNullCandidate()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 75,
                    Name = "Resilient Fallback Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var throwingProvider = new RecordingArtworkProvider(exception: new InvalidOperationException("Artwork outage."));
        var emptyProvider = new RecordingArtworkProvider(returnCandidate: false);
        var candidateProvider = new RecordingArtworkProvider(new ArtworkCandidate("https://assets.fanart.tv/recovered.jpg", ArtworkSources.Fanart));
        var laterProvider = new RecordingArtworkProvider(new ArtworkCandidate("https://artworks.thetvdb.com/later.jpg", ArtworkSources.TheTvdb));
        var service = CreateService(
            tmdb,
            artworkProviders: [throwingProvider, emptyProvider, candidateProvider, laterProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(ArtworkSources.Fanart, item.ImageSource);
        Assert.Single(throwingProvider.Calls);
        Assert.Single(emptyProvider.Calls);
        Assert.Single(candidateProvider.Calls);
        Assert.Empty(laterProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_ContinuesExternalArtworkLookupPastProviderTimeout()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 76,
                    Name = "Timeout Fallback Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var timeoutProvider = new RecordingArtworkProvider(
            exception: new OperationCanceledException("Provider request timed out."));
        var candidateProvider = new RecordingArtworkProvider(
            new ArtworkCandidate("https://assets.fanart.tv/after-timeout.jpg", ArtworkSources.Fanart));
        var service = CreateService(
            tmdb,
            artworkProviders: [timeoutProvider, candidateProvider]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal(ArtworkSources.Fanart, item.ImageSource);
        Assert.Equal("https://assets.fanart.tv/after-timeout.jpg", item.PosterUrl);
        Assert.Single(timeoutProvider.Calls);
        Assert.Single(candidateProvider.Calls);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesTmdbBackdropWhenNoPosterCandidateExists()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 77,
                    Name = "Backdrop Show",
                    FirstAirDate = "2026-05-04",
                    BackdropPath = "/backdrop.jpg",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        var service = CreateService(
            tmdb,
            artworkProviders: [new RecordingArtworkProvider(returnCandidate: false)]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Equal("TMDb backdrop", item.ImageSource);
        Assert.EndsWith("/w780/backdrop.jpg", item.PosterUrl);
    }

    [Fact]
    public async Task GetPremieresAsync_OrdersWatchProviderSourcesByConfiguredRegions()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 80,
                    Title = "Regional Providers",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[80] = new TmdbDetailsWithExtras
        {
            Id = 80,
            WatchProviders = new TmdbWatchProviders
            {
                Results = new Dictionary<string, TmdbWatchProviderRegion>
                {
                    ["US"] = new TmdbWatchProviderRegion
                    {
                        Flatrate = [new TmdbWatchProvider { ProviderName = "US Stream", DisplayPriority = 1 }]
                    },
                    ["BE"] = new TmdbWatchProviderRegion
                    {
                        Flatrate = [new TmdbWatchProvider { ProviderName = "Belgian Stream", DisplayPriority = 1 }]
                    },
                    ["AU"] = new TmdbWatchProviderRegion
                    {
                        Flatrate = [new TmdbWatchProvider { ProviderName = "Australian Stream", DisplayPriority = 1 }]
                    },
                    ["GB"] = new TmdbWatchProviderRegion
                    {
                        Flatrate = [new TmdbWatchProvider { ProviderName = "UK Stream", DisplayPriority = 1 }]
                    }
                }
            }
        };
        var service = CreateService(tmdb, sourceRegions: ["BE", "US", "GB", "AU"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal(
            ["Belgian Stream", "US Stream", "UK Stream", "Australian Stream"],
            item.SourceNames);
    }

    [Fact]
    public async Task GetPremieresAsync_UsesWatchmodeSourcesWhenTmdbWatchProvidersAreMissing()
    {
        var tmdb = new FakeTmdbClient
        {
            TvItems =
            [
                new TmdbTvDiscoverItem
                {
                    Id = 82,
                    Name = "Watchmode Show",
                    FirstAirDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.TvDetailsById[82] = new TmdbDetailsWithExtras
        {
            Id = 82,
            ExternalIds = new TmdbExternalIds { ImdbId = "tt0000082" }
        };
        var watchmode = new FakeWatchmodeClient
        {
            Sources =
            [
                new PremiereSource { Name = "Watchmode Stream", Id = 501, Kind = "flatrate" }
            ]
        };
        var service = CreateService(
            tmdb,
            watchmode: watchmode,
            sourceRegions: ["BE", "NL"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: NewSeriesOnlyFilters());

        var item = Assert.Single(items);
        Assert.Contains("Watchmode Stream", item.SourceNames);
        var call = Assert.Single(watchmode.SourceCalls);
        Assert.Equal(PremiereMediaType.Series, call.MediaType);
        Assert.Equal(82, call.TmdbId);
        Assert.Equal("tt0000082", call.ImdbId);
        Assert.Equal(["BE", "NL"], call.Regions);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsWatchmodeSourcesWhenTmdbWatchProvidersExist()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 83,
                    Title = "TMDb Provider Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[83] = new TmdbDetailsWithExtras
        {
            Id = 83,
            WatchProviders = new TmdbWatchProviders
            {
                Results = new Dictionary<string, TmdbWatchProviderRegion>
                {
                    ["BE"] = new TmdbWatchProviderRegion
                    {
                        Flatrate = [new TmdbWatchProvider { ProviderName = "TMDb Stream", DisplayPriority = 1 }]
                    }
                }
            }
        };
        var watchmode = new FakeWatchmodeClient
        {
            Sources =
            [
                new PremiereSource { Name = "Watchmode Stream", Id = 501, Kind = "flatrate" }
            ]
        };
        var service = CreateService(tmdb, watchmode: watchmode, sourceRegions: ["BE"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal(["TMDb Stream"], item.SourceNames);
        Assert.Empty(watchmode.SourceCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_DoesNotUseWatchmodeAvailabilityFallbackForExternalCandidates()
    {
        var discovery = new FakeDiscoveryProvider
        {
            DisplayName = "Trakt",
            Candidates =
            [
                new ExternalPremiereCandidate(
                    PremiereMediaType.Movie,
                    new DateOnly(2026, 5, 4),
                    "Trakt Movie",
                    84,
                    null,
                    null,
                    "Trakt",
                    OriginalLanguage: "en")
            ]
        };
        var watchmode = new FakeWatchmodeClient
        {
            Sources =
            [
                new PremiereSource { Name = "Watchmode Stream", Id = 501, Kind = "flatrate" }
            ]
        };
        var service = CreateService(
            new FakeTmdbClient(),
            watchmode: watchmode,
            discoveryProviders: [discovery],
            sourceRegions: ["BE"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("Trakt Movie", item.Title);
        Assert.Empty(item.SourceNames);
        Assert.Empty(watchmode.SourceCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsFailedWatchmodeAvailabilityWithoutDroppingItem()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 92,
                    Title = "Watchmode Resilient Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[92] = new TmdbDetailsWithExtras { Id = 92 };
        var watchmode = new FakeWatchmodeClient { ThrowOnSources = true };
        var cache = new FakeCalendarCache();
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            watchmode: watchmode,
            calendarCache: cache,
            sourceRegions: ["US"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("Watchmode Resilient Movie", item.Title);
        Assert.DoesNotContain(reports, report => report.HasSourceErrors);
        Assert.DoesNotContain(
            reports,
            report => report.ProgressText?.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) == true);
        Assert.NotEmpty(cache.SetCalls);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsTimedOutWatchmodeAvailabilityWithoutDroppingItem()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 93,
                    Title = "Watchmode Timeout Movie",
                    ReleaseDate = "2026-05-04",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ]
        };
        tmdb.MovieDetailsById[93] = new TmdbDetailsWithExtras { Id = 93 };
        var watchmode = new FakeWatchmodeClient
        {
            SourcesException = new OperationCanceledException("Watchmode request timed out.")
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(
            tmdb,
            watchmode: watchmode,
            sourceRegions: ["US"]);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("Watchmode Timeout Movie", item.Title);
        Assert.DoesNotContain(reports, report => report.HasSourceErrors);
    }

    [Fact]
    public async Task GetPremieresAsync_SkipsTimedOutTmdbDetailEnrichmentWithoutDroppingItem()
    {
        var tmdb = new FakeTmdbClient
        {
            MovieItems =
            [
                new TmdbMovieDiscoverItem
                {
                    Id = 94,
                    Title = "Detail Timeout Movie",
                    ReleaseDate = "2026-05-04",
                    Overview = "Discover overview survives.",
                    OriginalLanguage = "en",
                    OriginCountry = ["US"]
                }
            ],
            MovieDetailExceptions =
            {
                [94] = new OperationCanceledException("TMDb detail request timed out.")
            }
        };
        var reports = new List<PremiereLoadProgress>();
        var service = CreateService(tmdb);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            progress: new RecordingProgress<PremiereLoadProgress>(reports.Add),
            filters: new CalendarFilters { ShowSeries = false, ShowMovies = true });

        var item = Assert.Single(items);
        Assert.Equal("Detail Timeout Movie", item.Title);
        Assert.Equal("Discover overview survives.", item.Overview);
        Assert.DoesNotContain(reports, report => report.HasSourceErrors);
    }

    [Fact]
    public async Task GetPremieresAsync_MergesDuplicateSourceAttributionFromCachedRows()
    {
        var cache = new FakeCalendarCache
        {
            Items =
            [
                new PremiereItem
                {
                    CanonicalId = "tv:42",
                    Type = PremiereItemType.SeriesPremiere,
                    MediaType = PremiereMediaType.Series,
                    TmdbId = 42,
                    Title = "Shared Show",
                    PremiereDate = new DateOnly(2026, 5, 4),
                    EpisodeSource = "TMDb air date",
                    SourceNames = ["TMDb"],
                    Sources =
                    [
                        new PremiereSource { Name = "TMDb", Kind = "calendar" }
                    ]
                },
                new PremiereItem
                {
                    CanonicalId = "tv:42",
                    Type = PremiereItemType.SeriesPremiere,
                    MediaType = PremiereMediaType.Series,
                    TmdbId = 42,
                    Title = "Shared Show",
                    PremiereDate = new DateOnly(2026, 5, 4),
                    EpisodeSource = "TVmaze",
                    SourceNames = ["TVmaze"],
                    Sources =
                    [
                        new PremiereSource { Name = "TVmaze", Kind = "schedule" }
                    ]
                }
            ]
        };
        var service = CreateService(new FakeTmdbClient(), calendarCache: cache);

        var items = await service.GetPremieresAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None,
            filters: new CalendarFilters());

        var item = Assert.Single(items);
        Assert.Equal("tv:42", item.CanonicalId);
        Assert.Contains("TMDb", item.SourceNames);
        Assert.Contains("TVmaze", item.SourceNames);
        Assert.Contains(item.Sources, source => source.Name == "TMDb");
        Assert.Contains(item.Sources, source => source.Name == "TVmaze");
    }

    private static PremiereService CreateService(
        FakeTmdbClient tmdb,
        FakeTvmazeClient? tvmaze = null,
        IOmdbClient? omdb = null,
        IWatchmodeClient? watchmode = null,
        IEnumerable<IArtworkProvider>? artworkProviders = null,
        IEnumerable<IPremiereDiscoveryProvider>? discoveryProviders = null,
        ICalendarCache? calendarCache = null,
        IImdbRatingsStore? imdbRatingsStore = null,
        IRottenTomatoesClient? rottenTomatoes = null,
        string[]? sourceRegions = null,
        int sourceTimeoutSeconds = 120,
        int sourceFetchConcurrency = 4,
        int enrichmentProgressBatchSize = 10,
        IProviderWorkScheduler? workScheduler = null,
        PremiereTelemetry? telemetry = null,
        int maxEnrichmentConcurrency = 16,
        ScoreBackfillService? scoreBackfill = null,
        MissingExternalIdRepairService? missingExternalIdRepair = null,
        ItemEnrichmentCacheCoordinator? itemEnrichmentCache = null)
    {
        return new PremiereService(
            tmdb,
            omdb ?? new FakeOmdbClient(),
            tvmaze ?? new FakeTvmazeClient(),
            watchmode ?? new FakeWatchmodeClient(),
            calendarCache ?? new NullCalendarCache(),
            new TrailerSelector(),
            new RatingMapper(),
            artworkProviders ?? [],
            discoveryProviders ?? [],
            Microsoft.Extensions.Options.Options.Create(new TmdbOptions
            {
                SourceRegions = sourceRegions ?? [],
                SourceTimeoutSeconds = sourceTimeoutSeconds,
                SourceFetchConcurrency = sourceFetchConcurrency,
                EnrichmentProgressBatchSize = enrichmentProgressBatchSize,
                MaxEnrichmentConcurrency = maxEnrichmentConcurrency
            }),
            NullLogger<PremiereService>.Instance,
            imdbRatingsStore,
            providerCacheStateStore: null,
            rottenTomatoesClient: rottenTomatoes,
            scoreBackfillService: scoreBackfill,
            missingExternalIdRepairService: missingExternalIdRepair,
            workScheduler: workScheduler,
            telemetry: telemetry,
            itemEnrichmentCache: itemEnrichmentCache);
    }

    private static string CacheKeyForPageMode(CalendarFilters filters, CalendarPageMode pageMode)
    {
        var pageFilters = CalendarFilterState.Clone(filters);
        CalendarFilterState.ApplyPageMode(pageFilters, pageMode);
        CalendarFilterState.Normalize(pageFilters);
        return PremiereDiscoveryCriteria.FromFilters(pageFilters).CacheKey();
    }

    private static CalendarFilters NewSeriesOnlyFilters()
    {
        return new CalendarFilters
        {
            SeriesFilters =
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly
            }
        };
    }

    private sealed class FakeTmdbClient : ITmdbClient
    {
        public IReadOnlyList<TmdbTvDiscoverItem> TvItems { get; init; } = [];
        public Dictionary<string, IReadOnlyList<TmdbTvDiscoverItem>> TvItemsByOriginalLanguage { get; init; } = [];
        public IReadOnlyList<TmdbMovieDiscoverItem> MovieItems { get; init; } = [];
        public IReadOnlyList<TmdbDiscoverBatch<TmdbMovieDiscoverItem>>? MovieStreamBatches { get; init; }
        public bool FilterMovieItemsByDate { get; init; }
        public IReadOnlyList<TmdbDiscoverBatch<TmdbTvDiscoverItem>>? TvStreamBatches { get; init; }
        public TimeSpan? TvDetailDelay { get; init; }
        public TimeSpan? MovieDelay { get; init; }
        public TimeSpan? MovieDetailDelay { get; init; }
        public Func<int, CancellationToken, Task<TmdbDetailsWithExtras?>>? MovieDetailOverride { get; init; }
        public IReadOnlyList<TmdbKeyword> KeywordResults { get; init; } = [];
        public Dictionary<int, TmdbDetailsWithExtras> TvDetailsById { get; } = [];
        public Dictionary<int, TmdbDetailsWithExtras> MovieDetailsById { get; } = [];
        public Dictionary<int, Exception> MovieDetailExceptions { get; init; } = [];
        public Dictionary<int, Exception> TvDetailExceptions { get; init; } = [];
        public ConcurrentBag<DiscoverCall> TvCalls { get; } = [];
        public ConcurrentBag<NetworkDiscoverCall> TvNetworkCalls { get; } = [];
        public ConcurrentBag<DiscoverCall> MovieCalls { get; } = [];
        public IReadOnlyList<TmdbTitleSearchResult> MovieTitleSearchResults { get; init; } = [];
        public IReadOnlyList<TmdbTitleSearchResult> TvTitleSearchResults { get; init; } = [];
        public ConcurrentBag<TitleSearchCall> TitleSearchCalls { get; } = [];
        public Dictionary<int, DateOnly> SeasonOneEpisodeOneDatesById { get; } = [];
        public HashSet<int> MissingSeasonOneIds { get; } = [];
        public HashSet<int> MissingTvDetailsIds { get; } = [];
        public ConcurrentBag<SeasonDetailCall> TvSeasonDetailCalls { get; } = [];
        private int _activeMovieDiscoveries;
        private int _maxConcurrentMovieDiscoveries;
        public int MaxConcurrentMovieDiscoveries => _maxConcurrentMovieDiscoveries;
        public Dictionary<(PremiereMediaType MediaType, string Source, string ExternalId), int?> FindResults { get; } = [];
        public Dictionary<(PremiereMediaType MediaType, string Source, string ExternalId), Exception> FindExceptions { get; } = [];
        public Exception? MovieDiscoveryException { get; init; }

        public Task<IReadOnlyList<TmdbTvDiscoverItem>> DiscoverTvAsync(
            DateOnly start,
            DateOnly end,
            TmdbDiscoverFilters filters,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            TvCalls.Add(new DiscoverCall(filters, forceRefresh));
            var tvItems = !string.IsNullOrWhiteSpace(filters.OriginalLanguage)
                && TvItemsByOriginalLanguage.TryGetValue(filters.OriginalLanguage, out var languageItems)
                    ? languageItems
                    : TvItems;
            if (!filters.UseEpisodeAirDate)
            {
                return Task.FromResult(tvItems);
            }

            var airDate = start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult<IReadOnlyList<TmdbTvDiscoverItem>>(
                tvItems.Where(item => string.Equals(item.FirstAirDate, airDate, StringComparison.Ordinal)).ToArray());
        }

        public async IAsyncEnumerable<TmdbDiscoverBatch<TmdbTvDiscoverItem>> StreamDiscoverTvAsync(
            DateOnly start,
            DateOnly end,
            TmdbDiscoverFilters filters,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            if (TvStreamBatches is not null)
            {
                TvCalls.Add(new DiscoverCall(filters, forceRefresh));
                foreach (var batch in TvStreamBatches)
                {
                    yield return batch;
                    await Task.Yield();
                }

                yield break;
            }

            var items = await DiscoverTvAsync(start, end, filters, cancellationToken, forceRefresh);
            yield return new TmdbDiscoverBatch<TmdbTvDiscoverItem>(1, 1, 1, items.Count, items);
        }

        public Task<IReadOnlyList<TmdbTvDiscoverItem>> DiscoverTvByNetworksAsync(
            DateOnly start,
            DateOnly end,
            IReadOnlyList<int> networkIds,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            TvNetworkCalls.Add(new NetworkDiscoverCall(networkIds.ToArray(), forceRefresh));
            return Task.FromResult<IReadOnlyList<TmdbTvDiscoverItem>>([]);
        }

        public async Task<IReadOnlyList<TmdbMovieDiscoverItem>> DiscoverMoviesAsync(
            DateOnly start,
            DateOnly end,
            TmdbDiscoverFilters filters,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            MovieCalls.Add(new DiscoverCall(filters, forceRefresh));
            if (MovieDiscoveryException is not null) throw MovieDiscoveryException;
            var active = Interlocked.Increment(ref _activeMovieDiscoveries);
            var currentMax = Volatile.Read(ref _maxConcurrentMovieDiscoveries);
            while (active > currentMax)
            {
                var observed = Interlocked.CompareExchange(ref _maxConcurrentMovieDiscoveries, active, currentMax);
                if (observed == currentMax)
                {
                    break;
                }

                currentMax = observed;
            }

            if (MovieDelay is { } delay)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeMovieDiscoveries);
                }
            }
            else
            {
                Interlocked.Decrement(ref _activeMovieDiscoveries);
            }

            return FilterMovieItemsByDate
                ? MovieItems.Where(item => DateOnly.TryParse(item.ReleaseDate, out var date) && date >= start && date <= end).ToArray()
                : MovieItems;
        }

        public async IAsyncEnumerable<TmdbDiscoverBatch<TmdbMovieDiscoverItem>> StreamDiscoverMoviesAsync(
            DateOnly start,
            DateOnly end,
            TmdbDiscoverFilters filters,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            if (MovieStreamBatches is not null)
            {
                foreach (var batch in MovieStreamBatches) { yield return batch; await Task.Yield(); }
                yield break;
            }
            var items = await DiscoverMoviesAsync(start, end, filters, cancellationToken, forceRefresh);
            yield return new TmdbDiscoverBatch<TmdbMovieDiscoverItem>(1, 1, 1, items.Count, items);
        }

        public ConcurrentBag<DetailCall> TvDetailCalls { get; } = [];
        public ConcurrentBag<DetailCall> MovieDetailCalls { get; } = [];

        public Task<TmdbDetailsWithExtras?> GetTvDetailsAsync(int id, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            TvDetailCalls.Add(new DetailCall(id, forceRefresh));
            if (TvDetailDelay is { } delay)
            {
                return DelayTvDetailsAsync(id, delay, cancellationToken);
            }

            return Task.FromResult(CreateTvDetails(id));
        }

        private TmdbDetailsWithExtras? CreateTvDetails(int id)
        {
            if (TvDetailExceptions.TryGetValue(id, out var exception)) throw exception;
            if (MissingTvDetailsIds.Contains(id)) return null;
            if (TvDetailsById.TryGetValue(id, out var details))
            {
                return details;
            }

            return new TmdbDetailsWithExtras
            {
                Id = id,
                Videos = new TmdbVideoResponse
                {
                    Results =
                    [
                        new TmdbVideo
                        {
                            Site = "YouTube",
                            Type = "Trailer",
                            Key = "series-trailer",
                            Official = true
                        }
                    ]
                }
            };
        }

        private async Task<TmdbDetailsWithExtras?> DelayTvDetailsAsync(int id, TimeSpan delay, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return CreateTvDetails(id);
        }

        public Task<TmdbSeasonDetails?> GetTvSeasonDetailsAsync(
            int id,
            int seasonNumber,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            TvSeasonDetailCalls.Add(new SeasonDetailCall(id, seasonNumber, forceRefresh));
            // Like the real client: null means TMDb confirmed that the season does not exist, every other miss is a failure.
            if (MissingSeasonOneIds.Contains(id)) return Task.FromResult<TmdbSeasonDetails?>(null);
            if (seasonNumber != 1 || !SeasonOneEpisodeOneDatesById.TryGetValue(id, out var airDate))
            {
                return Task.FromException<TmdbSeasonDetails?>(new ExternalApiException("TMDb TV season details failed."));
            }

            return Task.FromResult<TmdbSeasonDetails?>(new TmdbSeasonDetails
            {
                Episodes =
                [
                    new TmdbEpisodeDetails
                    {
                        SeasonNumber = 1,
                        EpisodeNumber = 1,
                        AirDate = airDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    }
                ]
            });
        }

        public async Task<TmdbDetailsWithExtras?> GetMovieDetailsAsync(int id, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            MovieDetailCalls.Add(new DetailCall(id, forceRefresh));
            if (MovieDetailOverride is { } getDetails) return await getDetails(id, cancellationToken);
            if (MovieDetailDelay is { } delay) await Task.Delay(delay, cancellationToken);
            if (MovieDetailExceptions.TryGetValue(id, out var exception))
            {
                throw exception;
            }

            return MovieDetailsById.TryGetValue(id, out var details) ? details : null;
        }

        public Task<int?> FindTmdbIdByExternalIdAsync(
            PremiereMediaType mediaType,
            string externalId,
            string externalSource,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            FindCalls.Add(new FindCall(mediaType, externalId, externalSource, forceRefresh));
            if (FindExceptions.TryGetValue((mediaType, externalSource, externalId), out var exception))
            {
                throw exception;
            }

            return Task.FromResult(FindResults.GetValueOrDefault((mediaType, externalSource, externalId)));
        }

        public Task<IReadOnlyList<TmdbTitleSearchResult>> SearchTitlesAsync(
            PremiereMediaType mediaType,
            string query,
            int? year,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            TitleSearchCalls.Add(new TitleSearchCall(mediaType, query, year, forceRefresh));
            return Task.FromResult(mediaType == PremiereMediaType.Movie
                ? MovieTitleSearchResults
                : TvTitleSearchResults);
        }

        public Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(PremiereMediaType mediaType, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbGenre>>([]);
        }

        public Task<IReadOnlyList<TmdbConfigurationLanguage>> GetLanguagesAsync(CancellationToken cancellationToken, bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbConfigurationLanguage>>([]);
        }

        public Task<IReadOnlyList<TmdbConfigurationCountry>> GetCountriesAsync(CancellationToken cancellationToken, bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbConfigurationCountry>>([]);
        }

        public Task<IReadOnlyList<TmdbWatchProvider>> GetWatchProvidersAsync(
            PremiereMediaType mediaType,
            string region,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbWatchProvider>>([]);
        }

        public Task<TmdbCertificationResponse?> GetCertificationsAsync(
            PremiereMediaType mediaType,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<TmdbCertificationResponse?>(null);
        }

        public Task<IReadOnlyList<TmdbKeyword>> SearchKeywordsAsync(
            string query,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult(KeywordResults);
        }

        public Task<IReadOnlyList<TmdbChangedItem>> GetChangedMovieIdsAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbChangedItem>>([]);
        }

        public Task<IReadOnlyList<TmdbChangedItem>> GetChangedTvIdsAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TmdbChangedItem>>([]);
        }

        public ConcurrentBag<FindCall> FindCalls { get; } = [];
    }

    private sealed class FakeOmdbClient : IOmdbClient
    {
        public ConcurrentBag<string> Calls { get; } = [];
        public Dictionary<string, OmdbItem> ItemsByImdbId { get; } = [];
        public bool ThrowOnGet { get; init; }

        public Task<OmdbItem?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            Calls.Add(imdbId);
            if (ThrowOnGet)
            {
                throw new ExternalApiException("OMDb failed.");
            }

            return Task.FromResult(ItemsByImdbId.GetValueOrDefault(imdbId));
        }
    }

    private sealed class FakeImdbRatingsStore : IImdbRatingsStore
    {
        public Dictionary<string, ImdbRatingRecord> Items { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<ImdbRatingRecord?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Items.GetValueOrDefault(imdbId));
        }

        public Task ReplaceAllAsync(
            IEnumerable<ImdbRatingRecord> ratings,
            DateTimeOffset importedAtUtc,
            CancellationToken cancellationToken)
        {
            Items.Clear();
            foreach (var rating in ratings)
            {
                Items[rating.ImdbId] = rating;
            }

            return Task.CompletedTask;
        }

        public Task<ImdbDatasetState> GetStateAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new ImdbDatasetState(null, Items.Count, null));
        }

        public Task SaveStateAsync(ImdbDatasetState state, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRottenTomatoesClient : IRottenTomatoesClient
    {
        public Dictionary<(PremiereMediaType MediaType, string Title, int? Year, string? WikidataId), RottenTomatoesScores> Scores { get; } = [];
        public Dictionary<(PremiereMediaType MediaType, string Title, int? Year, string? WikidataId), RottenTomatoesScores> CachedScores { get; } = [];
        public ConcurrentBag<RottenTomatoesCall> Calls { get; } = [];

        public bool TryGetCachedScores(
            PremiereMediaType mediaType,
            string title,
            int? year,
            string? wikidataId,
            out RottenTomatoesScores scores)
        {
            scores = CachedScores.GetValueOrDefault((mediaType, title, year, wikidataId)) ?? RottenTomatoesScores.Empty;
            return scores.HasAnyScore;
        }

        public Task<RottenTomatoesScores> GetScoresAsync(
            PremiereMediaType mediaType,
            string title,
            int? year,
            string? wikidataId,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            Calls.Add(new RottenTomatoesCall(mediaType, title, year, wikidataId, forceRefresh));
            return Task.FromResult(Scores.GetValueOrDefault((mediaType, title, year, wikidataId)) ?? RottenTomatoesScores.Empty);
        }
    }

    private sealed class FakeTvmazeClient : ITvmazeClient
    {
        public TvmazeShow? TitleSearchResult { get; init; }
        public TvmazeShow? LookupResult { get; init; }
        public IReadOnlyList<TvmazeScheduleEpisode> ScheduleItems { get; init; } = [];
        public ConcurrentBag<TvmazeSearchCall> SearchCalls { get; } = [];
        public ConcurrentBag<TvmazeScheduleCall> ScheduleCalls { get; } = [];
        public bool ThrowOnLookup { get; init; }
        public bool ThrowOnSearch { get; init; }

        public Task<TvmazeShow?> LookupShowAsync(int? tvdbId, string? imdbId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            if (ThrowOnLookup)
            {
                throw new ExternalApiException("TVmaze lookup failed.");
            }

            return Task.FromResult(LookupResult);
        }

        public Task<TvmazeShow?> SearchShowByNameAsync(string title, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            SearchCalls.Add(new TvmazeSearchCall(title, forceRefresh));
            if (ThrowOnSearch)
            {
                throw new ExternalApiException("TVmaze search failed.");
            }

            return Task.FromResult(TitleSearchResult);
        }

        public Task<IReadOnlyList<TvmazeShowImage>> GetShowImagesAsync(
            int showId,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TvmazeShowImage>>([]);
        }

        public Task<IReadOnlyList<TvmazeScheduleEpisode>> GetScheduleAsync(
            DateOnly date,
            string? country,
            bool webSchedule,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            ScheduleCalls.Add(new TvmazeScheduleCall(date, country, webSchedule, forceRefresh));
            return Task.FromResult(ScheduleItems);
        }

        public Task<IReadOnlyList<TvmazeShowUpdate>> GetShowUpdatesAsync(
            TvmazeUpdateWindow since,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<TvmazeShowUpdate>>([]);
        }
    }

    private sealed class NullCalendarCache : ICalendarCache
    {
        public Task<IReadOnlyList<PremiereItem>?> GetWeekAsync(
            DateOnly start,
            DateOnly end,
            string cacheKey,
            CancellationToken cancellationToken,
            bool allowExpired = false)
        {
            return Task.FromResult<IReadOnlyList<PremiereItem>?>(null);
        }

        public Task SetWeekAsync(DateOnly start, DateOnly end, string cacheKey, IReadOnlyList<PremiereItem> items, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCalendarCache : ICalendarCache
    {
        public IReadOnlyList<PremiereItem>? Items { get; init; }
        public IReadOnlyList<PremiereItem>? ExpiredItems { get; init; }
        public Dictionary<(DateOnly Start, DateOnly End, string CacheKey), IReadOnlyList<PremiereItem>> ItemsByKey { get; } = [];
        public Dictionary<(DateOnly Start, DateOnly End, string CacheKey), IReadOnlyList<PremiereItem>> ExpiredItemsByKey { get; } = [];
        public List<CacheSetCall> SetCalls { get; } = [];
        public List<string> PartialKeys { get; } = [];

        public Task SetPartialWeekAsync(DateOnly start, DateOnly end, string cacheKey, IReadOnlyList<PremiereItem> items,
            CancellationToken cancellationToken)
        {
            PartialKeys.Add(cacheKey);
            return Task.CompletedTask;
        }

        public Task<bool> SetValidatedPartialWeekAsync(DateOnly start, DateOnly end, string cacheKey,
            IReadOnlyList<PremiereItem> items, DateTimeOffset refreshStartedUtc, CancellationToken cancellationToken,
            string? expectedGeneration = null)
        {
            PartialKeys.Add(cacheKey);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<PremiereItem>?> GetWeekAsync(
            DateOnly start,
            DateOnly end,
            string cacheKey,
            CancellationToken cancellationToken,
            bool allowExpired = false)
        {
            var key = (start, end, cacheKey);
            if (allowExpired)
            {
                if (ExpiredItemsByKey.TryGetValue(key, out var expiredItems))
                {
                    return Task.FromResult<IReadOnlyList<PremiereItem>?>(expiredItems);
                }

                if (ExpiredItems is not null)
                {
                    return Task.FromResult<IReadOnlyList<PremiereItem>?>(ExpiredItems);
                }
            }

            return Task.FromResult(
                ItemsByKey.TryGetValue(key, out var items)
                    ? items
                    : Items);
        }

        public Task SetWeekAsync(
            DateOnly start,
            DateOnly end,
            string cacheKey,
            IReadOnlyList<PremiereItem> items,
            CancellationToken cancellationToken)
        {
            var stored = items.ToArray();
            SetCalls.Add(new CacheSetCall(start, end, cacheKey, stored));
            ItemsByKey[(start, end, cacheKey)] = stored;
            return Task.CompletedTask;
        }
    }

    private sealed record CacheSetCall(
        DateOnly Start,
        DateOnly End,
        string CacheKey,
        IReadOnlyList<PremiereItem> Items);

    public sealed record DiscoverCall(TmdbDiscoverFilters Filters, bool ForceRefresh);

    public sealed record NetworkDiscoverCall(IReadOnlyList<int> NetworkIds, bool ForceRefresh);

    public sealed record DetailCall(int Id, bool ForceRefresh);

    public sealed record SeasonDetailCall(int Id, int SeasonNumber, bool ForceRefresh);

    public sealed record TvmazeSearchCall(string Title, bool ForceRefresh);

    public sealed record TvmazeScheduleCall(DateOnly Date, string? Country, bool WebSchedule, bool ForceRefresh);

    public sealed record FindCall(PremiereMediaType MediaType, string ExternalId, string ExternalSource, bool ForceRefresh);

    public sealed record TitleSearchCall(PremiereMediaType MediaType, string Query, int? Year, bool ForceRefresh);

    public sealed record RottenTomatoesCall(PremiereMediaType MediaType, string Title, int? Year, string? WikidataId, bool ForceRefresh);

    public sealed record WatchmodeSourceCall(
        PremiereMediaType MediaType,
        int TmdbId,
        string? ImdbId,
        string[] Regions,
        bool ForceRefresh);

    private sealed class FakeWatchmodeClient : IWatchmodeClient
    {
        public bool SourcesOutcomeSuccessful { get; init; } = true;
        public IReadOnlyList<PremiereSource> Sources { get; init; } = [];
        public IReadOnlyList<ExternalPremiereCandidate> ReleaseCandidates { get; init; } = [];
        public bool ThrowOnSources { get; init; }
        public Exception? SourcesException { get; init; }
        public ConcurrentBag<WatchmodeSourceCall> SourceCalls { get; } = [];

        public async Task<ProviderRefreshResult<IReadOnlyList<PremiereSource>>> GetTitleSourcesWithStatusAsync(
            PremiereMediaType mediaType, int tmdbId, string? imdbId, IReadOnlyList<string> regions,
            CancellationToken cancellationToken, bool forceRefresh = false)
            => new(await GetTitleSourcesAsync(mediaType, tmdbId, imdbId, regions, cancellationToken, forceRefresh), SourcesOutcomeSuccessful);

        public Task<IReadOnlyList<PremiereSource>> GetTitleSourcesAsync(
            PremiereMediaType mediaType,
            int tmdbId,
            string? imdbId,
            IReadOnlyList<string> regions,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            SourceCalls.Add(new WatchmodeSourceCall(mediaType, tmdbId, imdbId, regions.ToArray(), forceRefresh));
            if (ThrowOnSources)
            {
                throw new ExternalApiException("Watchmode sources failed.");
            }

            if (SourcesException is not null)
            {
                throw SourcesException;
            }

            return Task.FromResult(Sources);
        }

        public Task<IReadOnlyList<ExternalPremiereCandidate>> GetReleaseCandidatesAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult(ReleaseCandidates);
        }
    }

    private sealed class FakeDiscoveryProvider : INamedPremiereDiscoveryProvider
    {
        public string DisplayName { get; init; } = "Fake discovery";

        public IReadOnlyList<ExternalPremiereCandidate> Candidates { get; init; } = [];
        public TimeSpan Delay { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<ExternalPremiereCandidate>> GetCandidatesAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            Started.TrySetResult();
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            return Candidates;
        }
    }

    private sealed class FakeTraktClient : ITraktClient
    {
        public IReadOnlyList<TraktMovieCalendarItem> MovieItems { get; init; } = [];
        public IReadOnlyList<TraktShowCalendarItem> ShowItems { get; init; } = [];

        public Task<IReadOnlyList<TraktMovieCalendarItem>> GetMovieCalendarAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult(MovieItems);
        }

        public Task<IReadOnlyList<TraktShowCalendarItem>> GetNewShowCalendarAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult(ShowItems);
        }
    }

    private sealed class ThrowingArtworkProvider : IArtworkProvider
    {
        public Task<ArtworkCandidate?> GetArtworkAsync(
            ArtworkRequest request,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            throw new InvalidOperationException("Simulated artwork outage.");
        }
    }

    private sealed class RecordingArtworkProvider : IArtworkProvider
    {
        private readonly ArtworkCandidate? _candidate;
        private readonly Exception? _exception;

        public RecordingArtworkProvider(
            ArtworkCandidate? candidate = null,
            Exception? exception = null,
            bool returnCandidate = true)
        {
            _candidate = returnCandidate
                ? candidate ?? new ArtworkCandidate("https://assets.fanart.tv/poster.jpg", ArtworkSources.Fanart)
                : null;
            _exception = exception;
        }

        public ConcurrentBag<ArtworkRequest> Calls { get; } = [];

        public Task<ArtworkCandidate?> GetArtworkAsync(
            ArtworkRequest request,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            Calls.Add(request);
            if (_exception is not null)
            {
                throw _exception;
            }

            return Task.FromResult(_candidate);
        }
    }

    private sealed class RecordingProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value)
        {
            report(value);
        }
    }
}
