using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class HiddenTitleServiceTests
{
    [Fact]
    public async Task HidingAnEpisodeHidesItsSeriesAndShowingBringsItBack()
    {
        var service = new HiddenTitleService(new Store());
        var episode = Episode("tv:7:s1e1", 7);

        await service.HideAsync(episode, CancellationToken.None);
        await service.HideAsync(Episode("tv:7:s1e2", 7), CancellationToken.None);

        var hidden = Assert.Single(await service.GetAsync(CancellationToken.None));
        Assert.Equal(HiddenTitleService.KeyFor(episode), hidden.Key);
        Assert.Empty(await service.ShowAsync(hidden.Key, CancellationToken.None));
    }

    [Fact]
    public async Task HidingAnUnverifiedEpisodeAlsoHidesLaterEpisodesOfItsSeries()
    {
        var service = new HiddenTitleService(new Store());
        var first = Episode("unverified:1", 0) with { TvdbId = 9000, ExternalCandidateKey = "Series:tvdb:9000:20260504:1:1" };
        var later = Episode("unverified:2", 0) with
        {
            PremiereDate = new DateOnly(2026, 5, 11),
            TvdbId = 9000,
            ExternalCandidateKey = "Series:tvdb:9000:20260511:1:2"
        };

        var hidden = Assert.Single(await service.HideAsync(first, CancellationToken.None));
        var keys = HiddenTitleService.Keys([hidden]);
        Assert.True(HiddenTitleService.IsHidden(later, keys));
        Assert.True(HiddenTitleService.IsHidden(later with { CanonicalId = "tv:7:s1e2", TmdbId = 7 }, keys));
        Assert.False(HiddenTitleService.IsHidden(later with { TvdbId = 9001 }, keys));

        var shown = await service.ShowAsync(hidden.Key, CancellationToken.None);
        Assert.False(HiddenTitleService.IsHidden(later, HiddenTitleService.Keys(shown)));
    }

    [Fact]
    public void ATitleWithoutANumberIsHiddenByItsOwnId()
        => Assert.Equal("external:abc", HiddenTitleService.KeyFor(Episode("external:abc", 0)));

    [Fact]
    public async Task AnUnverifiedTitleStaysHiddenWhenTmdbGetsIt()
    {
        var unverified = Episode("unverified:movie:film:1", 0) with { MediaType = PremiereMediaType.Movie, ExternalCandidateKey = "Movie:provider:Trakt:9" };
        var service = new HiddenTitleService(new Store());
        await service.HideAsync(unverified, CancellationToken.None);

        var keys = HiddenTitleService.Keys(await service.GetAsync(CancellationToken.None));
        Assert.True(HiddenTitleService.IsHidden(unverified with { CanonicalId = "movie:7", TmdbId = 7 }, keys));
        Assert.False(HiddenTitleService.IsHidden(Episode("tv:8", 8), keys));
    }

    [Fact]
    public async Task AListThatCannotBeReadIsKeptBeforeItIsReplaced()
    {
        var store = new Store();
        await store.SetValueAsync(HiddenTitleService.StorageKey, "{broken", CancellationToken.None);

        await new HiddenTitleService(store).HideAsync(Episode("tv:7", 7), CancellationToken.None);

        Assert.Equal("{broken", await store.GetValueAsync("Unreadable." + HiddenTitleService.StorageKey, CancellationToken.None));
    }

    private static PremiereItem Episode(string id, int tmdbId) => new()
    {
        CanonicalId = id, Type = PremiereItemType.SeriesEpisode, MediaType = PremiereMediaType.Series,
        TmdbId = tmdbId, Title = "Series", PremiereDate = new DateOnly(2026, 5, 4)
    };

    private sealed class Store : IAppStateStore
    {
        private readonly Dictionary<string, string> _values = [];
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken) { _values[key] = value; return Task.CompletedTask; }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken) { _values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(_values.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary());
    }
}
