using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public interface IPremiereService
{
    IAsyncEnumerable<PremiereLoadProgress> StreamPremieresAsync(
        DateOnly start,
        DateOnly end,
        bool forceRefresh = false,
        CalendarFilters? filters = null,
        CancellationToken cancellationToken = default);

    // Refresh membership while preserving the normal freshness of enrichment.
    IAsyncEnumerable<PremiereLoadProgress> StreamSourceRefreshAsync(
        DateOnly start, DateOnly end, CalendarFilters? filters = null,
        CancellationToken cancellationToken = default)
        => StreamPremieresAsync(start, end, true, filters, cancellationToken);

    // The saved result for a week, without asking any source; null when nothing is saved.
    Task<IReadOnlyList<PremiereItem>?> GetSavedPremieresAsync(
        DateOnly start, DateOnly end, CalendarFilters filters, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<PremiereItem>?>(null);

    Task<IReadOnlyList<PremiereItem>> GetPremieresAsync(
        DateOnly start,
        DateOnly end,
        CancellationToken cancellationToken,
        bool forceRefresh = false,
        IProgress<PremiereLoadProgress>? progress = null,
        CalendarFilters? filters = null);
}
