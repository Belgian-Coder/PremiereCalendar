using Bunit;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed class PremiereCardTests : BunitContext
{
    [Fact]
    public void CalendarDayHandsEachCardItsOwnSimklStatus()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var listed = new PremiereItem { CanonicalId = "movie:5", Title = "Listed", MediaType = PremiereMediaType.Movie, TmdbId = 5, PremiereDate = new(2026, 5, 1) };
        var other = new PremiereItem { CanonicalId = "movie:6", Title = "Other", MediaType = PremiereMediaType.Movie, TmdbId = 6, PremiereDate = new(2026, 5, 1) };
        var unverified = new PremiereItem { CanonicalId = "movie:7", Title = "Unverified", MediaType = PremiereMediaType.Movie, TmdbId = 7, PremiereDate = new(2026, 5, 1), VerificationState = PremiereVerificationState.Unverified };
        var marks = new SimklMarks([
            new SimklEntry("movies", 1, 5, null, true, "plantowatch"),
            new SimklEntry("movies", 2, 7, null, true, "watching")]);

        var component = Render<CalendarDay>(parameters => parameters
            .Add(x => x.Day, new DateOnly(2026, 5, 1))
            .Add(x => x.Items, [listed, other, unverified])
            .Add(x => x.SimklMarks, marks));

        Assert.Equal(
            ["SIMKL: Plan to watch", "SIMKL: Watching"],
            component.FindAll(".simkl-badge").Select(badge => badge.TextContent));
    }

    [Fact]
    public void TheSimklStatusAppearsWhenItArrivesAfterTheFirstRender()
    {
        var item = new PremiereItem { Title = "Listed", MediaType = PremiereMediaType.Movie, TmdbId = 5, PremiereDate = new(2026, 5, 1) };
        var component = Render<PremiereCard>(parameters => parameters.Add(x => x.Item, item));
        Assert.DoesNotContain("SIMKL:", component.Markup);

        component.Render(parameters => parameters.Add(x => x.Item, item).Add(x => x.SimklStatus, "Plan to watch"));

        Assert.Equal("SIMKL: Plan to watch", component.Find(".simkl-badge").TextContent);
    }

    [Fact]
    public void PremiereCard_ShowsMetadataScoresAndLinks()
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:200",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 200,
            Title = "Independent Feature",
            PremiereDate = new DateOnly(2026, 5, 6),
            Overview = "A compact test overview.",
            PosterUrl = "https://image.tmdb.org/t/p/w342/poster.jpg",
            ImageSource = "TMDb poster",
            TrailerUrl = "https://www.youtube.com/watch?v=feature",
            TmdbUrl = "https://www.themoviedb.org/movie/200",
            ImdbUrl = "https://www.imdb.com/title/tt0000200/",
            OriginalLanguage = "en",
            OriginCountries = ["AU"],
            SourceNames = ["Netflix", "Apple TV"],
            RuntimeMinutes = 102,
            TmdbScore = 6.9,
            TmdbVoteCount = 18,
            ImdbScore = 7.4,
            ImdbVoteCount = 1234,
            RottenTomatoesScore = 83,
            RottenTomatoesAudienceScore = 91,
            MetacriticScore = 72
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.RottenTomatoes));

        Assert.Contains("Independent Feature", component.Markup);
        Assert.Contains("Movie release", component.Markup);
        Assert.Contains("movie:200", component.Markup);
        Assert.Contains("Original language", component.Markup);
        Assert.Contains("English (EN)", component.Markup);
        Assert.Contains("AU", component.Markup);
        Assert.Contains("Source", component.Markup);
        Assert.Contains("Netflix", component.Markup);
        Assert.Contains("Apple TV", component.Markup);
        Assert.Contains("102 min", component.Markup);
        var visibleScores = component.FindAll(".primary-score > span");
        Assert.Collection(
            visibleScores,
            score => Assert.Contains("IMDb 7.4 / 10", score.TextContent),
            score => Assert.Contains("TMDb 6.9 / 10 (18)", score.TextContent),
            score => Assert.Contains("RT audience 91%", score.TextContent),
            score => Assert.Contains("RT critics 83%", score.TextContent));
        Assert.Contains("A compact test overview.", component.Markup);
        Assert.NotEmpty(component.FindAll(".primary-actions a[href='https://www.youtube.com/watch?v=feature']"));
        Assert.NotEmpty(component.FindAll(".primary-actions a[href='https://www.youtube.com/results?search_query=Independent%20Feature%20trailer']"));
        component.Find(".card-details summary").Click();
        Assert.Contains("Meta 72/100", component.Markup);
        var provenance = component.Find(".source-details");
        Assert.Equal("false", provenance.GetAttribute("data-provenance-loaded"));
        Assert.DoesNotContain("Trailer via TMDb Videos", component.Markup);
        Assert.DoesNotContain("TMDb poster", component.Markup);

        provenance.QuerySelector("summary")!.Click();

        Assert.Equal("true", component.Find(".source-details").GetAttribute("data-provenance-loaded"));
        Assert.Contains("Trailer via TMDb Videos", component.Markup);
        Assert.Contains("TMDb poster", component.Markup);
        var image = component.Find("img");
        Assert.Equal(
            "/cached-image?url=https%3A%2F%2Fimage.tmdb.org%2Ft%2Fp%2Fw342%2Fposter.jpg&w=185",
            image.GetAttribute("data-lazy-src"));
        Assert.StartsWith("data:image/gif;base64,", image.GetAttribute("src"));
        Assert.NotEmpty(component.FindAll("a[href='https://www.youtube.com/watch?v=feature']"));
        Assert.NotEmpty(component.FindAll("a[href='https://www.youtube.com/results?search_query=Independent%20Feature%20trailer']"));
        Assert.NotEmpty(component.FindAll(".item-facts .language-value"));
        Assert.NotEmpty(component.FindAll(".selected-score"));
    }

    [Fact]
    public void PremiereCard_ShowsNotAvailableWhenLanguageIsMissing()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Quiet Launch",
            PremiereDate = new DateOnly(2026, 5, 4),
            OriginalLanguage = ""
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item));

        Assert.Contains("Original language", component.Markup);
        Assert.Contains("n/a", component.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PremiereCard_LeavesUnknownFactsOut(bool detailsPending)
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:101",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 101,
            Title = "Bare Launch",
            PremiereDate = new DateOnly(2026, 5, 4)
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.DetailsPending, detailsPending));

        Assert.DoesNotContain("runtime n/a", component.Markup);
        Assert.DoesNotContain("country n/a", component.Markup);
        Assert.DoesNotContain("No source listed", component.Markup);
        Assert.Equal(detailsPending, component.Markup.Contains("Sources pending"));
    }

    [Fact]
    public void PremiereCard_BuildsVersionedCachedImageUrl()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Fresh Poster",
            PremiereDate = new DateOnly(2026, 5, 4),
            PosterUrl = "https://image.tmdb.org/t/p/w342/fresh.jpg"
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ImageCacheVersion, "123"));

        var imageUrl = component.Find("img").GetAttribute("data-lazy-src");
        Assert.Equal(
            "/cached-image?url=https%3A%2F%2Fimage.tmdb.org%2Ft%2Fp%2Fw342%2Ffresh.jpg&w=185&v=123",
            imageUrl);
    }

    [Fact]
    public void PremiereCard_SkipsRenderWhenRenderedFingerprintIsUnchanged()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Stable Poster",
            PremiereDate = new DateOnly(2026, 5, 4),
            PosterUrl = "https://image.tmdb.org/t/p/w342/stable.jpg",
            Overview = "Stable description."
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.Tmdb));

        var renderCount = component.RenderCount;
        component.Render(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.Tmdb));

        Assert.Equal(renderCount, component.RenderCount);
    }

    [Fact]
    public void PremiereCard_DoesNotRenderMissingOrZeroScores()
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:zero-scores",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 202,
            Title = "No Score Placeholders",
            PremiereDate = new DateOnly(2026, 5, 6),
            TmdbScore = 0,
            ImdbScore = null,
            RottenTomatoesAudienceScore = 0,
            RottenTomatoesScore = null,
            MetacriticScore = 0,
            TvmazeRating = 0
        };

        var component = Render<PremiereCard>(parameters => parameters.Add(x => x.Item, item));

        // The row stays (one reserved line) but carries no score chips.
        Assert.Equal("No ratings", component.Find("[data-testid='scores-placeholder']").TextContent.Trim());
        Assert.Empty(component.FindAll(".primary-score:not(.scores-placeholder)"));
        component.Find(".card-details summary").Click();
        Assert.Empty(component.FindAll(".secondary-scores"));
        Assert.Empty(component.FindAll(".scores span:not(.scores-placeholder-text)"));
    }

    [Fact]
    public void PremiereCard_RendersProvenanceOnlyAfterItIsOpened()
    {
        var item = new PremiereItem
        {
            CanonicalId = "movie:201",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 201,
            Title = "Deferred Provenance",
            PremiereDate = new DateOnly(2026, 5, 6),
            DateSemantics = new PremiereDateSemantics(
                new DateOnly(2026, 5, 6),
                PremiereDateSourceKind.TmdbMovieReleaseDate,
                PremiereDataConfidence.High,
                "Verified release date"),
            MergeContributions =
            [
                new PremiereMergeContribution
                {
                    Source = "TMDb",
                    MatchMethod = "TMDb ID",
                    Reason = "Canonical match"
                }
            ]
        };

        var component = Render<PremiereCard>(parameters => parameters.Add(x => x.Item, item));

        Assert.Empty(component.FindAll(".provenance-section"));
        Assert.Empty(component.FindAll(".source-details"));

        component.Find(".card-details summary").Click();

        Assert.Equal("false", component.Find(".source-details").GetAttribute("data-provenance-loaded"));

        component.Find(".source-details summary").Click();

        Assert.NotEmpty(component.FindAll(".provenance-section"));
        Assert.Contains("Verified release date", component.Markup);
        Assert.Equal("true", component.Find(".source-details").GetAttribute("data-provenance-loaded"));
    }

    [Fact]
    public void PremiereCard_RerendersWhenRenderedFingerprintChanges()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Score Source",
            PremiereDate = new DateOnly(2026, 5, 4),
            TmdbScore = 7.2,
            ImdbScore = 8.1
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.Tmdb));

        var renderCount = component.RenderCount;
        component.Render(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.Imdb));

        Assert.True(component.RenderCount > renderCount);
        Assert.NotEmpty(component.FindAll(".selected-score"));
    }

    [Fact]
    public void PremiereCard_OmitsTrailerLinkWhenTrailerUrlIsMissing()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Quiet Launch",
            PremiereDate = new DateOnly(2026, 5, 4)
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.ScoreSource, ScoreSource.Tmdb));

        Assert.DoesNotContain("No trailer", component.Markup);
        Assert.Empty(component.FindAll("a[href*='watch?v=']"));
        Assert.NotEmpty(component.FindAll(".primary-actions a[href='https://www.youtube.com/results?search_query=Quiet%20Launch%20trailer']"));

        component.Find(".card-details summary").Click();

        Assert.Single(component.FindAll("a[href='https://www.youtube.com/results?search_query=Quiet%20Launch%20trailer']"));
    }

    [Fact]
    public void PremiereCard_ShowsRadarrButtonOnlyWhenMovieIntegrationIsEnabled()
    {
        PremiereItem? clickedItem = null;
        var item = new PremiereItem
        {
            CanonicalId = "movie:200",
            Type = PremiereItemType.MovieFirstRelease,
            MediaType = PremiereMediaType.Movie,
            TmdbId = 200,
            Title = "Radarr Candidate",
            PremiereDate = new DateOnly(2026, 5, 6)
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.IntegrationSettings, new IntegrationSettings
            {
                Radarr = new RadarrIntegrationSettings { Enabled = true }
            })
            .Add(x => x.OnAddToArr, selected => clickedItem = selected));

        var button = component.Find(".arr-add-button.radarr");
        Assert.Equal("Add to Radarr", button.TextContent.Trim());

        button.Click();

        Assert.Equal(item, clickedItem);
    }

    [Fact]
    public void PremiereCard_LinksOnlyWebPagesThatASourceNames()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100", Type = PremiereItemType.SeriesPremiere, MediaType = PremiereMediaType.Series,
            TmdbId = 100, Title = "Odd Links", PremiereDate = new DateOnly(2026, 5, 4),
            TvmazeUrl = "javascript:alert(1)", OfficialSiteUrl = "data:text/html,x"
        };
        var component = Render<PremiereCard>(parameters => parameters.Add(x => x.Item, item));
        component.Find(".card-details summary").Click();

        Assert.DoesNotContain("javascript:", component.Markup);
        Assert.DoesNotContain("data:text", component.Markup);

        component.Render(parameters => parameters.Add(x => x.Item, item with { OfficialSiteUrl = "https://example.org/show" }));
        Assert.Contains("href=\"https://example.org/show\"", component.Markup);
    }

    [Fact]
    public void PremiereCard_OffersSonarrOnlyForASeriesThatTheTvdbKnows()
    {
        var clicks = 0;
        var item = new PremiereItem
        {
            CanonicalId = "tv:100", Type = PremiereItemType.SeriesPremiere, MediaType = PremiereMediaType.Series,
            TmdbId = 100, Title = "New Series", PremiereDate = new DateOnly(2026, 5, 4)
        };
        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.IntegrationSettings, new IntegrationSettings { Sonarr = new SonarrIntegrationSettings { Enabled = true } })
            .Add(x => x.OnAddToArr, _ => { clicks++; }));

        var button = component.Find(".arr-add-button.sonarr");
        Assert.Equal("Sonarr can't add this yet", button.TextContent.Trim());
        Assert.Equal("true", button.GetAttribute("aria-disabled"));
        button.Click();
        Assert.Equal(0, clicks);

        // While the details still load, the number may be on its way.
        component.Render(parameters => parameters.Add(x => x.DetailsPending, true));
        Assert.Equal("Add to Sonarr", component.Find(".arr-add-button.sonarr").TextContent.Trim());
        Assert.Equal("true", component.Find(".arr-add-button.sonarr").GetAttribute("aria-disabled"));
        component.Render(parameters => parameters.Add(x => x.DetailsPending, false));

        // The number can arrive later, with the details.
        component.Render(parameters => parameters.Add(x => x.Item, item with { TvdbId = 54321 }));
        Assert.Equal("Add to Sonarr", component.Find(".arr-add-button.sonarr").TextContent.Trim());
        component.Find(".arr-add-button.sonarr").Click();
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void PremiereCard_HidesArrButtonWhenIntegrationIsDisabled()
    {
        var item = new PremiereItem
        {
            CanonicalId = "tv:100",
            Type = PremiereItemType.SeriesPremiere,
            MediaType = PremiereMediaType.Series,
            TmdbId = 100,
            Title = "Hidden Action",
            PremiereDate = new DateOnly(2026, 5, 4)
        };

        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, item)
            .Add(x => x.IntegrationSettings, new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings { Enabled = false }
            })
            .Add(x => x.OnAddToArr, _ => { }));

        Assert.Empty(component.FindAll(".arr-add-button"));
    }

    [Fact]
    public void MetaChip_IsShownInThePrimaryRowWhenMetacriticIsTheScoreSource()
    {
        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, ScoredMovie() with { TmdbScore = null, ImdbScore = null, RottenTomatoesScore = null, RottenTomatoesAudienceScore = null, TvmazeRating = null })
            .Add(x => x.ScoreSource, ScoreSource.Metacritic));

        Assert.Empty(component.FindAll("[data-testid='scores-placeholder']"));
        Assert.Equal("Meta 64/100", component.Find(".primary-score .selected-score").TextContent.Trim());
        Assert.Contains("Meta 64/100", component.Find(".primary-score").GetAttribute("title"));
    }

    [Fact]
    public void AllText_OpenedDetailsNameEveryScoreAndSource()
    {
        var sources = Enumerable.Range(1, 8).Select(index => $"Channel {index}").ToArray();
        var component = Render<PremiereCard>(parameters => parameters
            .Add(x => x.Item, ScoredMovie() with { SourceNames = [.. sources] }));
        Assert.DoesNotContain("Channel 8", component.Find(".provider-sources").TextContent);

        component.Find(".card-details summary").Click();

        var details = component.Find(".card-details-content");
        Assert.All(sources, source => Assert.Contains(source, details.TextContent));
        Assert.Equal(
            [$"IMDb 7.1 / 10 ({1200.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)})", "TMDb 6.9 / 10 (300)", "RT audience 81%", "RT critics 74%", "Meta 64/100", "TVmaze 8.0 / 10"],
            details.QuerySelectorAll(".scores span").Select(span => span.TextContent.Trim()));
    }

    private static PremiereItem ScoredMovie() => new()
    {
        CanonicalId = "movie:scored",
        Type = PremiereItemType.MovieFirstRelease,
        MediaType = PremiereMediaType.Movie,
        TmdbId = 1,
        Title = "Scored",
        PremiereDate = new DateOnly(2026, 5, 6),
        ImdbScore = 7.1,
        ImdbVoteCount = 1200,
        TmdbScore = 6.9,
        TmdbVoteCount = 300,
        RottenTomatoesAudienceScore = 81,
        RottenTomatoesScore = 74,
        MetacriticScore = 64,
        TvmazeRating = 8
    };
}
