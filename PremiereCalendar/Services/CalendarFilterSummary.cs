using System.Globalization;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>
/// Describes the active filters, one text per filter. The count on the calendar and the list in the filter panel
/// both come from here, so they always agree.
/// </summary>
public static class CalendarFilterSummary
{
    public static IReadOnlyList<string> Describe(CalendarFilters filters, CalendarPageMode pageMode)
    {
        var summary = new List<string>();
        void Add(bool active, string text)
        {
            if (active) summary.Add(text);
        }

        Add(pageMode == CalendarPageMode.All && filters.ShowSeries != filters.ShowMovies, filters.ShowSeries ? "Series only" : "Movies only");
        Add(filters.MinScore > 0 || filters.MaxScore < 10, $"Score {Number(filters.MinScore)} to {Number(filters.MaxScore)}");
        Add(filters.MinVoteCount > 0, $"At least {Number(filters.MinVoteCount)} votes");
        Add(filters.Language != LanguageFilter.Both, $"Language {CalendarFilterState.LanguageValue(filters.Language).ToUpperInvariant()}");
        Add(filters.OriginGroup != OriginGroupFilter.AllConfigured, filters.OriginGroup == OriginGroupFilter.DutchLanguage
            ? "Dutch language"
            : $"Country {Codes(CalendarFilterState.OriginCountryValues(filters.OriginGroup))}");
        Add(filters.GenreIds.Count > 0, Choices("Genres", filters.GenreIds.Count));
        Add(filters.SelectedSources.Count > 0, Choices("Where to watch", filters.SelectedSources.Count));
        Add(!string.IsNullOrWhiteSpace(filters.NetworkText), $"Network \"{filters.NetworkText.Trim()}\"");
        Add(!string.IsNullOrWhiteSpace(filters.SearchText), $"Search \"{filters.SearchText.Trim()}\"");
        Add(!string.IsNullOrWhiteSpace(filters.KeywordText), $"Keyword \"{filters.KeywordText.Trim()}\"");
        Add(HasRuntimeFilter(filters.RuntimeMinMinutes, filters.RuntimeMaxMinutes), Runtime("Runtime", filters.RuntimeMinMinutes, filters.RuntimeMaxMinutes));

        // A filter for a hidden media type changes nothing, so it does not count.
        var all = pageMode == CalendarPageMode.All;
        if (pageMode == CalendarPageMode.Series || (all && (filters.ShowSeries || !filters.ShowMovies))) AddMedia("Series", PremiereMediaType.Series, filters.SeriesFilters);
        if (pageMode == CalendarPageMode.Movies || (all && (filters.ShowMovies || !filters.ShowSeries))) AddMedia("Movie", PremiereMediaType.Movie, filters.MovieFilters);
        return summary;

        void AddMedia(string media, PremiereMediaType mediaType, MediaFilterSet set)
        {
            var isMovie = mediaType == PremiereMediaType.Movie;
            Add(set.OriginalLanguages.Count > 0 && !MatchesGlobalLanguageFilter(set, filters),
                $"{media} language {Codes(set.OriginalLanguages)}");
            Add(set.OriginCountries.Count > 0 && !MatchesGlobalOriginFilter(set, filters),
                $"{media} country {Codes(set.OriginCountries)}");
            Add(set.GenreIds.Count > 0 && !MatchesGlobalGenreFilter(set, filters), Choices($"{media} genres", set.GenreIds.Count));
            var watchRegion = string.IsNullOrWhiteSpace(set.WatchRegion) ? "" : $" in {set.WatchRegion.Trim().ToUpperInvariant()}";
            var ownSources = set.SelectedSources.Count > 0 && !MatchesGlobalSourcesFilter(set, filters);
            Add(ownSources || watchRegion.Length > 0,
                ownSources ? Choices($"{media} where to watch{watchRegion}", set.SelectedSources.Count) : $"{media} where to watch{watchRegion}");
            Add(set.MonetizationTypes.Count > 0, Choices($"{media} availabilities", set.MonetizationTypes.Count));
            Add(isMovie && set.MovieReleaseTypes.Count > 0, Choices($"{media} release dates", set.MovieReleaseTypes.Count));
            Add(isMovie && (set.Certifications.Count > 0 || !string.IsNullOrWhiteSpace(set.CertificationCountry)),
                $"{media} certification {(set.Certifications.Count > 0 ? string.Join(", ", set.Certifications) : set.CertificationCountry.Trim())}");
            Add(!isMovie && set.TvStatuses.Count > 0, Choices($"{media} status", set.TvStatuses.Count));
            Add(!isMovie && set.TvTypes.Count > 0, Choices($"{media} type", set.TvTypes.Count));
            Add(!string.IsNullOrWhiteSpace(set.SearchText) && !MatchesGlobalSearchFilter(set, filters), $"{media} search \"{set.SearchText.Trim()}\"");
            Add(!string.IsNullOrWhiteSpace(set.KeywordText) && !MatchesGlobalKeywordFilter(set, filters), $"{media} keyword \"{set.KeywordText.Trim()}\"");
            Add(!string.IsNullOrWhiteSpace(set.SourceText) && !MatchesGlobalNetworkFilter(set, filters), $"{media} network \"{set.SourceText.Trim()}\"");
            Add(HasRuntimeFilter(set.RuntimeMinMinutes, set.RuntimeMaxMinutes) && !MatchesGlobalRuntimeFilter(set, filters),
                Runtime($"{media} runtime", set.RuntimeMinMinutes, set.RuntimeMaxMinutes));
        }
    }

