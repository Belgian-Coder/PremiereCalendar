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
    public void ATitleWithoutANumberIsHiddenByItsOwnId()
        => Assert.Equal("external:abc", HiddenTitleService.KeyFor(Episode("external:abc", 0)));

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
