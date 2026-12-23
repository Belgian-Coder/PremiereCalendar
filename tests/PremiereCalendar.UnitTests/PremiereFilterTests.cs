using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class PremiereFilterTests
{
    [Fact]
    public void CountMatches_ReturnsSameCountAsApplyWithoutSorting()
    {
        var items = new[]
        {
            new PremiereItem
            {
                CanonicalId = "movie:1",
                Title = "High Score",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 1,
                PremiereDate = new DateOnly(2026, 5, 4),
                OriginalLanguage = "en",
                OriginCountries = ["US"],
                TmdbScore = 8.2,
                TmdbVoteCount = 120,
                RuntimeMinutes = 105
            },
            new PremiereItem
            {
                CanonicalId = "movie:2",
                Title = "Low Score",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 2,
                PremiereDate = new DateOnly(2026, 5, 5),
                OriginalLanguage = "en",
                OriginCountries = ["US"],
                TmdbScore = 4.1,
                TmdbVoteCount = 20,
                RuntimeMinutes = 95
            },
            new PremiereItem
            {
                CanonicalId = "series:1",
                Title = "Series",
                MediaType = PremiereMediaType.Series,
                Type = PremiereItemType.SeriesPremiere,
                TmdbId = 3,
                PremiereDate = new DateOnly(2026, 5, 6),
                OriginalLanguage = "nl",
                OriginCountries = ["BE"],
                TmdbScore = 8.8,
                TmdbVoteCount = 300,
                RuntimeMinutes = 45
            }
        };
        var filters = new CalendarFilters
        {
            ShowSeries = false,
            ShowMovies = true,
            MinScore = 5,
            MinVoteCount = 50,
            SortMode = PremiereSortMode.Score,
            SortDirection = SortDirection.Descending
        };

        Assert.Equal(PremiereFilter.Apply(items, filters).Count, PremiereFilter.CountMatches(items, filters));
    }

    [Theory]
    [InlineData(SortDirection.Descending, "movie:8,movie:5,movie:none,movie:zero")]
    [InlineData(SortDirection.Ascending, "movie:5,movie:8,movie:none,movie:zero")]
    public void Apply_PutsTitlesWithoutAScoreLastInBothDirections(SortDirection direction, string expected)
    {
        PremiereItem Item(string id, double? score) => new()
        {
            CanonicalId = $"movie:{id}", Title = "Same", MediaType = PremiereMediaType.Movie, Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 1, PremiereDate = new DateOnly(2026, 5, 4), TmdbScore = score, RuntimeMinutes = 100
        };
        var filters = new CalendarFilters { SortMode = PremiereSortMode.Score, SortDirection = direction };

        var sorted = PremiereFilter.Apply([Item("zero", 0), Item("8", 8), Item("none", null), Item("5", 5)], filters);

        Assert.Equal(expected, string.Join(',', sorted.Select(item => item.CanonicalId)));
    }

    [Theory]
    [InlineData(PremiereSortMode.PremiereDate)]
    [InlineData(PremiereSortMode.Title)]
    [InlineData(PremiereSortMode.Score)]
    [InlineData(PremiereSortMode.VoteCount)]
    [InlineData(PremiereSortMode.Runtime)]
    public void Apply_OrdersEqualSortKeysByCanonicalIdRegardlessOfInputOrder(PremiereSortMode mode)
    {
        PremiereItem Item(string id) => new()
        {
            CanonicalId = id, Title = "Same", MediaType = PremiereMediaType.Movie, Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 1, PremiereDate = new DateOnly(2026, 5, 4), TmdbScore = 7, TmdbVoteCount = 10, RuntimeMinutes = 100
        };
        var items = new[] { Item("movie:3"), Item("movie:1"), Item("movie:2") };
        foreach (var direction in new[] { SortDirection.Ascending, SortDirection.Descending })
        {
            var filters = new CalendarFilters { SortMode = mode, SortDirection = direction };
            var forward = PremiereFilter.Apply(items, filters).Select(item => item.CanonicalId).ToArray();
            var reversed = PremiereFilter.Apply(items.Reverse().ToArray(), filters).Select(item => item.CanonicalId).ToArray();
            Assert.Equal(["movie:1", "movie:2", "movie:3"], forward);
            Assert.Equal(forward, reversed);
        }
    }

    [Fact]
    public void Apply_UsesSelectedScoreSourceForScoresAndVotes()
    {
        var items = new[]
        {
            new PremiereItem
            {
                CanonicalId = "movie:imdb",
                Title = "IMDb Qualified",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 1,
                PremiereDate = new DateOnly(2026, 5, 4),
                OriginalLanguage = "en",
                TmdbScore = 4.0,
                TmdbVoteCount = 1_000,
                ImdbScore = 8.4,
                ImdbVoteCount = 250
            },
            new PremiereItem
            {
                CanonicalId = "movie:tmdb",
                Title = "TMDb Only",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 2,
                PremiereDate = new DateOnly(2026, 5, 5),
                OriginalLanguage = "en",
                TmdbScore = 9.2,
                TmdbVoteCount = 1_000
            },
            new PremiereItem
            {
                CanonicalId = "movie:lowvotes",
                Title = "Low IMDb Votes",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 3,
                PremiereDate = new DateOnly(2026, 5, 6),
                OriginalLanguage = "en",
                TmdbScore = 9.0,
                TmdbVoteCount = 1_000,
                ImdbScore = 8.7,
                ImdbVoteCount = 50
            }
        };
        var filters = new CalendarFilters
        {
            ScoreSource = ScoreSource.Imdb,
            MinScore = 8,
            MaxScore = 9,
            IncludeUnknownScores = false,
            MinVoteCount = 100
        };

        var result = PremiereFilter.Apply(items, filters);

        var item = Assert.Single(result);
        Assert.Equal("IMDb Qualified", item.Title);
    }

    [Theory]
    // A score cached from the REAL column before exact widening.
    [InlineData(7.599999904632568, 7.6, 10, true)]
    [InlineData(7.599999904632568, 0, 7.6, true)]
    [InlineData(7.599999904632568, 7.6, 7.6, true)]
    [InlineData(7.6, 7.6, 10, true)]
    [InlineData(7.6, 0, 7.6, true)]
    [InlineData(7.6, 7.6, 7.6, true)]
    [InlineData(8.100000381469727, 0, 8.1, true)]
    [InlineData(10, 10, 10, true)]
    [InlineData(0, 0, 0, true)]
    [InlineData(7.5, 7.6, 10, false)]
    [InlineData(7.7, 0, 7.6, false)]
    [InlineData(7.59, 7.6, 10, false)]
    [InlineData(7.61, 0, 7.6, false)]
    public void PassesScoreFilter_TreatsOneDecimalImdbBoundariesAsInclusive(double score, double min, double max, bool expected)
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:1",
            Title = "Boundary",
            MediaType = PremiereMediaType.Movie,
            TmdbId = 1,
            PremiereDate = new DateOnly(2026, 5, 4),
            ImdbScore = score
        };
        var filters = new CalendarFilters
        {
            ScoreSource = ScoreSource.Imdb,
            MinScore = min,
            MaxScore = max,
            IncludeUnknownScores = false
        };

        Assert.Equal(expected, PremiereFilter.PassesScoreFilter(item, filters));
    }

    [Fact]
    public void Apply_UsesPercentScaleForRottenTomatoesAndMetacriticScores()
    {
        var items = new[]
        {
            new PremiereItem
            {
                CanonicalId = "movie:fresh",
                Title = "Fresh",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 1,
                PremiereDate = new DateOnly(2026, 5, 4),
                OriginalLanguage = "en",
                RottenTomatoesScore = 82,
                MetacriticScore = 68
            },
            new PremiereItem
            {
                CanonicalId = "movie:outside",
                Title = "Outside Range",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 2,
                PremiereDate = new DateOnly(2026, 5, 5),
                OriginalLanguage = "en",
                RottenTomatoesScore = 62,
                MetacriticScore = 91
            }
        };

        var rottenTomatoes = PremiereFilter.Apply(items, new CalendarFilters
        {
            ScoreSource = ScoreSource.RottenTomatoes,
            MinScore = 8,
            MaxScore = 9,
            IncludeUnknownScores = false
        });
        var metacritic = PremiereFilter.Apply(items, new CalendarFilters
        {
            ScoreSource = ScoreSource.Metacritic,
            MinScore = 6,
            MaxScore = 7,
            IncludeUnknownScores = false
        });

        Assert.Equal("Fresh", Assert.Single(rottenTomatoes).Title);
        Assert.Equal("Fresh", Assert.Single(metacritic).Title);
    }

    [Fact]
    public void Apply_CombinesGlobalAndMediaSpecificFilters()
    {
        var items = new[]
        {
            new PremiereItem
            {
                CanonicalId = "series:match",
                Title = "Dutch Series",
                MediaType = PremiereMediaType.Series,
                Type = PremiereItemType.SeriesPremiere,
                TmdbId = 1,
                PremiereDate = new DateOnly(2026, 5, 4),
                OriginalLanguage = "nl",
                OriginCountries = ["BE"],
                SourceNames = ["VRT"],
                TvStatus = "returning",
                TvType = "scripted",
                RuntimeMinutes = 45,
                TmdbScore = 7.8,
                TmdbVoteCount = 100
            },
            new PremiereItem
            {
                CanonicalId = "series:episode",
                Title = "Later Episode",
                MediaType = PremiereMediaType.Series,
                Type = PremiereItemType.SeriesEpisode,
                TmdbId = 2,
                PremiereDate = new DateOnly(2026, 5, 5),
                OriginalLanguage = "nl",
                OriginCountries = ["BE"],
                SourceNames = ["VRT"],
                TvStatus = "returning",
                TvType = "scripted",
                RuntimeMinutes = 45,
                TmdbScore = 8.0,
                TmdbVoteCount = 100
            },
            new PremiereItem
            {
                CanonicalId = "movie:match",
                Title = "Streaming Movie",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 3,
                PremiereDate = new DateOnly(2026, 5, 6),
                OriginalLanguage = "en",
                OriginCountries = ["US"],
                SourceNames = ["Netflix"],
                Sources = [new PremiereSource { Id = 8, Name = "Netflix", Kind = "flatrate" }],
                MovieReleaseTypes = [4],
                Certifications = ["US:PG-13"],
                RuntimeMinutes = 105,
                TmdbScore = 8.2,
                TmdbVoteCount = 100
            },
            new PremiereItem
            {
                CanonicalId = "movie:rent",
                Title = "Rental Movie",
                MediaType = PremiereMediaType.Movie,
                Type = PremiereItemType.MovieFirstRelease,
                TmdbId = 4,
                PremiereDate = new DateOnly(2026, 5, 7),
                OriginalLanguage = "en",
                OriginCountries = ["US"],
                SourceNames = ["Store"],
                Sources = [new PremiereSource { Id = 9, Name = "Store", Kind = "rent" }],
                MovieReleaseTypes = [4],
                Certifications = ["US:PG-13"],
                RuntimeMinutes = 105,
                TmdbScore = 8.2,
                TmdbVoteCount = 100
            }
        };
        var filters = new CalendarFilters
        {
            MinScore = 7,
            MinVoteCount = 50,
            RuntimeMinMinutes = 40,
            RuntimeMaxMinutes = 120,
            SeriesFilters = new MediaFilterSet
            {
                SeriesDateMode = SeriesDateMode.NewSeriesOnly,
                OriginalLanguages = ["nl"],
                TvStatuses = ["returning"],
                TvTypes = ["scripted"]
            },
            MovieFilters = new MediaFilterSet
            {
                MovieReleaseTypes = [4],
                MonetizationTypes = ["flatrate"],
                Certifications = ["US:PG-13"],
                CertificationCountry = "US"
            }
        };

        var result = PremiereFilter.Apply(items, filters);

        Assert.Equal(["Dutch Series", "Streaming Movie"], result.Select(item => item.Title));
    }

    [Theory]
    [InlineData("nl", true)]
    [InlineData("nl-BE", true)]
    [InlineData("NL_nl", true)]
    [InlineData("vls", true)]
    [InlineData("Flemish", true)]
    [InlineData("en-GB", true)]
    [InlineData("fr-BE", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Apply_MatchesRegionalAndDutchFlemishLanguageVariantsAgainstSelectedLanguages(string? itemLanguage, bool expected)
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:lang",
            Title = "Language Probe",
            MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 9,
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = itemLanguage!,
            RuntimeMinutes = 100
        };
        var filters = CalendarFilters.CreateDefault();
        filters.ShowSeries = true;
        filters.ShowMovies = true;
        filters.MovieFilters.OriginalLanguages = ["en", "nl"];

        var result = PremiereFilter.Apply([item], filters);

        Assert.Equal(expected, result.Count == 1);
    }

    [Fact]
    public void Apply_NormalizesTheSelectedLanguageCodesToo()
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:lang2",
            Title = "Language Probe",
            MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 10,
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = "nl",
            RuntimeMinutes = 100
        };
        var filters = CalendarFilters.CreateDefault();
        filters.ShowSeries = true;
        filters.ShowMovies = true;
        filters.MovieFilters.OriginalLanguages = [" NL-BE "];

        Assert.Single(PremiereFilter.Apply([item], filters));
    }

    [Theory]
    [InlineData("nl-BE", true)]
    [InlineData("nld", true)]
    [InlineData("Flemish", true)]
    [InlineData("fr-BE", false)]
    [InlineData("", false)]
    public void Apply_LegacyDutchLanguageAndOriginGroupFiltersAcceptDutchFlemishVariants(string itemLanguage, bool expected)
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:legacy",
            Title = "Legacy Probe",
            MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 11,
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = itemLanguage,
            RuntimeMinutes = 100
        };
        var language = CalendarFilters.CreateDefault();
        language.ShowSeries = true;
        language.ShowMovies = true;
        language.MovieFilters.OriginalLanguages = [];
        language.Language = LanguageFilter.Dutch;
        var origin = CalendarFilters.CreateDefault();
        origin.ShowSeries = true;
        origin.ShowMovies = true;
        origin.MovieFilters.OriginalLanguages = [];
        origin.OriginGroup = OriginGroupFilter.DutchLanguage;

        Assert.Equal(expected, PremiereFilter.Apply([item], language).Count == 1);
        Assert.Equal(expected, PremiereFilter.Apply([item], origin).Count == 1);
    }

    [Theory]
    [InlineData("nl-BE", true)]
    [InlineData("vls", true)]
    [InlineData("fr-BE", false)]
    [InlineData(null, true)]
    [InlineData("", true)]
    public void ExternalCandidateRequestFilter_NormalizesLanguagesAndKeepsUnknownCandidates(string? candidateLanguage, bool expected)
    {
        var filters = CalendarFilters.CreateDefault();
        filters.SeriesFilters.OriginalLanguages = ["en", "NL"];
        var criteria = PremiereDiscoveryCriteria.FromFilters(filters);
        var candidate = new ExternalPremiereCandidate(
            PremiereMediaType.Series,
            new DateOnly(2026, 5, 4),
            "Probe",
            null,
            null,
            null,
            "test",
            OriginalLanguage: candidateLanguage);
        var method = typeof(PremiereService).GetMethod(
            "CandidateMatchesKnownRequestFilters",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        Assert.Equal(expected, (bool)method.Invoke(null, [candidate, criteria])!);
    }

    [Fact]
    public void Apply_RuntimeMaximumOf360MeansNoUpperLimit()
    {
        var movie = new PremiereItem
        {
            CanonicalId = "movie:long", Title = "Long Movie", MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease, TmdbId = 1, PremiereDate = new DateOnly(2026, 5, 4), RuntimeMinutes = 400
        };
        var filters = new CalendarFilters { RuntimeMinMinutes = 45, RuntimeMaxMinutes = 360 };

        Assert.Single(PremiereFilter.Apply([movie], filters));
    }
}
