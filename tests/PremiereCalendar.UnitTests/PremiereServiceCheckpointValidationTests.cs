using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Fact]
    public async Task AMovieOnlyCheckpointOfAMixedSourceIsNotReusedWhenSeriesAreAskedToo()
    {
        var date = new DateOnly(2026, 11, 2);
        var feed = new FakeDiscoveryProvider
        {
            Candidates = [new ExternalPremiereCandidate(PremiereMediaType.Series, date, "Brand new show", null, null, null, "Mixed feed",
                    IsSeriesEpisode: true, SeasonNumber: 1, EpisodeNumber: 1),
                new ExternalPremiereCandidate(PremiereMediaType.Movie, date, "Brand new movie", null, null, null, "Mixed feed")]
        };
        var service = CreateService(new FakeTmdbClient(), discoveryProviders: [feed]);
        var checkpoints = new Dictionary<string, IReadOnlyList<PremiereItem>>(StringComparer.Ordinal);
        await foreach (var update in service.StreamCoreAsync(date, date, filters: new CalendarFilters { ShowSeries = false },
            cancellationToken: TestContext.Current.CancellationToken))
            if (update.CheckpointKey is { } key && update.SourceName == feed.DisplayName && update.Phase == "complete" && !update.IsFinal)
                checkpoints[key] = update.SourceItems;
        Assert.Single(checkpoints);

        var titles = new List<string>();
        await foreach (var update in CreateService(new FakeTmdbClient(), discoveryProviders: [feed]).StreamCoreAsync(date, date,
            filters: new CalendarFilters(), resumeState: new ProviderWorkResumeState(checkpoints, null),
            cancellationToken: TestContext.Current.CancellationToken))
            if (update.IsFinal) titles.AddRange(update.Items.Select(item => item.Title));

        Assert.Contains("Brand new show", titles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ResumedSourceCheckpointIsReusedOnlyWhileItemGenerationAndDiscoveryVersionRemainValid(bool invalidate, bool olderDiscovery)
    {
        using var files = new DegradedCoverageFiles();
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var initial = CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"),
            calendarCache: files.CreateCache(), itemEnrichmentCache: coordinator);
        var checkpoints = new Dictionary<string, IReadOnlyList<PremiereItem>>(StringComparer.Ordinal);
        await foreach (var update in initial.StreamCoreAsync(date, date, filters: filters, cancellationToken: TestContext.Current.CancellationToken))
        {
            var key = update.CheckpointKey;
            if (update.Phase != "complete" || update.IsFinal || update.HasSourceErrors || key is null
                || !update.SourceName.StartsWith("TMDb movies", StringComparison.Ordinal)) continue;
            var version = $"v{PremiereService.DiscoveryCheckpointVersion}:";
            Assert.StartsWith(version, key, StringComparison.Ordinal);
            checkpoints[olderDiscovery ? key[version.Length..] : key] = update.SourceItems;
            break; // Preemption after the source checkpoint, before final week publication.
        }
        Assert.Single(checkpoints);
        Assert.Equal(112, Assert.Single(checkpoints.Values.Single()).RuntimeMinutes);
        clock.Advance(TimeSpan.FromMinutes(1));
        if (invalidate)
            await store.InvalidateTmdbAsync(PremiereMediaType.Movie, [901], clock.GetUtcNow(), CancellationToken.None);
        var fresh = ItemCacheMovie(date);
        fresh.MovieDetailsById[901] = fresh.MovieDetailsById[901] with { Runtime = 144 };
        var trakt = new DegradedTraktClient();
        var resumed = CreateService(fresh, omdb: ItemCacheOmdb("7.1"), calendarCache: files.CreateCache(),
            discoveryProviders: [new TraktDiscoveryProvider(trakt)], itemEnrichmentCache: coordinator);
        PremiereLoadProgress? final = null;
        await foreach (var update in resumed.StreamCoreAsync(date, date, filters: filters, resumeState: new ProviderWorkResumeState(checkpoints, null), cancellationToken: TestContext.Current.CancellationToken))
            if (update.IsFinal) final = update;

        Assert.NotNull(final);
        Assert.True(final.HasSourceErrors);
        Assert.True(final.IsDegradedResult);
        Assert.True(final.IsReusableDegraded);
        Assert.DoesNotContain("Item cache validation", final.FailedSourceNames);
        Assert.Equal("trakt", Assert.Single(final.UnavailableSources).Provider);
        var item = Assert.Single(final.Items);
        Assert.Equal(invalidate ? 144 : 112, item.RuntimeMinutes);
        Assert.Equal(invalidate ? 1 : 0, item.EnrichmentVersion?.Generation);
        if (invalidate)
        {
            Assert.NotEmpty(fresh.MovieCalls);
            Assert.All(fresh.MovieCalls, call => Assert.True(call.ForceRefresh));
            Assert.True(Assert.Single(fresh.MovieDetailCalls).ForceRefresh);
        }
        else if (olderDiscovery)
        {
            Assert.NotEmpty(fresh.MovieCalls); // Discovery runs again; unchanged item details stay cached.
        }
        else
        {
            Assert.Empty(fresh.MovieCalls);
            Assert.Empty(fresh.MovieDetailCalls);
        }
        var snapshot = await files.ReadAsync(date);
        Assert.False(snapshot.IsComplete);
        Assert.True(snapshot.CanReuseDegraded(DateTimeOffset.UtcNow));
        Assert.Equal(item.EnrichmentVersion, Assert.Single(snapshot.Items).EnrichmentVersion);
    }
}
