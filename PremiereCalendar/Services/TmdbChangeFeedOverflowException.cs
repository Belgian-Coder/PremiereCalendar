using System.Collections.ObjectModel;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>A window of several days has more change-list pages than can be read; read it day by day.</summary>
public sealed class TmdbChangeFeedOverflowException(int totalPages, int maximumPages)
    : ExternalApiException($"TMDb changes exceeded the complete-page safety limit ({totalPages} of at most {maximumPages} pages).");

/// <summary>
/// Changes that may lack some titles: the pages came from different snapshots of the list, or a single day has
/// more pages than can be read.
/// </summary>
public sealed class TmdbIncompleteChangeList(IList<TmdbChangedItem> changes) : ReadOnlyCollection<TmdbChangedItem>(changes);