    private static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static string Choices(string label, int count) => $"{label} ({count.ToString(CultureInfo.InvariantCulture)})";

    private static string Codes(IEnumerable<string> values) => string.Join(", ", values.Select(static value => value.Trim().ToUpperInvariant()));

    private static string Runtime(string label, int minMinutes, int maxMinutes) =>
        maxMinutes >= 360 ? $"{label} from {Number(minMinutes)} min" : $"{label} {Number(minMinutes)} to {Number(maxMinutes)} min";

    private static bool MatchesGlobalLanguageFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        var language = CalendarFilterState.LanguageValue(globalFilters.Language);
        return !string.Equals(language, "both", StringComparison.Ordinal)
            && filters.OriginalLanguages.Count == 1
            && string.Equals(filters.OriginalLanguages[0].Trim(), language, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesGlobalOriginFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        var countries = CalendarFilterState.OriginCountryValues(globalFilters.OriginGroup);
        return countries.Count > 0 && SameStringSet(filters.OriginCountries, countries);
    }

    private static bool MatchesGlobalGenreFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return globalFilters.GenreIds.Count > 0 && SameIntSet(filters.GenreIds, globalFilters.GenreIds);
    }

    private static bool MatchesGlobalSourcesFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return globalFilters.SelectedSources.Count > 0 && SameStringSet(filters.SelectedSources, globalFilters.SelectedSources);
    }

    private static bool MatchesGlobalNetworkFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return SameNonEmptyText(filters.SourceText, globalFilters.NetworkText);
    }

    private static bool MatchesGlobalSearchFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return SameNonEmptyText(filters.SearchText, globalFilters.SearchText);
    }

    private static bool MatchesGlobalKeywordFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return SameNonEmptyText(filters.KeywordText, globalFilters.KeywordText);
    }

    private static bool MatchesGlobalRuntimeFilter(MediaFilterSet filters, CalendarFilters globalFilters)
    {
        return HasRuntimeFilter(globalFilters.RuntimeMinMinutes, globalFilters.RuntimeMaxMinutes)
            && filters.RuntimeMinMinutes == globalFilters.RuntimeMinMinutes
            && filters.RuntimeMaxMinutes == globalFilters.RuntimeMaxMinutes;
    }

    private static bool HasRuntimeFilter(int minMinutes, int maxMinutes)
    {
        return minMinutes > 0 || maxMinutes < 360;
    }

    private static bool SameNonEmptyText(string value, string globalValue)
    {
        return !string.IsNullOrWhiteSpace(globalValue)
            && string.Equals(value.Trim(), globalValue.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameStringSet(IReadOnlyCollection<string> values, IReadOnlyCollection<string> globalValues)
    {
        var normalizedValues = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalizedGlobalValues = globalValues
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return normalizedGlobalValues.Count > 0 && normalizedValues.SetEquals(normalizedGlobalValues);
    }

    private static bool SameIntSet(IReadOnlyCollection<int> values, IReadOnlyCollection<int> globalValues)
    {
        var normalizedValues = values
            .Where(id => id > 0)
            .ToHashSet();
        var normalizedGlobalValues = globalValues
            .Where(id => id > 0)
            .ToHashSet();
        return normalizedGlobalValues.Count > 0 && normalizedValues.SetEquals(normalizedGlobalValues);
    }
}
