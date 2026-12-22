using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class CalendarFilterSummaryTests
{
    [Fact]
    public void Describe_NamesEveryKindOfFilterOnce()
    {
        var filters = new CalendarFilters
        {
            MinScore = 6.5,
            MinVoteCount = 100,
            SeriesFilters =
            {
                OriginalLanguages = ["en", "nl"], OriginCountries = ["be"], GenreIds = [18, 35], SelectedSources = ["8"],
                WatchRegion = "BE", MonetizationTypes = ["flatrate"], TvStatuses = ["0"], TvTypes = ["4"],
                SearchText = "crown", KeywordText = "royal", SourceText = "vrt", RuntimeMinMinutes = 20, RuntimeMaxMinutes = 60
            },
            MovieFilters = { MovieReleaseTypes = [3], Certifications = ["12"], RuntimeMinMinutes = 45 }
        };

        Assert.Equal(
            ["Score 6.5 to 10", "At least 100 votes", "Series language EN, NL", "Series country BE", "Series genres (2)",
             "Series where to watch in BE (1)", "Series availabilities (1)", "Series status (1)", "Series type (1)", "Series search \"crown\"",
             "Series keyword \"royal\"", "Series network \"vrt\"", "Series runtime 20 to 60 min", "Movie release dates (1)",
             "Movie certification 12", "Movie runtime from 45 min"],
            CalendarFilterSummary.Describe(filters, CalendarPageMode.All));
    }

    [Fact]
    public void Describe_SkipsTheFiltersOfAHiddenMediaTypeAndNamesTheWatchRegion()
    {
        var filters = new CalendarFilters
        {
            ShowMovies = false,
            SelectedSources = ["8"],
            SeriesFilters = { SelectedSources = ["8"], WatchRegion = "BE" },
            MovieFilters = { RuntimeMinMinutes = 45 }
        };

        Assert.Equal(["Series only", "Where to watch (1)", "Series where to watch in BE"], CalendarFilterSummary.Describe(filters, CalendarPageMode.All));
    }

    [Fact]
    public void ToastStack_AlwaysShowsTheNewestMessage()
    {
        var toasts = new List<ToastMessage>();
        for (var error = 1; error <= 4; error++) ToastMessage.AddTo(toasts, new(Guid.NewGuid(), ToastKind.Error, $"Error {error}", ""));
        ToastMessage.AddTo(toasts, new(Guid.NewGuid(), ToastKind.Success, "Settings saved", ""));

        Assert.Equal(["Error 2", "Error 3", "Error 4", "Settings saved"], toasts.Select(toast => toast.Title));
    }

    [Fact]
    public void Describe_SkipsAMediaFilterThatRepeatsTheSharedOneAndTheOtherPage()
    {
        var filters = new CalendarFilters
        {
            Language = LanguageFilter.Dutch,
            SearchText = "crown",
            SeriesFilters = { OriginalLanguages = ["nl"], SearchText = "Crown" },
            MovieFilters = { RuntimeMinMinutes = 45 }
        };

        Assert.Equal(["Language NL", "Search \"crown\""], CalendarFilterSummary.Describe(filters, CalendarPageMode.Series));
    }
}
