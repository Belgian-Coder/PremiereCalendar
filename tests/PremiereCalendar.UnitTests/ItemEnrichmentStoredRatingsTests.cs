using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Fact]
    public async Task StoredRatings_ARefreshKeepsAScoreThatTheRefreshBeforeFilledIn()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var omdb = ItemCacheOmdb("7.1");
        var tomatoes = new FailingStatusTomatoesClient { Filled = new(83, 91) };
        PremiereService Service() => CreateService(ItemCacheMovie(date), omdb: omdb, rottenTomatoes: tomatoes, itemEnrichmentCache: coordinator,
            scoreBackfill: new ScoreBackfillService(null, omdb, new RatingMapper(), tomatoes, NullLogger<ScoreBackfillService>.Instance));

        await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, forceRefresh: true, filters: filters);
        Assert.Equal((83, 91), StoredTomatoes(store));

        clock.Advance(TimeSpan.FromHours(25));
        omdb.ItemsByImdbId["tt0000901"] = omdb.ItemsByImdbId["tt0000901"] with { ImdbRating = "7.5" };
        var shown = Assert.Single(await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters));

        Assert.Equal((7.5, 83, 91), (shown.ImdbScore, shown.RottenTomatoesScore, shown.RottenTomatoesAudienceScore));
        Assert.Equal((83, 91), StoredTomatoes(store));

        // Keeping it asks nobody again at the next opening.
        var (omdbCalls, tomatoesCalls) = (omdb.Calls.Count, tomatoes.Calls);
        await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        Assert.Equal((omdbCalls, tomatoesCalls), (omdb.Calls.Count, tomatoes.Calls));
    }

    [Fact]
    public async Task StoredRatings_ARefreshKeepsAnImdbScoreFilledInWhenTheDatasetStillHasNone()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var down = new FakeOmdbClient { ThrowOnGet = true };
        PremiereService Service() => CreateService(ItemCacheMovie(date), omdb: down, rottenTomatoes: new ComponentTomatoesClient(),
            imdbRatingsStore: new FakeImdbRatingsStore(), itemEnrichmentCache: coordinator,
            scoreBackfill: new ScoreBackfillService(null, ItemCacheOmdb("7.1"), new RatingMapper(), null, NullLogger<ScoreBackfillService>.Instance));

        await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, forceRefresh: true, filters: filters);
        clock.Advance(TimeSpan.FromHours(25));
        var shown = Assert.Single(await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters));

        Assert.Equal((7.1, 1000), (shown.ImdbScore, shown.ImdbVoteCount));
        var calls = down.Calls.Count;
        await Service().GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        Assert.Equal(calls, down.Calls.Count);
    }

    [Fact]
    public async Task StoredRatings_RottenTomatoesItselfStillWithdrawsAFilledInScore()
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var failing = new FailingStatusTomatoesClient { Filled = new(83, 91) };
        await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), rottenTomatoes: failing, itemEnrichmentCache: coordinator,
            scoreBackfill: new ScoreBackfillService(null, ItemCacheOmdb("7.1"), new RatingMapper(), failing, NullLogger<ScoreBackfillService>.Instance))
            .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, forceRefresh: true, filters: filters);
        Assert.Equal((83, 91), StoredTomatoes(store));

        clock.Advance(TimeSpan.FromHours(25));
        var shown = Assert.Single(await CreateService(ItemCacheMovie(date), omdb: ItemCacheOmdb("7.1"), rottenTomatoes: new ComponentTomatoesClient(),
            itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters));

        Assert.Null(shown.RottenTomatoesScore);
        Assert.Equal((null, null), StoredTomatoes(store));
    }

    [Theory]
    [InlineData(true, "critic", "omdb", 3, 1)]
    [InlineData(true, "critic", "dataset", 1, 1)]
    [InlineData(true, "metacritic", "tomatoes", 1, 3)]
    [InlineData(true, "metacritic", "dataset", 1, 1)]
    [InlineData(true, "imdb", "tomatoes", 1, 3)]
    [InlineData(true, "imdb", "dataset", 1, 1)]
    [InlineData(false, "critic", "omdb", 1, 1)]
    [InlineData(false, "critic", "nopage", 1, 1)]
    [InlineData(false, "critic", "omdb+nopage", 1, 1)]
    [InlineData(false, "critic", "dataset", 1, 1)]
    [InlineData(false, "metacritic", "tomatoes", 1, 1)]
    [InlineData(false, "metacritic", "dataset", 1, 1)]
    [InlineData(false, "imdb", "tomatoes", 1, 1)]
    [InlineData(false, "imdb", "dataset", 1, 1)]
    [InlineData(true, "critic", "dataset,off", 1, 0)]
    public Task StoredRatings_AMaintenanceScoreStaysWhenOnlyAnotherProviderAnswers(bool tracked, string filled, string answers,
        int omdbCalls, int tomatoesCalls) => AssertMaintenanceScoreStaysAsync(tracked, filled, answers, omdbCalls, tomatoesCalls);

    [Theory]
    [InlineData(true, "critic", "nopage", 1, 3)]
    [InlineData(true, "critic", "omdb+nopage", 1, 1)]
    [InlineData(false, "critic", "dataset,off", 1, 0)]
    public Task StoredRatings_AMaintenanceScoreStaysWithoutARottenTomatoesPageOrWithItSwitchedOff(bool tracked, string filled, string answers,
        int omdbCalls, int tomatoesCalls) => AssertMaintenanceScoreStaysAsync(tracked, filled, answers, omdbCalls, tomatoesCalls);

    private static async Task AssertMaintenanceScoreStaysAsync(bool tracked, string filled, string answers, int omdbCalls, int tomatoesCalls)
    {
        var date = new DateOnly(2026, 11, 2);
        var clock = new ItemCacheClock();
        var store = new MemoryItemEnrichmentStore(clock);
        var coordinator = ItemCacheCoordinator(store, clock);
        var filters = new CalendarFilters { ShowSeries = false };
        var original = ItemCacheLegacyItem(date, clock) with { ImdbScore = null, WikidataId = "Q901" };
        if (tracked)
        {
            var empty = new FakeOmdbClient();
            empty.ItemsByImdbId["tt0000901"] = new OmdbItem { Response = "True" };
            await CreateService(ItemCacheMovie(date), omdb: empty, rottenTomatoes: answers.EndsWith("off") ? null : new ComponentTomatoesClient(),
                itemEnrichmentCache: coordinator).GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
        }
        else await coordinator.ImportAsync([original], TestContext.Current.CancellationToken);
        var published = filled switch
        {
            "critic" => original with { RottenTomatoesScore = 83 },
            "metacritic" => original with { MetacriticScore = 74 },
            _ => original with { ImdbScore = 6.6, ImdbVoteCount = 66 }
        };
        await coordinator.SynchronizeMaintainedProjectionAsync([original], [published], CalendarCacheMaintenanceKind.Scores, TestContext.Current.CancellationToken);

        for (var round = 0; round < 3; round++)
        {
            clock.Advance(TimeSpan.FromHours(25));
            var omdb = answers.Contains("omdb") ? ItemCacheOmdb("7.5") : new FakeOmdbClient { ThrowOnGet = true };
            IRottenTomatoesClient? tomatoes = answers.EndsWith("off") ? null
                : answers == "tomatoes" ? new ComponentTomatoesClient { Result = new(94, 96) }
                : answers.Contains("nopage") ? new ComponentTomatoesClient { Result = RottenTomatoesScores.NoPage }
                : new ComponentTomatoesClient { Successful = false };
            var shown = Assert.Single(await CreateService(ItemCacheMovie(date), omdb: omdb, rottenTomatoes: tomatoes,
                imdbRatingsStore: answers.StartsWith("dataset") ? new FakeImdbRatingsStore() : null, itemEnrichmentCache: coordinator)
                .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters));
            var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(Assert.Single(store.Records.Values).RatingsJson!)!;
            object? Value(double? imdb, int? critic, int? metacritic) => filled switch { "critic" => critic, "metacritic" => metacritic, _ => imdb };
            object expected = filled switch { "critic" => 83, "metacritic" => 74, _ => 6.6 };
            // Three openings ask the providers as often as before scores were kept.
            for (var again = 0; again < 2; again++)
                await CreateService(ItemCacheMovie(date), omdb: omdb, rottenTomatoes: tomatoes,
                    imdbRatingsStore: answers.StartsWith("dataset") ? new FakeImdbRatingsStore() : null, itemEnrichmentCache: coordinator)
                    .GetPremieresAsync(date, date, TestContext.Current.CancellationToken, filters: filters);
            Assert.Equal((round, expected, expected), (round, Value(ratings.ImdbScore, ratings.RottenTomatoesScore, ratings.MetacriticScore),
                Value(shown.ImdbScore, shown.RottenTomatoesScore, shown.MetacriticScore)));
            Assert.Equal((omdbCalls, tomatoesCalls), (omdb.Calls.Count, (tomatoes as ComponentTomatoesClient)?.Calls ?? 0));
        }
    }

    [Fact]
    public async Task StoredRatings_AFailedFlushKeepsTheContinuedMetadataBesideANewerRatingsWrite()
    {
        await using var fixture = await AtomicRatingsFixture.CreateAsync(fresh: false, "null");
        await fixture.QueueOptionalAsync();
        var attempts = 0;
        fixture.Store.BeforeWrite = async (_, token) =>
        {
            if (++attempts > 1) return;
            // Another occurrence of the title brings a rating while the database fails.
            fixture.Clock.Advance(TimeSpan.FromHours(25));
            await fixture.Session.GetAsync(fixture.Identity, false, (_, _, _, _) => Task.FromResult(new ItemEnrichmentRefresh(null,
                fixture.Ratings with { ImdbScore = 8.6, ExternalValues = new(ImdbScore: 8.6), ExternalFetchedUtc = fixture.Clock.GetUtcNow() })),
                token, ratingsOnly: true);
            throw new IOException("Simulated transient flush failure.");
        };
        await fixture.Session.FlushAsync(TestContext.Current.CancellationToken);
        Assert.True(fixture.Session.HasPendingWrites);
        await fixture.Session.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal(JsonSerializer.Serialize(fixture.Complete), fixture.Current.MetadataJson);
        Assert.Equal(8.6, JsonSerializer.Deserialize<ItemEnrichmentRatings>(fixture.Current.RatingsJson!)!.ImdbScore);
    }

    private static (int?, int?) StoredTomatoes(MemoryItemEnrichmentStore store)
    {
        var ratings = JsonSerializer.Deserialize<ItemEnrichmentRatings>(Assert.Single(store.Records.Values).RatingsJson!)!;
        return (ratings.RottenTomatoesScore, ratings.RottenTomatoesAudienceScore);
    }

    // The lookup of the load fails; the later "fill missing scores" step of the same refresh does get the scores.
    private sealed class FailingStatusTomatoesClient : IRottenTomatoesClient
    {
        public RottenTomatoesScores Filled = RottenTomatoesScores.Empty;
        public int Calls;
        public Task<RottenTomatoesScores> GetScoresAsync(PremiereMediaType mediaType, string title, int? year, string? wikidataId,
            CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult(Filled);
        public Task<ProviderRefreshResult<RottenTomatoesScores>> GetScoresWithStatusAsync(PremiereMediaType mediaType, string title, int? year,
            string? wikidataId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            Calls++;
            return Task.FromResult(new ProviderRefreshResult<RottenTomatoesScores>(RottenTomatoesScores.Empty, false));
        }
    }
}
