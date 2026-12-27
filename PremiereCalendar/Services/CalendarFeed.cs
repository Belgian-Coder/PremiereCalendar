using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>Coming premieres with the default filters, as one calendar that a phone can subscribe to.</summary>
public static class CalendarFeed
{
    public const string Path = "/calendar.ics";

    // The warm-up keeps this month and the next one saved; weeks further ahead are added when they are saved.
    private const int Weeks = 9;

    /// <summary>Returns null while the current week is not saved yet.</summary>
    public static async Task<string?> BuildAsync(
        IPremiereService premieres, IReadOnlyList<HiddenTitle> hidden, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var filters = CalendarFilters.CreateDefault();
        var firstWeek = CalendarFilters.StartOfWeek(DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime));
        var items = new List<PremiereItem>();
        for (var week = 0; week < Weeks; week++)
        {
            var start = firstWeek.AddDays(7 * week);
            var saved = await premieres.GetSavedPremieresAsync(start, start.AddDays(6), filters, cancellationToken);
            // Series and movies are saved apart. Half of the current week would remove the other half from the phone.
            if (week == 0 && (saved is null
                || await HalfMissingAsync(premieres, start, CalendarPageMode.Series, cancellationToken)
                || await HalfMissingAsync(premieres, start, CalendarPageMode.Movies, cancellationToken)))
            {
                return null;
            }

            items.AddRange(saved ?? []);
        }

        // One event for each title or episode: a calendar app drops or doubles events that share an identifier.
        var hiddenKeys = HiddenTitleService.Keys(hidden);
        var events = items
            .Where(item => !HiddenTitleService.IsHidden(item, hiddenKeys))
            .OrderBy(item => item.PremiereDate)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(item => string.IsNullOrWhiteSpace(item.CanonicalId) ? $"{item.MediaType}:{item.TmdbId}:{item.PremiereDate:yyyyMMdd}" : item.CanonicalId);
        return CalendarExportService.ToIcs(events, generatedAtUtc: timeProvider.GetUtcNow(), refreshInterval: TimeSpan.FromHours(12));
    }

    private static async Task<bool> HalfMissingAsync(
        IPremiereService premieres, DateOnly start, CalendarPageMode mode, CancellationToken cancellationToken)
    {
        var filters = CalendarFilters.CreateDefault();
        CalendarFilterState.ApplyPageMode(filters, mode);
        CalendarFilterState.Normalize(filters);
        return await premieres.GetSavedPremieresAsync(start, start.AddDays(6), filters, cancellationToken) is null;
    }
}
