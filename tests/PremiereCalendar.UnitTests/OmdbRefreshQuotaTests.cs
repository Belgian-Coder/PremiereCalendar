using Microsoft.Extensions.Caching.Memory;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class OmdbRefreshQuotaTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("20 Dec 2026", 25, true)]    // just released: scores move, ask daily
    [InlineData("30 Dec 2026", 25, true)]    // about to be released
    [InlineData("10 Mar 2027", 25, false)]   // far ahead: nothing to score yet
    [InlineData("10 Mar 2027", 200, true)]
    [InlineData("01 Dec 2026", 25, false)]
    [InlineData("01 Dec 2026", 100, true)]
    [InlineData("01 Sep 2026", 100, false)]
    [InlineData("01 Sep 2024", 500, false)]
    [InlineData("N/A", 25, false)]
    [InlineData(null, 100, true)]
    public async Task ARoutineRefreshAsksOmdbOnlyWhenTheScoresCanHaveMoved(string? released, int ageHours, bool asks)
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://omdb.test/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new SavedAnswer(new OmdbCacheEntry("tt001", new OmdbItem { Response = "True", ImdbRating = "7.0", Released = released },
            Now.AddHours(-ageHours)));
        var client = new OmdbClient(http, cache, Microsoft.Extensions.Options.Options.Create(new OmdbOptions { Enabled = true, ApiKey = "test" }),
            cacheStore: store, timeProvider: new FixedClock());

        var result = await client.RefreshByImdbIdAsync("tt001", TestContext.Current.CancellationToken);

        Assert.True(result.Successful);
        Assert.Equal(asks ? 1 : 0, handler.Requests);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("{\"Response\":\"True\",\"imdbRating\":\"7.5\"}") });
        }
    }

    private sealed class SavedAnswer(OmdbCacheEntry entry) : IOmdbCacheStore
    {
        public Task<OmdbCacheEntry?> GetAsync(string imdbId, CancellationToken cancellationToken) => Task.FromResult<OmdbCacheEntry?>(entry);
        public Task SetAsync(string imdbId, OmdbItem item, DateTimeOffset cachedAtUtc, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<OmdbProviderCacheState> GetProviderStateAsync(CancellationToken cancellationToken)
            => Task.FromResult(new OmdbProviderCacheState(null, null, null));
        public Task MarkRateLimitedAsync(DateTimeOffset untilUtc, string error, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkFailureAsync(string error, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
