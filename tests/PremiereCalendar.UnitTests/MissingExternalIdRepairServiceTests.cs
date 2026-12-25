using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed partial class PremiereServiceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RepairReplacesAnUnusableTvdbId(int tvdbId)
    {
        var tmdb = new FakeTmdbClient();
        tmdb.TvDetailsById[5] = new TmdbDetailsWithExtras { ExternalIds = new TmdbExternalIds { TvdbId = 81189 } };
        var item = new PremiereItem
        {
            TmdbId = 5, Title = "Show", MediaType = PremiereMediaType.Series, ImdbId = "tt0000005", TvdbId = tvdbId,
            PremiereDate = new DateOnly(2026, 5, 4)
        };

        var result = await new MissingExternalIdRepairService(tmdb,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MissingExternalIdRepairService>.Instance)
            .RepairItemsAsync([item], CancellationToken.None);

        Assert.Equal(81189, Assert.Single(result.Items).TvdbId);
    }

    // Passes before and after: a refresh asks TMDb nothing extra for a missing Wikidata ID.
    [Fact]
    public async Task ARefreshDoesNotLookUpATitleThatMissesOnlyTheWikidataId()
    {
        var tmdb = new FakeTmdbClient();
        tmdb.TvDetailsById[5] = new TmdbDetailsWithExtras { ExternalIds = new TmdbExternalIds { WikidataId = "Q5" } };
        var item = new PremiereItem
        {
            TmdbId = 5, Title = "Show", MediaType = PremiereMediaType.Series, ImdbId = "tt0000005", TvdbId = 81189,
            PremiereDate = new DateOnly(2026, 5, 4)
        };

        var result = await new MissingExternalIdRepairService(tmdb,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MissingExternalIdRepairService>.Instance)
            .RepairItemsAsync([item], CancellationToken.None, forceRefresh: true);

        Assert.Equal(0, result.ChangedCount);
    }
}
