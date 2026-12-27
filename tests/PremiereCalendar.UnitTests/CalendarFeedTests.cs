using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class CalendarFeedTests
{
    // Wednesday 14 October 2026.
    private static readonly FixedTime Now = new(new DateTimeOffset(2026, 10, 14, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task BuildAsync_ReturnsNothingWhileTheCurrentWeekIsNotSaved()
    {
        var service = new SavedWeeks(new() { [new DateOnly(2026, 10, 19)] = [Movie("movie:1", "Later", new DateOnly(2026, 10, 20))] });

        Assert.Null(await CalendarFeed.BuildAsync(service, [], Now, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BuildAsync_ListsSavedWeeksOnceAndAsksToBeReadAgain()
    {
        var service = new SavedWeeks(new()
        {
            [new DateOnly(2026, 10, 12)] = [Movie("movie:1", "This week", new DateOnly(2026, 10, 16))],
            [new DateOnly(2026, 10, 26)] =
            [
                Movie("movie:1", "This week", new DateOnly(2026, 10, 27)),
                Movie("movie:2", "In two weeks", new DateOnly(2026, 10, 28))
            ]
        });

        var ics = await CalendarFeed.BuildAsync(service, [], Now, TestContext.Current.CancellationToken);

        Assert.NotNull(ics);
        Assert.Contains("REFRESH-INTERVAL;VALUE=DURATION:PT12H\r\n", ics);
        Assert.Equal(2, ics.Split("BEGIN:VEVENT").Length - 1);
        Assert.Contains("DTSTART;VALUE=DATE:20261016", ics);
        Assert.DoesNotContain("20261027", ics);
        Assert.Contains("SUMMARY:In two weeks", ics);
        Assert.Equal(9, service.Asked.Distinct().Count());
        Assert.Equal(new DateOnly(2026, 10, 12), service.Asked[0]);
    }

    [Fact]
    public async Task BuildAsync_LeavesOutHiddenTitles()
    {
        var service = new SavedWeeks(new()
        {
            [new DateOnly(2026, 10, 12)] = [Movie("movie:1", "Unwanted", new DateOnly(2026, 10, 16))]
        });

        var ics = await CalendarFeed.BuildAsync(service, [new HiddenTitle("movie:1", "Unwanted")], Now, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("BEGIN:VEVENT", ics);
    }

    [Fact]
    public async Task BuildAsync_WaitsWhileOnlyHalfOfTheCurrentWeekIsSaved()
    {
        var monday = new DateOnly(2026, 10, 12);
        var service = new SavedWeeks(new() { [monday] = [Movie("movie:1", "Film", monday)] }) { MissingWithOnly = "movies" };

        Assert.Null(await CalendarFeed.BuildAsync(service, [], Now, TestContext.Current.CancellationToken));
    }

    private static PremiereItem Movie(string id, string title, DateOnly date) => new()
    {
        CanonicalId = id, Type = PremiereItemType.MovieFirstRelease, MediaType = PremiereMediaType.Movie,
        TmdbId = 1, Title = title, PremiereDate = date
    };

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class SavedWeeks(Dictionary<DateOnly, PremiereItem[]> weeks) : IPremiereService
    {
        public List<DateOnly> Asked { get; } = [];
        public string? MissingWithOnly { get; init; }

        public Task<IReadOnlyList<PremiereItem>?> GetSavedPremieresAsync(
            DateOnly start, DateOnly end, CalendarFilters filters, CancellationToken cancellationToken)
        {
            Asked.Add(start);
            if (MissingWithOnly == "movies" && filters is { IncludeMovies: true, IncludeSeries: false })
                return Task.FromResult<IReadOnlyList<PremiereItem>?>(null);
            return Task.FromResult<IReadOnlyList<PremiereItem>?>(weeks.GetValueOrDefault(start));
        }

        public IAsyncEnumerable<PremiereLoadProgress> StreamPremieresAsync(DateOnly start, DateOnly end, bool forceRefresh = false,
            CalendarFilters? filters = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PremiereItem>> GetPremieresAsync(DateOnly start, DateOnly end, CancellationToken cancellationToken,
            bool forceRefresh = false, IProgress<PremiereLoadProgress>? progress = null, CalendarFilters? filters = null)
            => throw new NotSupportedException();
    }
}
