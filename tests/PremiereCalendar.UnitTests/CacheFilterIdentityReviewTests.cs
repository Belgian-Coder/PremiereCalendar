using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class CacheFilterIdentityReviewTests
{
    [Fact]
    public void MixedCountryCertificationsHaveDistinctMembershipAndCacheIdentity()
    {
        var unfiltered = new CalendarFilters { ShowSeries = false };
        var selected = new CalendarFilters { ShowSeries = false, MovieFilters = { Certifications = ["US:PG", "GB:12"] } };
        var rows = new[] { Item(1) with { Certifications = ["US:PG"] }, Item(2) with { Certifications = ["US:R"] } };
        Assert.Equal(2, PremiereFilter.Apply(rows, unfiltered).Count);
        Assert.Single(PremiereFilter.Apply(rows, selected));
        Assert.NotEqual(PremiereDiscoveryCriteria.FromFilters(unfiltered).CacheKey(), PremiereDiscoveryCriteria.FromFilters(selected).CacheKey());
        Assert.Empty(PremiereDiscoveryCriteria.FromFilters(selected).ToTmdbFilters(PremiereMediaType.Movie, []).MovieCertifications);
        var reordered = PremiereDiscoveryCriteria.FromFilters(selected).CacheKey();
        selected.MovieFilters.Certifications.Reverse();
        Assert.Equal(reordered, PremiereDiscoveryCriteria.FromFilters(selected).CacheKey());
        selected.MovieFilters.Certifications = ["gb:12", "us:pg", "US:PG"];
        Assert.Equal(reordered, PremiereDiscoveryCriteria.FromFilters(selected).CacheKey());
    }

    [Fact]
    public void ExplicitCountryDoesNotPushAnIncompleteMixedCountryOrSelectionToTmdb()
    {
        var filters = new CalendarFilters { ShowSeries = false, MovieFilters =
            { CertificationCountry = "US", Certifications = ["US:PG", "GB:12"] } };
        var row = Item(1) with { Certifications = ["US:R", "GB:12"] };
        Assert.Single(PremiereFilter.Apply([row], filters));
        var query = PremiereDiscoveryCriteria.FromFilters(filters).ToTmdbFilters(PremiereMediaType.Movie, []);
        Assert.Equal("US", query.MovieCertificationCountry);
        Assert.Empty(query.MovieCertifications);
    }

    [Theory]
    [InlineData("status", "returning")]
    [InlineData("type", "limited")]
    [InlineData("availability", "subscription")]
    public void AnUnknownSelectionNeverSharesTheCacheOfAnUnfilteredWeek(string field, string value)
    {
        var unfiltered = new CalendarFilters { ShowMovies = false };
        var selected = Selection(field, value);
        var row = Item(1) with { MediaType = PremiereMediaType.Series, Type = PremiereItemType.SeriesPremiere, TvStatus = "Ended", TvType = "Scripted",
            Sources = [new PremiereSource { Id = 8, Name = "Netflix", Kind = "flatrate" }] };

        Assert.Single(PremiereFilter.Apply([row], unfiltered));
        Assert.Empty(PremiereFilter.Apply([row], selected));
        var key = PremiereDiscoveryCriteria.FromFilters(selected).CacheKey();
        Assert.NotEqual(PremiereDiscoveryCriteria.FromFilters(unfiltered).CacheKey(), key);
        Assert.Equal(key, PremiereDiscoveryCriteria.FromFilters(Selection(field, $" {value.ToUpperInvariant()} ")).CacheKey());
    }

    [Theory]
    [InlineData("status", "Canceled", "cancelled")]
    [InlineData("status", "Canceled", " canceled ")]
    [InlineData("type", "Scripted", " scripted ")]
    [InlineData("availability", "flatrate", " Flatrate ")]
    public void SelectionsThatShareACacheKeyShowTheSameTitles(string field, string known, string variant)
    {
        var row = Item(1) with { MediaType = PremiereMediaType.Series, Type = PremiereItemType.SeriesPremiere, TvStatus = "Canceled", TvType = "Scripted",
            Sources = [new PremiereSource { Id = 8, Name = "Netflix", Kind = "flatrate" }] };

        Assert.Equal(PremiereDiscoveryCriteria.FromFilters(Selection(field, known)).CacheKey(),
            PremiereDiscoveryCriteria.FromFilters(Selection(field, variant)).CacheKey());
        Assert.Single(PremiereFilter.Apply([row], Selection(field, known)));
        Assert.Single(PremiereFilter.Apply([row], Selection(field, variant)));
    }

    [Fact]
    public void ARegionalLanguageCodeIsTheSameChoiceAsTheLanguage()
    {
        // TMDb only knows "nl". It answers nothing for "nl-be", which would then be saved as an empty week.
        var regional = CalendarFilters.CreateDefault();
        regional.SeriesFilters.OriginalLanguages = ["nl-BE", " vls ", "EN", ""];
        var plain = CalendarFilters.CreateDefault();
        plain.SeriesFilters.OriginalLanguages = ["en", "nl"];

        var criteria = PremiereDiscoveryCriteria.FromFilters(regional);
        Assert.Equal(["en", "nl"], criteria.Series.OriginalLanguages);
        Assert.Equal(PremiereDiscoveryCriteria.FromFilters(plain).CacheKey(), criteria.CacheKey());
        CalendarFilterState.Normalize(regional);
        Assert.Equal(["en", "nl"], regional.SeriesFilters.OriginalLanguages);
    }

    [Fact]
    public void TheBritishSpellingSelectsTheCheckboxOfTheFilterPanel()
    {
        var filters = Selection("status", "cancelled");
        filters.SeriesFilters.TvStatuses.Add("Canceled");
        CalendarFilterState.Normalize(filters.SeriesFilters);

        Assert.Equal(["Canceled"], filters.SeriesFilters.TvStatuses);
    }

    private static CalendarFilters Selection(string field, string value)
    {
        var filters = new CalendarFilters { ShowMovies = false };
        if (field == "status") filters.SeriesFilters.TvStatuses = [value];
        else if (field == "type") filters.SeriesFilters.TvTypes = [value];
        else filters.SeriesFilters.MonetizationTypes = [value];
        return filters;
    }

    [Fact]
    public void ExistingDefaultMediaCacheKeysRemainStable()
    {
        var movies = CalendarFilters.CreateDefault();
        movies.ShowSeries = false;
        Assert.Equal("1e2f7dc0cb5893cdfb37", PremiereDiscoveryCriteria.FromFilters(movies).CacheKey());
        var series = CalendarFilters.CreateDefault();
        series.ShowMovies = false;
        Assert.Equal("4da65c5f968e894b2adf", PremiereDiscoveryCriteria.FromFilters(series).CacheKey());
    }

    [Fact]
    public void ScoreCacheKeyDistinguishesThresholdsThatRoundToSameTenth()
    {
        var lower = CalendarFilters.CreateDefault();
        lower.MinScore = 7.50;
        var higher = CalendarFilters.CreateDefault();
        higher.MinScore = 7.51;
        var upper = CalendarFilters.CreateDefault();
        upper.MaxScore = 7.50;
        var upperHigher = CalendarFilters.CreateDefault();
        upperHigher.MaxScore = 7.51;

        Assert.NotEqual(
            PremiereDiscoveryCriteria.FromFilters(lower).CacheKey(),
            PremiereDiscoveryCriteria.FromFilters(higher).CacheKey());
        Assert.NotEqual(
            PremiereDiscoveryCriteria.FromFilters(upper).CacheKey(),
            PremiereDiscoveryCriteria.FromFilters(upperHigher).CacheKey());
        Assert.Equal("0.0", PremiereDiscoveryCriteria.FormatScore(-0.0));
        Assert.Equal("7.5", PremiereDiscoveryCriteria.FormatScore(7.50));
        Assert.Equal("7.51", PremiereDiscoveryCriteria.FormatScore(7.51));
    }

    [Fact]
    public void ScoreAndImdbVoteFiltersDoNotReuseWeeksCachedBeforeTheirFix()
    {
        var votes = CalendarFilters.CreateDefault();
        votes.ScoreSource = ScoreSource.Imdb;
        votes.MinVoteCount = 50;
        var score = CalendarFilters.CreateDefault();
        score.MinScore = 7.5;

        // Keys that v1.2.24 calculated for the same filters.
        Assert.NotEqual("59f8f983c612a5132262", PremiereDiscoveryCriteria.FromFilters(votes).CacheKey());
        Assert.NotEqual("7037f0664c11101796cc", PremiereDiscoveryCriteria.FromFilters(score).CacheKey());
    }

    [Theory]
    [InlineData("global-search")]
    [InlineData("global-keyword")]
    [InlineData("global-source")]
    [InlineData("movie-search")]
    [InlineData("movie-keyword")]
    [InlineData("movie-source")]
    public void TextMembershipMatchesCacheKeyWhitespaceNormalization(string field)
    {
        CalendarFilters Filters(bool padded)
        {
            var filters = new CalendarFilters { ShowSeries = false };
            string Value(string text) => padded ? " " + text + " " : text;
            switch (field)
            {
                case "global-search": filters.SearchText = Value("Dune"); break;
                case "global-keyword": filters.KeywordText = Value("Desert"); break;
                case "global-source": filters.NetworkText = Value("Cinema"); break;
                case "movie-search": filters.MovieFilters.SearchText = Value("Dune"); break;
                case "movie-keyword": filters.MovieFilters.KeywordText = Value("Desert"); break;
                case "movie-source": filters.MovieFilters.SourceText = Value("Cinema"); break;
            }
            return filters;
        }
        var clean = Filters(false);
        var padded = Filters(true);
        Assert.Equal(PremiereDiscoveryCriteria.FromFilters(clean).CacheKey(), PremiereDiscoveryCriteria.FromFilters(padded).CacheKey());
        Assert.Equal(new[] { 1 }, PremiereFilter.Apply([Item(1)], clean).Select(item => item.TmdbId));
        Assert.Equal(new[] { 1 }, PremiereFilter.Apply([Item(1)], padded).Select(item => item.TmdbId));
    }

    private static PremiereItem Item(int id) => new()
    {
        CanonicalId = "movie:" + id, TmdbId = id, MediaType = PremiereMediaType.Movie,
        Type = PremiereItemType.MovieFirstRelease, Title = "Dune", PremiereDate = new(2026, 11, 2),
        OriginalLanguage = "en", SourceNames = ["Cinema"], Keywords = ["Desert"]
    };
}

