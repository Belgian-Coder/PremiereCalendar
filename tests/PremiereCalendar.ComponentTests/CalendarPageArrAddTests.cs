using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class CalendarPageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CardAdd_OnlyTheClickedCardIsBusyAndThenSaysInRadarr(bool alreadyThere)
    {
        var arr = new GatedArrService();
        var component = RenderTwoMovies(arr);
        var otherRenders = component.FindComponents<PremiereCard>()[1].RenderCount;

        component.FindAll(".arr-add-button")[0].Click();

        component.WaitForAssertion(() => Assert.Equal("Adding...", ArrText(component, 0)));
        var buttons = component.FindAll(".arr-add-button");
        Assert.Equal("true", buttons[0].GetAttribute("aria-disabled"));
        Assert.False(buttons[0].HasAttribute("disabled"));
        Assert.False(buttons[1].HasAttribute("disabled"));
        Assert.False(buttons[1].HasAttribute("aria-disabled"));
        buttons[0].Click();
        Assert.Single(arr.Calls);
        Assert.Equal(otherRenders, component.FindComponents<PremiereCard>()[1].RenderCount);

        arr.Calls[0].SetResult(new ArrAddResult(true, alreadyThere, ArrIntegrationTarget.Radarr, "First", "Done."));

        component.WaitForAssertion(() => Assert.Equal("In Radarr", ArrText(component, 0)));
        var done = component.FindAll(".arr-add-button")[0];
        Assert.Equal("true", done.GetAttribute("aria-disabled"));
        Assert.False(done.HasAttribute("disabled"));
        Assert.False(done.HasAttribute("title"));
        done.Click();
        Assert.Single(arr.Calls);
        Assert.Equal("Add to Radarr", ArrText(component, 1));
        Assert.Equal(otherRenders, component.FindComponents<PremiereCard>()[1].RenderCount);
    }

    [Fact]
    public void CardAdd_AFailedAddCanBeClickedAgain()
    {
        var arr = new GatedArrService();
        var component = RenderTwoMovies(arr);
        component.FindAll(".arr-add-button")[0].Click();
        component.WaitForAssertion(() => Assert.Equal("true", component.FindAll(".arr-add-button")[0].GetAttribute("aria-disabled")));

        arr.Calls[0].SetResult(new ArrAddResult(false, false, ArrIntegrationTarget.Radarr, "First", "No."));

        component.WaitForAssertion(() => Assert.Contains("Radarr problem", component.Markup));
        Assert.Equal("Add to Radarr", ArrText(component, 0));
        Assert.False(component.FindAll(".arr-add-button")[0].HasAttribute("aria-disabled"));
        component.FindAll(".arr-add-button")[0].Click();
        component.WaitForAssertion(() => Assert.Equal(2, arr.Calls.Count));
    }

    [Fact]
    public void CardAdd_EpisodesOfOneSeriesShareTheirStateAndAFilmWithTheSameNumberDoesNot()
    {
        static string Key(PremiereMediaType type, string id) => ArrAddKey.For(new PremiereItem { MediaType = type, TmdbId = 7, CanonicalId = id, Title = "T", PremiereDate = new DateOnly(2026, 5, 11) });

        Assert.Equal(Key(PremiereMediaType.Series, "tv:7:s1e1"), Key(PremiereMediaType.Series, "tv:7:s2e1"));
        Assert.NotEqual(Key(PremiereMediaType.Series, "tv:7"), Key(PremiereMediaType.Movie, "movie:7"));
    }

    [Fact]
    public async Task ATitleThatRadarrAlreadyHasSaysSoWithoutAClick()
    {
        var arr = new GatedArrService();
        var component = RenderTwoMovies(arr);
        var button = () => component.FindAll(".arr-add-button")[0];
        Assert.Equal("Add to Radarr", button().TextContent.Trim());

        // The answer arrives after the cards are on the screen. Sonarr never answers, and that holds nothing back.
        arr.Movies.SetResult(new ArrTitles([1], [], []));

        component.WaitForAssertion(() => Assert.Equal("In Radarr", ArrText(component, 0)));
        Assert.Equal("true", button().GetAttribute("aria-disabled"));
        await button().ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Assert.Empty(arr.Calls);
        Assert.Equal("Add to Radarr", ArrText(component, 1));
    }

    private static string ArrText(IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> component, int index) =>
        component.FindAll(".arr-add-button")[index].TextContent.Trim();

    private IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> RenderTwoMovies(GatedArrService arr)
    {
        var day = new DateOnly(2026, 5, 11);
        Services.AddSingleton<IArrIntegrationService>(arr);
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings { Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-token" } },
                Radarr = new RadarrIntegrationSettings { Enabled = true }
            }
        });
        Services.AddSingleton<IPremiereService>(new ScriptedWeekService
        {
            ItemsFor = _ => [.. new[] { "First", "Second" }.Select((title, index) => new PremiereItem
            {
                CanonicalId = $"movie:{index + 1}",
                Type = PremiereItemType.MovieFirstRelease,
                MediaType = PremiereMediaType.Movie,
                TmdbId = index + 1,
                Title = title,
                PremiereDate = day,
                OriginalLanguage = "en",
                RuntimeMinutes = 100
            })]
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("/movies?week=2026-05-11&day=2026-05-11&sort=title");
        var component = Render<PremiereCalendar.Components.Pages.Calendar>();
        component.WaitForAssertion(() =>
        {
            Assert.True(component.FindAll(".arr-add-button").Count == 2, component.Markup.Substring(component.Markup.IndexOf("calendar-week", StringComparison.Ordinal) is var at && at > 0 ? at : 0));
            Assert.Empty(component.FindAll("[data-testid='loading']"));
        });
        return component;
    }

    private sealed class GatedArrService : IArrIntegrationService
    {
        public List<TaskCompletionSource<ArrAddResult>> Calls { get; } = [];
        public TaskCompletionSource<ArrTitles> Movies { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ArrTitles> GetTitlesAsync(ArrIntegrationTarget target, bool fresh) =>
            target == ArrIntegrationTarget.Radarr ? Movies.Task : new TaskCompletionSource<ArrTitles>().Task;

        public Task<ArrAddResult> AddAsync(PremiereItem item, CancellationToken cancellationToken = default)
        {
            var call = new TaskCompletionSource<ArrAddResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Calls.Add(call);
            return call.Task;
        }

        public Task<ArrConnectionOptions> GetSonarrOptionsAsync(SonarrIntegrationSettings settings, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ArrConnectionOptions> GetRadarrOptionsAsync(RadarrIntegrationSettings settings, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
