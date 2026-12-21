using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>
/// TMDb reported more change-list pages than can be read. A window of several days carries no items: read it
/// day by day. A single day cannot be split, so <see cref="PartialItems"/> holds the pages that can be read.
/// </summary>
public sealed class TmdbChangeFeedOverflowException(int totalPages, int maximumPages, IReadOnlyList<TmdbChangedItem>? partialItems = null)
    : ExternalApiException($"TMDb changes exceeded the complete-page safety limit ({totalPages} of at most {maximumPages} pages).")
{
    public IReadOnlyList<TmdbChangedItem>? PartialItems { get; } = partialItems;
}