public sealed partial class PremiereServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedOptionalDenialAndUndeferredFailureFinishesPartialWithoutAutomaticDeadline(bool hasRows)
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        var other = new DegradedThrowingProvider("Other source", new ExternalApiException("Fixture outage"));
        var final = await DegradedFinalAsync(CreateService(hasRows ? ItemCacheMovie(date) : new FakeTmdbClient(),
            omdb: ItemCacheOmdb("7.1"), calendarCache: files.CreateCache(),
            discoveryProviders: [new TraktDiscoveryProvider(new DegradedTraktClient()), other]), date);
        Assert.True(final.HasSourceErrors);
        Assert.False(final.IsReusableDegraded);
        Assert.False(final.IsDegradedResult);
        Assert.Null(final.RetryAfterUtc);
        Assert.Equal("trakt", Assert.Single(final.UnavailableSources).Provider);
        Assert.Equal(hasRows ? 1 : 0, final.Items.Count);
        Assert.Contains("Other source", final.FailedSourceNames);
        Assert.False((await files.ReadAsync(date)).CanReuseDegraded(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task MixedFailuresInsideOneOptionalSourceDoNotTurnItsDenialIntoInfiniteRetry()
    {
        var date = new DateOnly(2026, 11, 2);
        var error = new AggregateException(new ProviderRequestException("trakt",
            new("authentication_denied", 403, DateTimeOffset.UtcNow.AddMinutes(15))),
            new HttpRequestException("Fixture branch failure", null, System.Net.HttpStatusCode.InternalServerError));
        var final = await DegradedFinalAsync(CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"),
            discoveryProviders: [new DegradedThrowingProvider("Trakt", error)]), date);
        Assert.True(final.HasSourceErrors);
        Assert.False(final.IsDegradedResult);
        Assert.False(final.IsReusableDegraded);
        Assert.Null(final.RetryAfterUtc);
        Assert.Equal("trakt", Assert.Single(final.UnavailableSources).Provider);
    }

    [Fact]
    public async Task MixedQuotaFailureRetainsItsRealRecoveryDeadline()
    {
        var date = new DateOnly(2026, 11, 2);
        var quota = new DegradedThrowingProvider("Other source", new ProviderRequestException("other",
            new("rate_limited", 429, DateTimeOffset.UtcNow.AddMinutes(1))));
        var final = await DegradedFinalAsync(CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"),
            discoveryProviders: [new TraktDiscoveryProvider(new DegradedTraktClient()), quota]), date);
        Assert.True(final.HasSourceErrors);
        Assert.False(final.IsDegradedResult);
        Assert.False(final.IsReusableDegraded);
        Assert.True(final.RetryAfterUtc > DateTimeOffset.UtcNow);
        Assert.Equal(2, final.FailedSourceNames.Count);
    }
}
