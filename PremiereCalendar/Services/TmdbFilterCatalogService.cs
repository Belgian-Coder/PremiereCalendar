using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class TmdbFilterCatalogService : IFilterCatalogService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromDays(1);

    private readonly ITmdbClient _tmdbClient;
    private readonly IMemoryCache _cache;
    private readonly TmdbOptions _options;
    private readonly ILogger<TmdbFilterCatalogService> _logger;

    public TmdbFilterCatalogService(
        ITmdbClient tmdbClient,
        IMemoryCache cache,
        IOptions<TmdbOptions> options,
        ILogger<TmdbFilterCatalogService> logger)
    {
        _tmdbClient = tmdbClient;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<FilterCatalog> GetCatalogAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        const string cacheKey = "tmdb:filter-catalog";
        if (!forceRefresh && _cache.TryGetValue(cacheKey, out FilterCatalog? cached) && cached is not null)
        {
            return cached;
        }

        // A list that cannot be loaded falls back on its own, so the other lists keep their real values.
        var previous = _cache.Get<FilterCatalog>(cacheKey) ?? FallbackCatalog;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var movieGenres = LoadAsync(async () => GenreOptions(await _tmdbClient.GetGenresAsync(PremiereMediaType.Movie, cancellationToken, forceRefresh)), previous.MovieGenres);
        var seriesGenres = LoadAsync(async () => GenreOptions(await _tmdbClient.GetGenresAsync(PremiereMediaType.Series, cancellationToken, forceRefresh)), previous.SeriesGenres);
        var languages = LoadAsync(async () => LanguageOptions(await _tmdbClient.GetLanguagesAsync(cancellationToken, forceRefresh)), previous.Languages);
        var countries = LoadAsync(async () => CountryOptions(await _tmdbClient.GetCountriesAsync(cancellationToken, forceRefresh)), previous.Countries);
        var movieCertifications = LoadAsync(async () => CertificationOptions(await _tmdbClient.GetCertificationsAsync(PremiereMediaType.Movie, cancellationToken, forceRefresh)), previous.MovieCertifications);
        var seriesCertifications = LoadAsync(async () => CertificationOptions(await _tmdbClient.GetCertificationsAsync(PremiereMediaType.Series, cancellationToken, forceRefresh)), previous.SeriesCertifications);
        var movieProviders = LoadAsync(() => GetProviderOptionsAsync(PremiereMediaType.Movie, cancellationToken, forceRefresh), previous.MovieProviders);
        var seriesProviders = LoadAsync(() => GetProviderOptionsAsync(PremiereMediaType.Series, cancellationToken, forceRefresh), previous.SeriesProviders);
        await Task.WhenAll(movieGenres, seriesGenres, languages, countries, movieCertifications, seriesCertifications, movieProviders, seriesProviders);

        var catalog = new FilterCatalog
        {
            MovieGenres = await movieGenres,
            SeriesGenres = await seriesGenres,
            Languages = await languages,
            Countries = await countries,
            MovieProviders = await movieProviders,
            SeriesProviders = await seriesProviders,
            MovieCertifications = await movieCertifications,
            SeriesCertifications = await seriesCertifications,
            IsIncomplete = !failures.IsEmpty
        };

        // An incomplete catalog is not kept, so the next request tries the missing lists again.
        if (failures.TryPeek(out var failure))
            _logger.LogWarning(failure, "Could not load {FailedListCount} of 8 TMDb filter lists; using previous or local values for those.", failures.Count);
        else
            _cache.Set(cacheKey, catalog, CacheDuration);
        return catalog;

        async Task<IReadOnlyList<FilterOption>> LoadAsync(Func<Task<IReadOnlyList<FilterOption>>> load, IReadOnlyList<FilterOption> fallback)
        {
            try
            {
                return await load();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Enqueue(ex);
                return fallback;
            }
        }
    }

    private async Task<IReadOnlyList<FilterOption>> GetProviderOptionsAsync(
        PremiereMediaType mediaType,
        CancellationToken cancellationToken,
        bool forceRefresh)
    {
        var regions = _options.SourceRegions
            .Where(region => !string.IsNullOrWhiteSpace(region))
            .Select(region => region.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (regions.Length == 0)
        {
            regions = [""];
        }

        var tasks = regions.Select(async region => new RegionalProviderGroup(
            region,
            await _tmdbClient.GetWatchProvidersAsync(mediaType, region, cancellationToken, forceRefresh)));
        var providerGroups = await Task.WhenAll(tasks);

        return ProviderOptions(providerGroups
            .SelectMany(group => group.Providers.Select(provider => new RegionalProvider(provider, group.Region))));
    }

    private IReadOnlyList<FilterOption> ProviderOptions(IEnumerable<RegionalProvider> providers)
    {
        var providerEntries = providers
            .Where(entry => entry.Provider.ProviderId > 0 && !string.IsNullOrWhiteSpace(entry.Provider.ProviderName))
            .ToArray();

        var configuredRegions = _options.SourceRegions
            .Where(region => !string.IsNullOrWhiteSpace(region))
            .ToArray();

        if (configuredRegions.Length == 0)
        {
            return providerEntries
                .GroupBy(entry => entry.Provider.ProviderName!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var ordered = group
                        .OrderBy(entry => entry.Provider.DisplayPriority ?? int.MaxValue)
                        .ThenBy(entry => entry.Provider.ProviderId)
                        .ToArray();
                    var preferred = ordered[0];
                    var providerName = preferred.Provider.ProviderName!.Trim();

                    return new FilterOption(
                        SourceFilterValue.Providers(ordered.Select(entry => entry.Provider.ProviderId), providerName),
                        providerName);
                })
                .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var groups = providerEntries
            .GroupBy(
                entry => entry.Provider.ProviderId,
                entry => entry,
                EqualityComparer<int>.Default)
            .Select(group =>
            {
                var preferred = group
                    .OrderBy(entry => entry.Provider.DisplayPriority ?? int.MaxValue)
                    .ThenBy(entry => entry.Provider.ProviderName, StringComparer.OrdinalIgnoreCase)
                    .First();

                var regions = group
                    .Select(entry => entry.Region)
                    .Where(region => !string.IsNullOrWhiteSpace(region))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(SourceRegionOrder)
                    .ThenBy(region => region, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var providerName = preferred.Provider.ProviderName!.Trim();
                var label = regions.Length == 0
                    ? providerName
                    : $"{providerName} ({string.Join('/', regions)})";

                return new FilterOption(
                    SourceFilterValue.Provider(preferred.Provider.ProviderId, providerName),
                    label);
            })
            .ToArray();

        return groups
            .OrderBy(option => SourceFilterValue.Label(option.Value), StringComparer.OrdinalIgnoreCase)
            .ThenBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<FilterOption> GenreOptions(IEnumerable<TmdbGenre> genres)
    {
        return genres
            .Where(genre => genre.Id > 0 && !string.IsNullOrWhiteSpace(genre.Name))
            .Select(genre => new FilterOption(genre.Id.ToString(CultureInfo.InvariantCulture), genre.Name!))
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<FilterOption> LanguageOptions(IEnumerable<TmdbConfigurationLanguage> languages)
    {
        return languages
            .Where(language => !string.IsNullOrWhiteSpace(language.Iso6391))
            .Select(language =>
            {
                var label = !string.IsNullOrWhiteSpace(language.EnglishName) && language.EnglishName != "No Language"
                    ? language.EnglishName!
                    : language.Name ?? language.Iso6391!;
                return LanguageOption(language.Iso6391!, label);
            })
            .GroupBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // TMDb has no separate Flemish code: "nl" covers Dutch and Flemish.
    private static FilterOption LanguageOption(string code, string label)
    {
        return string.Equals(code, "nl", StringComparison.OrdinalIgnoreCase)
            ? new FilterOption(code, "Dutch / Flemish (NL)")
            : new FilterOption(code, $"{label} ({code.ToUpperInvariant()})");
    }

    private static IReadOnlyList<FilterOption> CountryOptions(IEnumerable<TmdbConfigurationCountry> countries)
    {
        return countries
            .Where(country => !string.IsNullOrWhiteSpace(country.Iso31661))
            .Select(country =>
            {
                var label = !string.IsNullOrWhiteSpace(country.EnglishName)
                    ? country.EnglishName!
                    : country.NativeName ?? country.Iso31661!;
                return new FilterOption(country.Iso31661!, $"{label} ({country.Iso31661!.ToUpperInvariant()})");
            })
            .GroupBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private int SourceRegionOrder(string region)
    {
        var index = Array.FindIndex(
            _options.SourceRegions,
            configured => string.Equals(configured, region, StringComparison.OrdinalIgnoreCase));

        return index >= 0 ? index : int.MaxValue;
    }

    private static IReadOnlyList<FilterOption> CertificationOptions(TmdbCertificationResponse? response)
    {
        if (response?.Certifications is not { Count: > 0 } certifications)
        {
            return [];
        }

        return certifications
            .SelectMany(region => region.Value
                .Where(certification => !string.IsNullOrWhiteSpace(certification.Certification))
                .Select(certification => new FilterOption(
                    $"{region.Key}:{certification.Certification}",
                    $"{region.Key} {certification.Certification}")))
            .DistinctBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static readonly FilterCatalog FallbackCatalog = new()
    {
        MovieGenres =
        [
            new("28", "Action"),
            new("12", "Adventure"),
            new("16", "Animation"),
            new("35", "Comedy"),
            new("80", "Crime"),
            new("99", "Documentary"),
            new("18", "Drama"),
            new("10751", "Family"),
            new("14", "Fantasy"),
            new("36", "History"),
            new("27", "Horror"),
            new("10402", "Music"),
            new("9648", "Mystery"),
            new("10749", "Romance"),
            new("878", "Science Fiction"),
            new("10770", "TV Movie"),
            new("53", "Thriller"),
            new("10752", "War"),
            new("37", "Western")
        ],
        SeriesGenres =
        [
            new("10759", "Action & Adventure"),
            new("16", "Animation"),
            new("35", "Comedy"),
            new("80", "Crime"),
            new("99", "Documentary"),
            new("18", "Drama"),
            new("10751", "Family"),
            new("10762", "Kids"),
            new("9648", "Mystery"),
            new("10763", "News"),
            new("10764", "Reality"),
            new("10765", "Sci-Fi & Fantasy"),
            new("10766", "Soap"),
            new("10767", "Talk"),
            new("10768", "War & Politics"),
            new("37", "Western")
        ],
        Languages =
        [
            new("en", "English (EN)"),
            LanguageOption("nl", "Dutch"),
            new("fr", "French (FR)")
        ],
        Countries =
        [
            new("BE", "Belgium (BE)"),
            new("US", "United States of America (US)"),
            new("GB", "United Kingdom (GB)"),
            new("AU", "Australia (AU)")
        ]
    };

    private sealed record RegionalProviderGroup(string Region, IReadOnlyList<TmdbWatchProvider> Providers);

    private sealed record RegionalProvider(TmdbWatchProvider Provider, string Region);
}
