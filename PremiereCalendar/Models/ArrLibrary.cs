namespace PremiereCalendar.Models;

/// <summary>The numbers of the titles that one Sonarr or Radarr server holds.</summary>
public sealed class ArrTitles
{
    public static ArrTitles Empty { get; } = new([], [], []);

    private readonly HashSet<int> _tmdb;
    private readonly HashSet<int> _tvdb;
    private readonly HashSet<string> _imdb;

    public ArrTitles(IEnumerable<int> tmdbIds, IEnumerable<int> tvdbIds, IEnumerable<string> imdbIds)
    {
        _tmdb = [.. tmdbIds.Where(id => id > 0)];
        _tvdb = [.. tvdbIds.Where(id => id > 0)];
        _imdb = new(imdbIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
    }

    public bool Contains(PremiereItem item) =>
        item.TmdbId > 0 && _tmdb.Contains(item.TmdbId)
        || item.TvdbId is int tvdb && _tvdb.Contains(tvdb)
        || !string.IsNullOrWhiteSpace(item.ImdbId) && _imdb.Contains(item.ImdbId);
}

/// <summary>What Radarr (movies) and Sonarr (series) already have.</summary>
public sealed record ArrLibrary(ArrTitles Movies, ArrTitles Series)
{
    public static ArrLibrary Empty { get; } = new(ArrTitles.Empty, ArrTitles.Empty);

    public bool Contains(PremiereItem item) =>
        (item.MediaType == PremiereMediaType.Movie ? Movies : Series).Contains(item);
}
