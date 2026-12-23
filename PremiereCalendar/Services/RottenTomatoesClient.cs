using System.Collections.Frozen;
using System.Text;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed partial class RottenTomatoesClient : IRottenTomatoesClient
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> AttributeRegexes = new(StringComparer.Ordinal);

    [GeneratedRegex(
        "<search-page-media-row\\b(?<attrs>[^>]*)>(?<body>.*?)</search-page-media-row>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SearchRowRegex();

    [GeneratedRegex(
        "<a\\b(?<attrs>[^>]*)data-qa=[\"']info-name[\"'](?<attrs2>[^>]*)>(?<title>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex InfoNameLinkRegex();

    [GeneratedRegex(
        "<script\\b[^>]*id=[\"']media-scorecard-json[\"'][^>]*>(?<json>.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScorecardJsonRegex();

    [GeneratedRegex("<.*?>", RegexOptions.Singleline)]
    private static partial Regex TagRegex();

    [GeneratedRegex("[^\\p{L}\\p{M}\\p{N}]+")]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("class=[\"'][^\"']*\\bjs-search-no-results\\b[^\"']*[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex NoResultsContainerRegex();

    [GeneratedRegex("Sorry,\\s*no results found for", RegexOptions.IgnoreCase)]
    private static partial Regex NoResultsTextRegex();

    [GeneratedRegex("cf-chl-|<title>\\s*Just a moment|verify you are human", RegexOptions.IgnoreCase)]
    private static partial Regex ChallengePageRegex();

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly RottenTomatoesOptions _options;
    private readonly ILogger<RottenTomatoesClient> _logger;
    private readonly IWikimediaClient? _wikimediaClient;
    private readonly ISingleFlightCoordinator _singleFlight;
    private readonly ProviderResponseCache? _responseCache;
    private readonly PremiereTelemetry? _telemetry;

    public RottenTomatoesClient(
        HttpClient httpClient,
        IMemoryCache cache,
        IOptions<RottenTomatoesOptions> options,
        ILogger<RottenTomatoesClient> logger,
        IWikimediaClient? wikimediaClient = null,
        ISingleFlightCoordinator? singleFlight = null,
        ProviderResponseCache? responseCache = null,
        PremiereTelemetry? telemetry = null)
    {
        _httpClient = httpClient;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
        _wikimediaClient = wikimediaClient;
        _singleFlight = singleFlight ?? new SingleFlightCoordinator();
        _responseCache = responseCache;
        _telemetry = telemetry;
    }

    public bool TryGetCachedScores(
        PremiereMediaType mediaType,
        string title,
        int? year,
        string? wikidataId,
        out RottenTomatoesScores scores)
    {
        scores = RottenTomatoesScores.Empty;
        if (!_options.Enabled || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var normalizedTitle = NormalizeTitle(title);
        if (string.IsNullOrWhiteSpace(normalizedTitle))
        {
            return false;
        }

        var cacheKey = ScoreCacheKey(mediaType, normalizedTitle, year, wikidataId);
        return TryGetVerifiedMemory(cacheKey, out scores!);
    }

    public async Task<RottenTomatoesScores> GetScoresAsync(
        PremiereMediaType mediaType,
        string title,
        int? year,
        string? wikidataId,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
        => (await GetScoresWithStatusAsync(mediaType, title, year, wikidataId, cancellationToken, forceRefresh)).Value;

    public Task<ProviderRefreshResult<RottenTomatoesScores>> GetScoresWithStatusAsync(
        PremiereMediaType mediaType, string title, int? year, string? wikidataId,
        CancellationToken cancellationToken, bool forceRefresh = false)
        => GetScoresWithRefreshPolicyAsync(mediaType, title, year, wikidataId, cancellationToken, forceRefresh, forceIdentifierRefresh: forceRefresh);

    public async Task<ProviderRefreshResult<RottenTomatoesScores>> GetScoresWithRefreshPolicyAsync(
        PremiereMediaType mediaType, string title, int? year, string? wikidataId,
        CancellationToken cancellationToken, bool forceRefresh = false, bool forceIdentifierRefresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.Enabled || string.IsNullOrWhiteSpace(title))
        {
            ProviderOutcomeDiagnostics.Record(_telemetry, "rottentomatoes", "skipped", "disabled");
            return new(RottenTomatoesScores.Empty, true, new("disabled"));
        }
        var key = $"rottentomatoes:{_options.BaseUrl}:{ScoreCacheKey(mediaType, NormalizeTitle(title), year, wikidataId)}:{forceIdentifierRefresh}";
        if (ProviderRefreshScope.Current is { } refresh)
        {
            var cacheKey = ScoreCacheKey(mediaType, NormalizeTitle(title), year, wikidataId);
            return await refresh.RunAsync(key + ":outcome", forceRefresh,
                async token =>
                {
                    var result = await GetScoresCoreAsync(mediaType, title, year, wikidataId, token, forceRefresh, forceIdentifierRefresh);
                    return new ProviderRefreshResult<ProviderRefreshResult<RottenTomatoesScores>>(result, result.Successful);
                },
                cancellationToken,
                result => TryGetVerifiedMemory(cacheKey, out var latest)
                    && ReferenceEquals(latest, result.Value));
        }
        return await GetScoresCoreAsync(mediaType, title, year, wikidataId, cancellationToken, forceRefresh, forceIdentifierRefresh);
    }

    public async Task<RottenTomatoesScores?> TryGetCachedScoresAsync(
        PremiereMediaType mediaType,
        string title,
        int? year,
        string? wikidataId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetCachedScores(mediaType, title, year, wikidataId, out var cached)) return cached;
        if (!_options.Enabled || _responseCache is null || string.IsNullOrWhiteSpace(title)) return null;
        var normalizedTitle = NormalizeTitle(title);
        if (string.IsNullOrWhiteSpace(normalizedTitle)) return null;
        var cacheKey = ScoreCacheKey(mediaType, normalizedTitle, year, wikidataId);
        var requestKey = $"scores-v1:{_options.BaseUrl}:{cacheKey}";
        using var publication = _responseCache.BeginOperation("rottentomatoes", requestKey, forceRefresh: false);
        var persisted = await _responseCache.GetAsync<RottenTomatoesScores>(
            "rottentomatoes", requestKey, TimeSpan.FromHours(Math.Clamp(_options.CacheHours, 1, 168)), cancellationToken);
        if (persisted is null) return null;
        return await publication.PublishAsync(current =>
        {
            if (TryGetVerifiedMemory(cacheKey, out var latest))
                return Task.FromResult(latest);
            if (current)
            {
                _cache.Set(cacheKey, new CachedScores(persisted.Value, true), persisted.ExpiresAtUtc);
            }
            return Task.FromResult(persisted.Value);
        }, cancellationToken);
    }

    private async Task<ProviderRefreshResult<RottenTomatoesScores>> GetScoresCoreAsync(
        PremiereMediaType mediaType,
        string title,
        int? year,
        string? wikidataId,
        CancellationToken cancellationToken,
        bool forceRefresh = false,
        bool forceIdentifierRefresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.Enabled || string.IsNullOrWhiteSpace(title))
        {
            return new(RottenTomatoesScores.Empty, true, new("disabled"));
        }

        var normalizedTitle = NormalizeTitle(title);
        // A title in another script cannot be found by searching; with a Wikidata ID the page is known.
        if (string.IsNullOrWhiteSpace(normalizedTitle)
            || string.IsNullOrWhiteSpace(wikidataId) && !CanSearchByName(normalizedTitle))
        {
            ProviderOutcomeDiagnostics.Record(_telemetry, "rottentomatoes", "skipped", "not_applicable");
            return new(RottenTomatoesScores.Empty, true, new("not_applicable"));
        }

        var cacheKey = ScoreCacheKey(mediaType, normalizedTitle, year, wikidataId);
        var lifetime = TimeSpan.FromHours(Math.Clamp(_options.CacheHours, 1, 168));
        var persistentRequestKey = $"scores-v1:{_options.BaseUrl}:{cacheKey}";
        if (!forceRefresh && TryGetMemory(cacheKey, out var cachedScores, out var cacheVerified)
            && cacheVerified)
        {
            ProviderOutcomeDiagnostics.Record(_telemetry, "rottentomatoes", cachedScores.HasAnyScore ? "completed" : "absent", "cached_response", true);
            return new(cachedScores, cacheVerified);
        }

        return await _singleFlight.RunAsync(
            (forceRefresh ? $"refresh:{cacheKey}" : $"cache:{cacheKey}") + (forceIdentifierRefresh ? ":identifier_refresh" : ""),
            async token =>
            {
                if (!forceRefresh && TryGetMemory(cacheKey, out var flightCachedScores, out var flightVerified)
                    && flightVerified)
                {
                    return new ProviderRefreshResult<RottenTomatoesScores>(flightCachedScores, flightVerified);
                }

                using var publication = _responseCache?.BeginOperation("rottentomatoes", persistentRequestKey, forceRefresh);
                if (!forceRefresh && _responseCache is not null)
                {
                    var persisted = await _responseCache.GetAsync<RottenTomatoesScores>("rottentomatoes", persistentRequestKey, lifetime, token);
                    if (persisted is not null)
                    {
                        return await publication!.PublishAsync(current =>
                        {
                            if (TryGetVerifiedMemory(cacheKey, out var latest))
                                return Task.FromResult(new ProviderRefreshResult<RottenTomatoesScores>(latest, true));
                            if (current)
                            {
                                _cache.Set(cacheKey, new CachedScores(persisted.Value, true), persisted.ExpiresAtUtc);
                            }
                            return Task.FromResult(new ProviderRefreshResult<RottenTomatoesScores>(persisted.Value, current));
                        }, token);
                    }
                }

                var fetchOutcome = new FetchOutcome();
                if (new ProviderFailureCache(_cache, "rottentomatoes", _httpClient.BaseAddress).Get(DateTimeOffset.UtcNow) is { } deferred)
                {
                    RecordFailure(fetchOutcome, deferred);
                    return new ProviderRefreshResult<RottenTomatoesScores>(RottenTomatoesScores.Empty, false, deferred);
                }
                var pageScope = ProviderRefreshScope.Current ?? ProviderRefreshScope.Create();
                var hasIdentifierContext = !string.IsNullOrWhiteSpace(wikidataId);
                var scores = await TryGetScoresByWikidataIdAsync(mediaType, wikidataId, token, forceRefresh, forceIdentifierRefresh, fetchOutcome, pageScope);
                if (!scores.HasAnyScore && ShouldSearchByTitle(mediaType, year, hasIdentifierContext) && CanSearchByName(normalizedTitle))
                {
                    var searchOutcome = new FetchOutcome();
                    scores = await TrackStageAsync("search_fallback", () => SearchAndFetchScoresAsync(
                        mediaType,
                        title.Trim(),
                        normalizedTitle,
                        year,
                        hasIdentifierContext,
                        token,
                        searchOutcome,
                        pageScope,
                        forceRefresh), token, _ => searchOutcome.Successful,
                        result => result.HasAnyScore ? "completed" : "absent");
                    // Scores the search did find count when only the Wikidata lookup before it failed.
                    // A failed page stays unverified, so that it is read again.
                    if (!fetchOutcome.PageRequested && searchOutcome.Successful && scores.HasAnyScore) (fetchOutcome.Successful, fetchOutcome.Failure) = (true, null);
                    else
                    {
                        fetchOutcome.Successful &= searchOutcome.Successful;
                        fetchOutcome.Failure ??= searchOutcome.Failure;
                    }
                }

                if (!fetchOutcome.Successful) return new ProviderRefreshResult<RottenTomatoesScores>(scores, false, fetchOutcome.Failure ?? new("invalid_response"));

                if (publication is not null)
                {
                    return await publication.PublishAsync(async current =>
                    {
                        if (current)
                        {
                            _cache.Set(cacheKey, new CachedScores(scores, fetchOutcome.Successful), lifetime);
                            if (fetchOutcome.Successful) await _responseCache!.SaveAsync("rottentomatoes", persistentRequestKey, scores, token, invalidateOversized: forceRefresh);
                        }
                        else if (!forceRefresh && TryGetMemory(cacheKey, out var latest, out var latestVerified))
                            return new ProviderRefreshResult<RottenTomatoesScores>(latest, latestVerified);
                        return new ProviderRefreshResult<RottenTomatoesScores>(scores, current && fetchOutcome.Successful);
                    }, token, successfulForceCommit: fetchOutcome.Successful);
                }

                _cache.Set(cacheKey, new CachedScores(scores, fetchOutcome.Successful), lifetime);
                ProviderOutcomeDiagnostics.Record(_telemetry, "rottentomatoes", scores.HasAnyScore ? "completed" : "absent", "verified_response");
                return new ProviderRefreshResult<RottenTomatoesScores>(scores, fetchOutcome.Successful);
            },
            cancellationToken);
    }

    private bool TryGetMemory(string cacheKey, out RottenTomatoesScores scores, out bool verified)
    {
        if (_cache.TryGetValue(cacheKey, out object? value))
        {
            if (value is CachedScores entry)
            {
                scores = entry.Scores;
                verified = entry.Verified;
                return true;
            }
            // Compatibility with scores supplied by older in-process consumers.
            if (value is RottenTomatoesScores legacy)
            {
                scores = legacy;
                verified = false;
                return true;
            }
        }
        scores = RottenTomatoesScores.Empty;
        verified = false;
        return false;
    }

    private bool TryGetVerifiedMemory(string cacheKey, out RottenTomatoesScores scores)
        => TryGetMemory(cacheKey, out scores, out var verified) && verified;

    private sealed record CachedScores(RottenTomatoesScores Scores, bool Verified);

    private static string ScoreCacheKey(
        PremiereMediaType mediaType,
        string normalizedTitle,
        int? year,
        string? wikidataId)
    {
        return $"rt:score:{mediaType}:{normalizedTitle}:{year?.ToString(CultureInfo.InvariantCulture) ?? ""}:{wikidataId?.Trim() ?? ""}";
    }

    public async Task<int?> GetTomatometerScoreAsync(
        PremiereMediaType mediaType,
        string title,
        int? year,
        string? wikidataId,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var scores = await GetScoresAsync(mediaType, title, year, wikidataId, cancellationToken, forceRefresh);
        return scores.CriticScore;
    }

    private static bool ShouldSearchByTitle(PremiereMediaType mediaType, int? year, bool hasIdentifierContext)
    {
        return mediaType == PremiereMediaType.Series || hasIdentifierContext || year.HasValue;
    }

    private async Task<RottenTomatoesScores> TryGetScoresByWikidataIdAsync(
        PremiereMediaType mediaType,
        string? wikidataId,
        CancellationToken cancellationToken,
        bool forceRefresh,
        bool forceIdentifierRefresh,
        FetchOutcome fetchOutcome,
        ProviderRefreshScope pageScope)
    {
        if (_wikimediaClient is null || string.IsNullOrWhiteSpace(wikidataId))
        {
            return RottenTomatoesScores.Empty;
        }

        try
        {
            var identifier = await TrackStageAsync("wikidata_identifier",
                () => _wikimediaClient.GetRottenTomatoesIdResultAsync(wikidataId, cancellationToken, forceIdentifierRefresh),
                cancellationToken, result => result.IsSuccess,
                result => string.IsNullOrWhiteSpace(result.Value) ? "absent" : "completed");
            var rottenTomatoesId = identifier.Value;
            if (!identifier.IsSuccess) RecordFailure(fetchOutcome, identifier.Failure ?? new("invalid_response"));
            if (string.IsNullOrWhiteSpace(rottenTomatoesId) || !IsExpectedMediaPath(mediaType, rottenTomatoesId))
            {
                return RottenTomatoesScores.NoPage;
            }

            fetchOutcome.PageRequested = true;
            return await FetchDirectScoresAsync(rottenTomatoesId, fallbackCriticScore: null,
                cancellationToken, fetchOutcome, pageScope, forceRefresh);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fetchOutcome.Successful = false;
            _logger.LogWarning(ex, "Skipping Rotten Tomatoes Wikidata lookup for {WikidataId}.", wikidataId);
            return RottenTomatoesScores.Empty;
        }
    }

    private async Task<RottenTomatoesScores> SearchAndFetchScoresAsync(
        PremiereMediaType mediaType,
        string title,
        string normalizedTitle,
        int? year,
        bool hasIdentifierContext,
        CancellationToken cancellationToken,
        FetchOutcome fetchOutcome,
        ProviderRefreshScope pageScope,
        bool forceRefresh)
    {
        var html = await TrackStageAsync("search_http",
            () => GetStringAsync($"search?search={Uri.EscapeDataString(title)}", cancellationToken, fetchOutcome),
            cancellationToken, _ => fetchOutcome.Successful);
        if (string.IsNullOrWhiteSpace(html))
        {
            if (fetchOutcome.Successful) RecordFailure(fetchOutcome, new("invalid_response", 200));
            return RottenTomatoesScores.Empty;
        }

        var results = ParseSearchResults(html);
        // A transport-successful challenge or changed document does not verify that
        // ratings disappeared. Empty results require the provider's result container.
        var recognizedEmptySearch = NoResultsContainerRegex().IsMatch(html)
                && NoResultsTextRegex().IsMatch(html);
        if (ChallengePageRegex().IsMatch(html)
            || results.Count == 0 && (!recognizedEmptySearch || SearchRowRegex().IsMatch(html)))
        {
            RecordFailure(fetchOutcome, new("invalid_response", 200));
            return RottenTomatoesScores.Empty;
        }

        var match = await TrackStageAsync("search_match",
            () => Task.FromResult(SelectBestSearchResult(results, mediaType, normalizedTitle, year)),
            cancellationToken, completedOutcome: result => result is null ? "absent" : "completed");
        if (match is null)
        {
            return RottenTomatoesScores.NoPage;
        }

        return ShouldFetchDirectSearchMatch(match, year, hasIdentifierContext)
            ? await FetchDirectScoresAsync(match.Url, match.Score, cancellationToken, fetchOutcome, pageScope, forceRefresh)
            : match.Score is null ? RottenTomatoesScores.NoPage : new RottenTomatoesScores(match.Score, AudienceScore: null);
    }

    private static bool ShouldFetchDirectSearchMatch(
        RottenTomatoesSearchResult match,
        int? targetYear,
        bool hasIdentifierContext)
    {
        return match.Score.HasValue
            || hasIdentifierContext
            || (targetYear.HasValue && match.Year.HasValue && YearMatches(match.Year, targetYear));
    }

    private async Task<RottenTomatoesScores> FetchDirectScoresAsync(
        string urlOrPath,
        int? fallbackCriticScore,
        CancellationToken cancellationToken,
        FetchOutcome fetchOutcome,
        ProviderRefreshScope pageScope,
        bool forceRefresh)
    {
        // Keep the search-row fallback outside the page memo: different title matches
        // may supply different fallback scores for the same successfully empty page.
        var started = Stopwatch.GetTimestamp();
        var context = _telemetry?.CaptureDiagnosticContext();
        var cache = "shared";
        var status = "failed";
        try
        {
            // The address can come from Wikidata, which anyone can edit, or from a search page. Only its path is used,
            // so the request never leaves Rotten Tomatoes.
            var baseAddress = _httpClient.BaseAddress!;
            if (!Uri.TryCreate(baseAddress, "/" + PathFromUrlOrId(urlOrPath), out var uri) || uri.Authority != baseAddress.Authority)
            {
                fetchOutcome.Successful = false;
                return new RottenTomatoesScores(fallbackCriticScore, AudienceScore: null);
            }
            var pageKey = "rottentomatoes:page:" + uri.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped);
            var result = await pageScope.RunAsync(pageKey, forceRefresh, async token =>
            {
                cache = "miss";
                var outcome = new FetchOutcome();
                var html = await TrackStageAsync("page_http", () => GetStringAsync(uri.AbsoluteUri, token, outcome, notFoundIsAbsence: true),
                    token, value => outcome.Successful && (!string.IsNullOrWhiteSpace(value) || outcome.VerifiedAbsent),
                    value => outcome.VerifiedAbsent ? "absent" : "completed");
                var scores = outcome.VerifiedAbsent ? RottenTomatoesScores.NoPage : RottenTomatoesScores.Empty;
                if (string.IsNullOrWhiteSpace(html)) outcome.Successful &= outcome.VerifiedAbsent;
                else
                {
                    try
                    {
                        scores = await TrackStageAsync("scorecard_parse",
                            () => Task.FromResult(ParseScorecardScores(html)), token,
                            completedOutcome: result => result.HasAnyScore ? "completed" : "absent");
                    }
                    catch (JsonException)
                    {
                        outcome.Successful = false;
                        _logger.LogWarning("Skipping a malformed Rotten Tomatoes scorecard.");
                    }
                }

                return new ProviderRefreshResult<DirectPageResult>(
                    new DirectPageResult(scores, outcome.Successful, outcome.Failure), outcome.Successful);
            }, cancellationToken, _ => { cache = "hit"; return true; });
            fetchOutcome.Successful &= result.Successful;
            fetchOutcome.Failure ??= result.Failure;
            status = !result.Successful ? "failed" : result.Scores.HasAnyScore ? "completed" : "absent";
            return result.Scores with
            {
                CriticScore = result.Scores.CriticScore ?? fallbackCriticScore,
                NotFound = result.Scores.NotFound && fallbackCriticScore is null
            };
        }
        catch (OperationCanceledException)
        {
            status = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout";
            throw;
        }
        finally
        {
            _telemetry?.RecordDiagnostic("provider.rt.stage.completed", context, new()
            {
                Provider = "rottentomatoes", Stage = "page_lookup", Outcome = status, Cache = cache,
                Reason = forceRefresh ? "force_refresh" : null,
                DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
        }
    }

    private readonly record struct DirectPageResult(RottenTomatoesScores Scores, bool Successful, ProviderFailure? Failure);

    private async Task<T> TrackStageAsync<T>(string stage, Func<Task<T>> action, CancellationToken cancellationToken,
        Func<T, bool>? successful = null, Func<T, string>? completedOutcome = null)
    {
        if (_telemetry is null) return await action();
        var started = Stopwatch.GetTimestamp();
        var context = _telemetry.CaptureDiagnosticContext();
        var outcome = "failed";
        try
        {
            var result = await action();
            outcome = successful is not null && !successful(result) ? "failed"
                : completedOutcome?.Invoke(result) ?? "completed";
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout";
            throw;
        }
        finally
        {
            _telemetry.RecordDiagnostic("provider.rt.stage.completed", context, new()
            {
                Provider = "rottentomatoes", Stage = stage, Outcome = outcome,
                DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
        }
    }

    private async Task<string?> GetStringAsync(string url, CancellationToken cancellationToken, FetchOutcome fetchOutcome, bool notFoundIsAbsence = false)
    {
        var failures = new ProviderFailureCache(_cache, "rottentomatoes", _httpClient.BaseAddress);
        if (failures.Get(DateTimeOffset.UtcNow) is { } deferred)
        {
            RecordFailure(fetchOutcome, deferred);
            return null;
        }
        try
        {
            using var response = await ProviderHttpRetry.SendAsync(
                _httpClient, () => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsAbsence)
            {
                fetchOutcome.VerifiedAbsent = true;
                ProviderOutcomeDiagnostics.Record(_telemetry, "rottentomatoes", "absent", "verified_not_found");
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                var failure = ProviderFailure.FromResponse(response, DateTimeOffset.UtcNow);
                failures.Remember(failure, DateTimeOffset.UtcNow);
                RecordFailure(fetchOutcome, failure);
                return null;
            }
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            var failure = ProviderFailure.FromException(exception);
            failures.Remember(failure, DateTimeOffset.UtcNow);
            RecordFailure(fetchOutcome, failure);
            return null;
        }
    }

    private void RecordFailure(FetchOutcome outcome, ProviderFailure failure)
    {
        outcome.Successful = false;
        outcome.Failure ??= failure;
        _telemetry?.RecordDiagnostic("provider.outcome", _telemetry.CaptureDiagnosticContext(), new()
        {
            Provider = "rottentomatoes", Outcome = "failed", Reason = failure.Reason,
            StatusCode = failure.StatusCode, RetryAtUtc = failure.RetryAtUtc, FromCache = failure.IsLocal
        });
    }

    private sealed class FetchOutcome
    {
        public bool Successful { get; set; } = true;
        public ProviderFailure? Failure { get; set; }
        public bool VerifiedAbsent { get; set; }
        public bool PageRequested { get; set; }
    }

    private static RottenTomatoesSearchResult? SelectBestSearchResult(
        IEnumerable<RottenTomatoesSearchResult> results,
        PremiereMediaType mediaType,
        string normalizedTitle,
        int? year)
    {
        var exactMatches = results
            .Where(result => result.MediaType == mediaType
                && string.Equals(NormalizeTitle(result.Title), normalizedTitle, StringComparison.Ordinal))
            .ToArray();
        var folded = WithoutLatinAccents(normalizedTitle);
        if (exactMatches.Length == 0)
        {
            // "Shogun" is listed for "Sh\u014Dgun"; only when no listing has the title as written.
            exactMatches = results
                .Where(result => result.MediaType == mediaType
                    && string.Equals(WithoutLatinAccents(NormalizeTitle(result.Title)), folded, StringComparison.Ordinal))
                .ToArray();
        }

        if (exactMatches.Length == 0 && folded.Any(char.IsAsciiLetter))
        {
            // "Oshi no Ko" is listed for a title that repeats its name in another script.
            var latin = LatinPart(folded);
            // One shared word, such as "Dr." or "Love", says too little.
            if (latin.Contains(' ')) exactMatches = results
                .Where(result => result.MediaType == mediaType
                    && string.Equals(LatinPart(WithoutLatinAccents(NormalizeTitle(result.Title))), latin, StringComparison.Ordinal))
                .ToArray();
        }

        if (exactMatches.Length == 0)
        {
            return null;
        }

        var yearMatches = exactMatches
            .Where(result => YearMatches(result.Year, year))
            .OrderBy(result => result.Year.HasValue && year.HasValue
                ? Math.Abs(result.Year.Value - year.Value)
                : int.MaxValue)
            .ThenByDescending(result => result.Score.HasValue)
            .ToArray();
        if (yearMatches.Length > 0)
        {
            return yearMatches[0];
        }

        return exactMatches.Length == 1 && !exactMatches[0].Year.HasValue ? exactMatches[0] : null;
    }

    private static bool YearMatches(int? resultYear, int? targetYear)
    {
        return resultYear is null
            || targetYear is null
            || Math.Abs(resultYear.Value - targetYear.Value) <= 1;
    }

    private static IReadOnlyList<RottenTomatoesSearchResult> ParseSearchResults(string html)
    {
        var results = new List<RottenTomatoesSearchResult>();
        foreach (Match row in SearchRowRegex().Matches(html))
        {
            var rowAttributes = row.Groups["attrs"].Value;
            var body = row.Groups["body"].Value;
            var link = InfoNameLinkRegex().Match(body);
            if (!link.Success)
            {
                continue;
            }

            var linkAttributes = link.Groups["attrs"].Value + link.Groups["attrs2"].Value;
            var url = AttributeValue(linkAttributes, "href");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var mediaType = MediaTypeFromUrl(url);
            if (mediaType is null)
            {
                continue;
            }

            var title = CleanHtmlText(link.Groups["title"].Value);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            results.Add(new RottenTomatoesSearchResult(
                mediaType.Value,
                title,
                url,
                ParseScore(AttributeValue(rowAttributes, "tomatometer-score")
                    ?? AttributeValue(rowAttributes, "tomatometerscore")),
                ParseYear(rowAttributes)));
        }

        return results;
    }

    private static RottenTomatoesScores ParseScorecardScores(string html)
    {
        var match = ScorecardJsonRegex().Match(html);
        if (!match.Success)
        {
            // A 200 response can be a challenge, consent or error document.
            // Without a parsed scorecard it does not verify rating absence.
            throw new JsonException("The Rotten Tomatoes scorecard is missing.");
        }

        var json = WebUtility.HtmlDecode(match.Groups["json"].Value).Trim();
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new JsonException("The Rotten Tomatoes scorecard is empty.");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("The Rotten Tomatoes scorecard must be an object.");
        int? criticScore = null;
        int? audienceScore = null;
        if (TryGetProperty(root, "criticsScore", out var criticsScore))
        {
            criticScore = ScoreFromJsonObject(criticsScore);
        }

        if (TryGetProperty(root, "audienceScore", out var rootAudienceScore))
        {
            audienceScore = ScoreFromJsonObject(rootAudienceScore);
        }

        if (TryGetProperty(root, "overlay", out var overlay)
            && TryGetProperty(overlay, "criticsAll", out var criticsAll))
        {
            criticScore ??= ScoreFromJsonObject(criticsAll);
        }

        if (overlay.ValueKind == JsonValueKind.Object
            && TryGetProperty(overlay, "audienceAll", out var audienceAll))
        {
            audienceScore ??= ScoreFromJsonObject(audienceAll);
        }

        return new RottenTomatoesScores(criticScore, audienceScore);
    }

    private static int? ScoreFromJsonObject(JsonElement scoreObject)
    {
        return ReadScoreProperty(scoreObject, "score")
            ?? ReadScoreProperty(scoreObject, "scorePercent")
            ?? ScoreFromLikedCounts(scoreObject);
    }

    private static int? ReadScoreProperty(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var value) => ClampPercent(value),
            JsonValueKind.String => ParseScore(property.GetString()),
            _ => null
        };
    }

    private static int? ScoreFromLikedCounts(JsonElement element)
    {
        var liked = ReadIntProperty(element, "likedCount");
        var notLiked = ReadIntProperty(element, "notLikedCount");
        if (liked is null || notLiked is null || liked + notLiked <= 0)
        {
            return null;
        }

        return ClampPercent((int)Math.Round(liked.Value * 100.0 / (liked.Value + notLiked.Value), MidpointRounding.AwayFromZero));
    }

    private static int? ReadIntProperty(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement property)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in element.EnumerateObject())
            {
                if (string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    property = candidate.Value;
                    return true;
                }
            }
        }

        property = default;
        return false;
    }

    private static int? ParseScore(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().TrimEnd('%');
        return int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var score)
            ? ClampPercent(score)
            : null;
    }

    private static int? ParseYear(string attributes)
    {
        var value = AttributeValue(attributes, "release-year")
            ?? AttributeValue(attributes, "releaseyear")
            ?? AttributeValue(attributes, "start-year")
            ?? AttributeValue(attributes, "startyear");
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    private static int ClampPercent(int value)
    {
        return Math.Clamp(value, 0, 100);
    }

    private static PremiereMediaType? MediaTypeFromUrl(string url)
    {
        var path = PathFromUrlOrId(url);
        if (path.StartsWith("m/", StringComparison.OrdinalIgnoreCase))
        {
            return PremiereMediaType.Movie;
        }

        if (path.StartsWith("tv/", StringComparison.OrdinalIgnoreCase))
        {
            return PremiereMediaType.Series;
        }

        return null;
    }

    private static bool IsExpectedMediaPath(PremiereMediaType mediaType, string urlOrId)
    {
        var path = PathFromUrlOrId(urlOrId);
        return mediaType switch
        {
            PremiereMediaType.Movie => path.StartsWith("m/", StringComparison.OrdinalIgnoreCase),
            PremiereMediaType.Series => path.StartsWith("tv/", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string PathFromUrlOrId(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return uri.AbsolutePath.TrimStart('/');
        }

        return value.Trim().TrimStart('/');
    }

    private static string? AttributeValue(string attributes, string name)
    {
        // Callers pass a small fixed set of attribute names, so the cache stays bounded.
        var regex = AttributeRegexes.GetOrAdd(name, static attributeName => new Regex(
            $"(?:^|\\s){Regex.Escape(attributeName)}\\s*=\\s*[\"'](?<value>.*?)[\"']",
            RegexOptions.IgnoreCase | RegexOptions.Singleline));
        var match = regex.Match(attributes);
        return match.Success ? WebUtility.HtmlDecode(match.Groups["value"].Value) : null;
    }

    private static string CleanHtmlText(string value)
    {
        var withoutTags = TagRegex().Replace(value, " ");
        return WhitespaceRegex().Replace(WebUtility.HtmlDecode(withoutTags), " ").Trim();
    }

    private static string NormalizeTitle(string value)
    {
        var normalized = WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormC).ToLowerInvariant();
        normalized = NonAlphaNumericRegex().Replace(normalized, " ");
        return WhitespaceRegex().Replace(normalized, " ").Trim();
    }

    // A table, not String.Normalize: the app image has no Unicode library, so that call changes nothing there.
    // Latin letters only: in other scripts a mark makes a different letter.
    private static readonly FrozenDictionary<char, string> LatinLetters = new[]
    {
        ("\u00e0\u00e1\u00e2\u00e3\u00e4\u00e5\u0101\u0103\u0105", "a"), ("\u00e7\u0107\u0109\u010b\u010d", "c"),
        ("\u010f\u0111\u00f0", "d"), ("\u00e8\u00e9\u00ea\u00eb\u0113\u0115\u0117\u0119\u011b", "e"),
        ("\u011d\u011f\u0121\u0123", "g"), ("\u0125\u0127", "h"), ("\u00ec\u00ed\u00ee\u00ef\u0129\u012b\u012d\u012f\u0131", "i"),
        ("\u0135", "j"), ("\u0137", "k"), ("\u013a\u013c\u013e\u0140\u0142", "l"), ("\u00f1\u0144\u0146\u0148", "n"),
        ("\u00f2\u00f3\u00f4\u00f5\u00f6\u00f8\u014d\u014f\u0151", "o"), ("\u0155\u0157\u0159", "r"),
        ("\u015b\u015d\u015f\u0161\u0219", "s"), ("\u0163\u0165\u0167\u021b", "t"),
        ("\u00f9\u00fa\u00fb\u00fc\u0169\u016b\u016d\u016f\u0171\u0173", "u"), ("\u0175", "w"),
        ("\u00fd\u00ff\u0177", "y"), ("\u017a\u017c\u017e", "z"), ("\u00df", "ss"), ("\u00e6", "ae"), ("\u0153", "oe")
    }.SelectMany(group => group.Item1.Select(letter => KeyValuePair.Create(letter, group.Item2))).ToFrozenDictionary();

    private static string WithoutLatinAccents(string value)
    {
        var letters = new StringBuilder(value.Length);
        var latin = false;
        foreach (var character in value)
        {
            // A title may also carry the accent as a separate mark.
            if (latin && character is >= '\u0300' and <= '\u036F') continue;
            if (LatinLetters.TryGetValue(character, out var plain))
            {
                letters.Append(plain);
                latin = true;
                continue;
            }

            latin = char.IsAsciiLetter(character);
            letters.Append(character);
        }

        return letters.ToString();
    }

    private static string LatinPart(string folded)
        => WhitespaceRegex().Replace(new string(folded.Where(character => char.IsAscii(character)).ToArray()), " ").Trim();

    // Rotten Tomatoes lists English titles: one written in another script is not found by searching.
    private static bool CanSearchByName(string normalizedTitle)
    {
        var folded = WithoutLatinAccents(normalizedTitle);
        return folded.Any(char.IsAsciiLetter)
            || folded.Any(char.IsAsciiDigit) && !folded.Any(char.IsLetter);
    }

    private sealed record RottenTomatoesSearchResult(
        PremiereMediaType MediaType,
        string Title,
        string Url,
        int? Score,
        int? Year);
}
