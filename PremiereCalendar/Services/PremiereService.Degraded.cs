using System.Diagnostics;
using System.Text.Json;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public sealed partial class PremiereService
{
    private static IReadOnlyList<PremiereItem> PreserveUndiscoveredRows(IReadOnlyList<PremiereItem> incoming,
        IReadOnlyList<PremiereItem> prior)
    {
        var refreshedIds = incoming.Where(item => !string.IsNullOrWhiteSpace(item.CanonicalId))
            .Select(item => item.CanonicalId).ToHashSet(StringComparer.Ordinal);
        var priorById = prior.Where(item => !string.IsNullOrWhiteSpace(item.CanonicalId))
            .GroupBy(item => item.CanonicalId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var current = incoming.Select(item => !string.IsNullOrWhiteSpace(item.CanonicalId)
            && priorById.TryGetValue(item.CanonicalId, out var old) ? KeepUnreportedScores(item, old) : item);
        // An earlier unconfirmed or date-only card can be the same title as a new one with another ID.
        return ReconcileAndSortMergedItems(current.Concat(prior.Where(item => string.IsNullOrWhiteSpace(item.CanonicalId)
            || !refreshedIds.Contains(item.CanonicalId))));
    }

    // The new card replaces the old one, and a partial load cannot prove that a score it lacks is gone.
    private static PremiereItem KeepUnreportedScores(PremiereItem item, PremiereItem old)
    {
        if (!string.IsNullOrWhiteSpace(item.ImdbId) && !string.IsNullOrWhiteSpace(old.ImdbId)
            && !string.Equals(item.ImdbId, old.ImdbId, StringComparison.OrdinalIgnoreCase))
            return item;
        return item with
        {
            ImdbId = item.ImdbId ?? old.ImdbId, ImdbUrl = item.ImdbUrl ?? old.ImdbUrl,
            ImdbScore = item.ImdbScore ?? old.ImdbScore, ImdbVoteCount = item.ImdbVoteCount ?? old.ImdbVoteCount,
            RottenTomatoesScore = item.RottenTomatoesScore ?? old.RottenTomatoesScore,
            RottenTomatoesAudienceScore = item.RottenTomatoesAudienceScore ?? old.RottenTomatoesAudienceScore,
            MetacriticScore = item.MetacriticScore ?? old.MetacriticScore
        };
    }

    // A partial load may not erase an earlier row. A title that all its earlier sources reported again is current,
    // though: merged with its old row, the old date would win the tie and be saved again.
    private static IReadOnlyList<PremiereItem> NotReportedAgain(IReadOnlyList<PremiereItem> seed, IReadOnlyList<PremiereItem> incoming)
    {
        var reported = incoming.Where(item => !string.IsNullOrWhiteSpace(item.CanonicalId))
            .GroupBy(item => item.CanonicalId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.SelectMany(item => item.SourceNames).ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);
        return seed.Where(old => string.IsNullOrWhiteSpace(old.CanonicalId) || !reported.TryGetValue(old.CanonicalId, out var names)
            || old.SourceNames.Any(name => !names.Contains(name))).ToArray();
    }

    private static SourceUnavailableNotice? OptionalAccessDenial(string sourceName, Exception error)
    {
        var leaves = Unwrap(error).ToArray();
        if (leaves.Length == 0) return null;
        var failures = leaves.Select(ProviderFailure.FromException).ToArray();
        if (failures.Any(failure => failure.StatusCode is not (401 or 403)
            || failure.RetryAtUtc is not { } retry || retry <= DateTimeOffset.UtcNow)) return null;
        var notice = new SourceUnavailableNotice(ProviderKeyForSource(sourceName), "authentication_denied",
            failures[0].StatusCode!.Value, failures.Min(failure => failure.RetryAtUtc)!.Value);
        return notice.IsOptionalAccessDenial ? notice : null;
    }

    private static IEnumerable<Exception> Unwrap(Exception error)
    {
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                foreach (var leaf in Unwrap(inner)) yield return leaf;
        }
        else if (error.InnerException is { } inner && error is not ProviderRequestException)
        {
            foreach (var leaf in Unwrap(inner)) yield return leaf;
        }
        else yield return error;
    }

    private static PremiereLoadProgress WithDegradedCoverage(PremiereLoadProgress progress,
        IReadOnlyList<SourceUnavailableNotice> unavailableSources, bool reusable)
        => progress with
        {
            HasSourceErrors = true, UnavailableSources = unavailableSources, IsReusableDegraded = reusable,
            IsDegradedResult = reusable || progress.IsDegradedResult,
            FailedSourceNames = unavailableSources.Select(source => source.DisplayName).Distinct().ToArray(),
            RetryAfterUtc = unavailableSources.Min(source => source.RetryAtUtc), Phase = "degraded",
            ProgressText = "Some sources are temporarily unavailable; results may be incomplete."
        };

    private async Task<bool> SaveDegradedCalendarCacheAsync(DateOnly start, DateOnly end, CalendarFilters? filters,
        PremiereDiscoveryCriteria criteria, IReadOnlyList<PremiereItem> items,
        IReadOnlyList<SourceUnavailableNotice> unavailableSources, IReadOnlyDictionary<string, string?> baselines, DateTimeOffset refreshStartedUtc,
        ProviderWorkResumeState? resumeState, CancellationToken cancellationToken, PremiereDiscoveryCriteria? fetched = null)
    {
        var started = Stopwatch.GetTimestamp();
        var saved = false;
        try
        {
            await PublishCalendarCacheAsync(resumeState, async token =>
            {
                if (!ShouldUseSharedMediaCache(criteria))
                    saved = await _cacheOrchestrator.WriteDegradedAsync(start, end, criteria.CacheKey(), items, unavailableSources,
                        refreshStartedUtc, token, baselines.GetValueOrDefault(criteria.CacheKey()));
                else
                {
                    saved = true;
                    foreach (var mode in new[] { CalendarPageMode.Series, CalendarPageMode.Movies })
                    {
                        var mediaFilters = FiltersForPageMode(filters, mode);
                        var media = mode == CalendarPageMode.Series ? PremiereMediaType.Series : PremiereMediaType.Movie;
                        if (!Fetches(fetched, media)) continue;
                        var key = PremiereDiscoveryCriteria.FromFilters(mediaFilters).CacheKey();
                        saved &= await _cacheOrchestrator.WriteDegradedAsync(start, end,
                            key, items.Where(item => item.MediaType == media).ToArray(),
                            unavailableSources, refreshStartedUtc, token, baselines.GetValueOrDefault(key));
                    }
                }
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not persist unavailable-source calendar coverage.");
            _telemetry.RecordDiagnostic("calendar.cache.degraded", details: new()
            {
                Outcome = "failed", Reason = ex.GetType().Name, Count = items.Count, CacheKey = criteria.CacheKey(),
                WeekStart = start, WeekEnd = end, DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
            return false;
        }
        _telemetry.RecordDiagnostic("calendar.cache.degraded", details: new()
        {
            Outcome = saved ? "saved" : "not_saved", Reason = "optional_source_access_denied", Count = items.Count,
            CacheKey = criteria.CacheKey(), WeekStart = start, WeekEnd = end,
            RetryAtUtc = unavailableSources.Min(source => source.RetryAtUtc),
            DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
        });
        return saved;
    }

    private async Task<IReadOnlyDictionary<string, string?>> CaptureDegradedBaselinesAsync(DateOnly start, DateOnly end,
        CalendarFilters? filters, PremiereDiscoveryCriteria criteria, CancellationToken cancellationToken)
    {
        var keys = ShouldUseSharedMediaCache(criteria)
            ? new[] { CalendarPageMode.Series, CalendarPageMode.Movies }.Select(mode =>
                PremiereDiscoveryCriteria.FromFilters(FiltersForPageMode(filters, mode)).CacheKey()).ToArray()
            : [criteria.CacheKey()];
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in keys)
            result[key] = (await _cacheOrchestrator.ReadSnapshotAsync(start, end, key, cancellationToken))?.Generation;
        return result;
    }
}
