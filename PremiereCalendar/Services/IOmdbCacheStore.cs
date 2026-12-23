using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public sealed record OmdbCacheEntry(
    string ImdbId,
    OmdbItem Item,
    DateTimeOffset CachedAtUtc,
    string? SuccessObservationId = null);

public sealed record OmdbProviderCacheState(
    DateTimeOffset? RateLimitedUntilUtc,
    string? LastError,
    DateTimeOffset? LastFailureUtc,
    string? RateLimitedKeyMark = null);

public interface IOmdbCacheStore
{
    Task<OmdbCacheEntry?> GetAsync(string imdbId, CancellationToken cancellationToken);

    Task SetAsync(string imdbId, OmdbItem item, DateTimeOffset cachedAtUtc, CancellationToken cancellationToken);

    Task SetWithObservationAsync(string imdbId, OmdbItem item, DateTimeOffset cachedAtUtc,
        string successObservationId, CancellationToken cancellationToken)
        => SetAsync(imdbId, item, cachedAtUtc, cancellationToken);

    Task<OmdbProviderCacheState> GetProviderStateAsync(CancellationToken cancellationToken);

    Task MarkRateLimitedAsync(DateTimeOffset untilUtc, string error, CancellationToken cancellationToken);

    /// <summary>Remembers the pause for one API key only; <paramref name="keyMark"/> recognizes that key.</summary>
    Task MarkRateLimitedAsync(DateTimeOffset untilUtc, string error, string keyMark, CancellationToken cancellationToken)
        => MarkRateLimitedAsync(untilUtc, error, cancellationToken);

    /// <summary>Forgets a pause and its error, because they belong to an API key that is no longer used.</summary>
    Task ClearProviderStateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task MarkFailureAsync(string error, CancellationToken cancellationToken);
}
