using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed class PremiereDiagnosticsComponentTests : BunitContext
{
    [Fact]
    public void PremiereCard_ShowsMergeInspectorAndMissingDataOnlyInsideProvenance()
    {
        Services.AddLogging();
        var item = new PremiereItem
        {
            CanonicalId = "tv:42",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 42,
            Title = "Diagnostics Show",
            PremiereDate = new DateOnly(2026, 5, 25),
            DateSemantics = new PremiereDateSemantics(
                new DateOnly(2026, 5, 25),
                PremiereDateSourceKind.TmdbSeasonOneEpisodeOne,
                PremiereDataConfidence.High,
                "Season 1 episode 1 air date from TMDb."),
            MergeContributions =
            [
                new PremiereMergeContribution
                {
                    Source = "TMDb",
                    Status = "accepted",
                    MatchMethod = "TMDb ID",
                    Reason = "Canonical calendar row.",
                    TmdbId = 42
                },
                new PremiereMergeContribution
                {
                    Source = "Trakt",
                    Status = "accepted",
                    MatchMethod = "IMDb ID",
                    Reason = "Merged into the TMDb row.",
                    ImdbId = "tt0042"
                }
            ],
            MissingDataIssues =
            [
                new PremiereMissingDataIssue
                {
                    Kind = "score.imdb",
                    Severity = "info",
                    Message = "IMDb score is missing because no IMDb rating was available."
                }
            ]
        };

        var component = Render<PremiereCard>(parameters => parameters.Add(x => x.Item, item));

        Assert.Empty(component.FindAll("details.source-details"));
        component.Find("details.card-details > summary").Click();

        var details = component.Find("details.source-details");
        Assert.Equal("Provenance", details.TextContent.Trim());
        Assert.DoesNotContain("Data confidence", details.TextContent);

        details.QuerySelector("summary")!.Click();
        details = component.Find("details.source-details");

        Assert.Contains("Data confidence", details.TextContent);
        Assert.Contains("Season 1 episode 1", details.TextContent);
        Assert.Contains("Merge inspector", details.TextContent);
        Assert.Contains("Trakt", details.TextContent);
        Assert.Contains("Missing data", details.TextContent);
        Assert.DoesNotContain("Merge inspector", component.Find(".card-title-row").TextContent);
    }

    [Fact]
    public void CalendarFilterDialog_ShowsMobileFilterReview()
    {
        var filters = new CalendarFilters
        {
            SeriesFilters =
            {
                OriginalLanguages = ["en", "nl"],
                SeriesDateMode = SeriesDateMode.NewSeriesOnly
            }
        };

        var component = Render<CalendarFilterDialog>(parameters => parameters
            .Add(x => x.PageMode, CalendarPageMode.Series)
            .Add(x => x.Filters, filters)
            .Add(x => x.Items, []));

        var review = component.Find("[data-testid='mobile-filter-review']");
        Assert.Contains("Active filters", review.TextContent);
        Assert.Contains("1 filter", review.TextContent);
        Assert.DoesNotContain("New only", review.TextContent);
        Assert.Contains("Series language EN, NL", review.TextContent);
    }

    [Fact]
    public void CalendarDay_UpdatesRenderedProvenanceWhenOnlyMissingTvdbWarningChanges()
    {
        Services.AddLogging();
        var day = new DateOnly(2026, 5, 25);
        var timestamp = new DateTimeOffset(2026, 5, 25, 10, 0, 0, TimeSpan.Zero);
        var initial = PremiereDiagnosticsFactory.ApplyMissingDataIssues(new PremiereItem
        {
            CanonicalId = "tv:99",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 99,
            TvdbId = null,
            Title = "Repairable Show",
            PremiereDate = day,
            LastUpdatedUtc = timestamp,
            DateSemantics = new PremiereDateSemantics(
                day,
                PremiereDateSourceKind.TmdbFirstAirDate,
                PremiereDataConfidence.Medium,
                "Initial TMDb first air date."),
            MergeContributions =
            [
                new PremiereMergeContribution
                {
                    Source = "TMDb",
                    MatchMethod = "TMDb ID",
                    Reason = "Canonical calendar row.",
                    TmdbId = 99
                }
            ]
        });

        var component = Render<CalendarDay>(parameters => parameters
            .Add(x => x.Day, day)
            .Add(x => x.Items, [initial]));

        component.Find("details.card-details > summary").Click();
        component.Find("details.source-details > summary").Click();

        var provenance = component.Find("details.source-details");
        Assert.Contains("TVDB ID is missing", provenance.TextContent);
        Assert.Contains("Initial TMDb first air date.", provenance.TextContent);

        var repaired = PremiereDiagnosticsFactory.ApplyMissingDataIssues(initial with
        {
            TvdbId = 54321,
            LastUpdatedUtc = timestamp,
            DateSemantics = new PremiereDateSemantics(
                day,
                PremiereDateSourceKind.TmdbSeasonOneEpisodeOne,
                PremiereDataConfidence.High,
                "Verified season 1 episode 1 date."),
            MergeContributions =
            [
                new PremiereMergeContribution
                {
                    Source = "TheTVDB",
                    MatchMethod = "TVDB ID",
                    Reason = "Repaired TVDB link.",
                    TvdbId = 54321
                }
            ]
        });

        component.Render(parameters => parameters
            .Add(x => x.Day, day)
            .Add(x => x.Items, [repaired]));

        provenance = component.Find("details.source-details");
        Assert.DoesNotContain("TVDB ID is missing", provenance.TextContent);
        Assert.Contains("Verified season 1 episode 1 date.", provenance.TextContent);
        Assert.Contains("TheTVDB", provenance.TextContent);
        Assert.Contains("TVDB ID", provenance.TextContent);
    }
}
