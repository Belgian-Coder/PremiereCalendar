using System.Globalization;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class PremiereDiscoveryCriteriaTests
{
    [Fact]
    public void SelectionsOfDifferentKindsDoNotNarrowTmdbDiscovery()
    {
        // The page shows a series that matches any selection; TMDb returns only series that match every parameter.
        var filters = new CalendarFilters();
        filters.SeriesFilters.WatchRegion = "BE";
        filters.SeriesFilters.SelectedSources = [SourceFilterValue.Provider(8, "Netflix"), SourceFilterValue.Network(4, "BBC One")];

        var tmdb = PremiereDiscoveryCriteria.FromFilters(filters).ToTmdbFilters(PremiereMediaType.Series, []);

        Assert.Empty(tmdb.WatchProviderIds);
        Assert.Empty(tmdb.NetworkIds);
    }

    [Fact]
    public void Defaults_UseFirstAirDateAndCannotReuseHistoricalEpisodeDefaultCache()
    {
        var implicitCriteria = PremiereDiscoveryCriteria.FromFilters(null);
        var explicitCriteria = PremiereDiscoveryCriteria.FromFilters(CalendarFilters.CreateDefault());
        var legacyCriteria = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            SeriesFilters = { SeriesDateMode = SeriesDateMode.AllEpisodes }
        });

        Assert.Equal(SeriesDateMode.NewSeriesOnly, implicitCriteria.Series.SeriesDateMode);
        Assert.False(implicitCriteria.ToTmdbFilters(PremiereMediaType.Series, []).UseEpisodeAirDate);
        Assert.Equal(implicitCriteria.CacheKey(), explicitCriteria.CacheKey());
        Assert.NotEqual("default", implicitCriteria.CacheKey());
        Assert.NotEqual(legacyCriteria.CacheKey(), implicitCriteria.CacheKey());
    }

    [Fact]
    public void CacheKey_IncludesRawMediaSpecificSourceSelections()
    {
        var streamz = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SelectedSources = ["Streamz"]
            }
        }).CacheKey();
        var hbo = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SelectedSources = ["HBO Max"]
            }
        }).CacheKey();

        Assert.NotEqual(streamz, hbo);
    }

    [Fact]
    public void CacheKey_IncludesMediaSpecificSearchText()
    {
        var north = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SearchText = "north"
            }
        }).CacheKey();
        var south = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SearchText = "south"
            }
        }).CacheKey();

        Assert.NotEqual(north, south);
    }

    [Fact]
    public void CacheKey_IncludesMediaSpecificSourceText()
    {
        var cbs = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SourceText = "CBS"
            }
        }).CacheKey();
        var netflix = PremiereDiscoveryCriteria.FromFilters(new CalendarFilters
        {
            ShowSeries = true,
            ShowMovies = false,
            SeriesFilters =
            {
                SourceText = "Netflix"
            }
        }).CacheKey();

        Assert.NotEqual(cbs, netflix);
    }

    [Fact]
    public void CacheKey_UsesInvariantCultureForScoreValues()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var filters = new CalendarFilters
        {
            MinScore = 4.5,
            MaxScore = 8.5
        };

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var enUsKey = PremiereDiscoveryCriteria.FromFilters(filters).CacheKey();

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nl-BE");
            var nlBeKey = PremiereDiscoveryCriteria.FromFilters(filters).CacheKey();

            Assert.Equal(enUsKey, nlBeKey);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void ToTmdbFilters_OmitsMinVoteCountForImdbScoreSourceAndRetainsLocalFilter()
    {
        var imdbFilters = new CalendarFilters
        {
            ScoreSource = ScoreSource.Imdb,
            MinVoteCount = 50
        };
        var tmdbFilters = new CalendarFilters
        {
            ScoreSource = ScoreSource.Tmdb,
            MinVoteCount = 50
        };

        var imdbCriteria = PremiereDiscoveryCriteria.FromFilters(imdbFilters);
        var tmdbCriteria = PremiereDiscoveryCriteria.FromFilters(tmdbFilters);

        Assert.Null(imdbCriteria.ToTmdbFilters(PremiereMediaType.Series, []).MinVoteCount);
        Assert.Null(imdbCriteria.ToTmdbFilters(PremiereMediaType.Movie, []).MinVoteCount);
        Assert.Equal(50, tmdbCriteria.ToTmdbFilters(PremiereMediaType.Series, []).MinVoteCount);

        var lowTmdbHighImdb = new PremiereItem
        {
            CanonicalId = "tv:1",
            MediaType = PremiereMediaType.Series,
            TmdbId = 1,
            Title = "IMDb Qualifying Show",
            PremiereDate = new DateOnly(2026, 5, 25),
            TmdbVoteCount = 5,
            ImdbVoteCount = 120
        };
        var highTmdbLowImdb = new PremiereItem
        {
            CanonicalId = "tv:2",
            MediaType = PremiereMediaType.Series,
            TmdbId = 2,
            Title = "TMDb Only Votes Show",
            PremiereDate = new DateOnly(2026, 5, 25),
            TmdbVoteCount = 120,
            ImdbVoteCount = 5
        };

        var filtered = PremiereFilter.Apply([lowTmdbHighImdb, highTmdbLowImdb], imdbFilters);

        Assert.Single(filtered);
        Assert.Equal("tv:1", filtered[0].CanonicalId);
    }
}
