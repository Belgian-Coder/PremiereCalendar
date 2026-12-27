using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class CalendarPageTests
{
    private const string MissingNotice = "[data-testid='sources-missing']";
    private const string FilteredUrl = "/movies?week=2026-05-04&movieWatchRegion=be";

    private IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> RenderStates(IPremiereService service, string url)
    {
        Services.AddSingleton(service);
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        return Render<PremiereCalendar.Components.Pages.Calendar>();
    }

    private static IElement ButtonWithText(IElement parent, string text) =>
        parent.QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);

    [Fact]
    public void States_ANavigationWhileTheHiddenTitlesAreReadIsFollowed()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<IAppStateStore>(new WaitingStateStore(read.Task));
        var service = new FakePremiereService { Items = [] };
        var component = RenderStates(service, "/movies?week=2026-05-04");

        Services.GetRequiredService<NavigationManager>().NavigateTo("/movies?week=2026-05-11");
        read.SetResult();

        component.WaitForAssertion(() => Assert.Contains(service.Calls, call => call.Start == new DateOnly(2026, 5, 11)));
    }

    [Fact]
    public void States_AnOlderHiddenTitlesReadDoesNotUndoAHide()
    {
        var service = new FakePremiereService
        {
            Items =
            [
                new PremiereItem
                {
                    CanonicalId = "movie:1", Type = PremiereItemType.MovieFirstRelease, MediaType = PremiereMediaType.Movie,
                    TmdbId = 1, Title = "Unwanted Film", PremiereDate = new DateOnly(2026, 5, 4),
                    OriginalLanguage = "en", RuntimeMinutes = 100
                }
            ]
        };
        var component = RenderStates(service, "/movies?week=2026-05-04");
        component.WaitForAssertion(() => Assert.Single(component.FindAll("[data-canonical-id='movie:1']")));

        component.Find("button.card-hide").Click();

        component.WaitForAssertion(() => Assert.Empty(component.FindAll("[data-canonical-id='movie:1']")));
    }

    private sealed class WaitingStateStore(Task hiddenTitlesRead) : IAppStateStore
    {
        private readonly InMemoryAppStateStore _inner = new();

        public async Task<string?> GetValueAsync(string key, CancellationToken cancellationToken)
        {
            if (key == HiddenTitleService.StorageKey) await hiddenTitlesRead.WaitAsync(cancellationToken);
            return await _inner.GetValueAsync(key, cancellationToken);
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken) => _inner.SetValueAsync(key, value, cancellationToken);

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken) => _inner.DeleteValueAsync(key, cancellationToken);

        public Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken)
            => _inner.GetValuesByPrefixAsync(prefix, cancellationToken);
    }

    [Fact]
    public void States_AHiddenTitleLeavesThePageOpenOnAnotherDevice()
    {
        var service = new FakePremiereService
        {
            Items =
            [
                new PremiereItem
                {
                    CanonicalId = "movie:1", Type = PremiereItemType.MovieFirstRelease, MediaType = PremiereMediaType.Movie,
                    TmdbId = 1, Title = "Unwanted Film", PremiereDate = new DateOnly(2026, 5, 4),
                    OriginalLanguage = "en", RuntimeMinutes = 100
                }
            ]
        };
        var first = RenderStates(service, "/movies?week=2026-05-04");
        var second = Render<PremiereCalendar.Components.Pages.Calendar>();
        first.WaitForAssertion(() => Assert.Single(first.FindAll("[data-canonical-id='movie:1']")));
        second.WaitForAssertion(() => Assert.Single(second.FindAll("[data-canonical-id='movie:1']")));

        first.Find("button.card-hide").Click();

        second.WaitForAssertion(() => Assert.Empty(second.FindAll("[data-canonical-id='movie:1']")));
    }

    [Fact]
    public async Task States_AHiddenTitleStaysAwayUntilItIsShownAgain()
    {
        var service = new FakePremiereService
        {
            Items =
            [
                new PremiereItem
                {
                    CanonicalId = "movie:1", Type = PremiereItemType.MovieFirstRelease, MediaType = PremiereMediaType.Movie,
                    TmdbId = 1, Title = "Unwanted Film", PremiereDate = new DateOnly(2026, 5, 4),
                    OriginalLanguage = "en", RuntimeMinutes = 100
                }
            ]
        };
        var component = RenderStates(service, "/movies?week=2026-05-04");
        component.WaitForAssertion(() => Assert.Single(component.FindAll("[data-canonical-id='movie:1']")));

        component.Find("button.card-hide").Click();

        component.WaitForAssertion(() => Assert.Empty(component.FindAll("[data-canonical-id='movie:1']")));
        var titles = Services.GetRequiredService<HiddenTitleService>();
        Assert.Equal("Unwanted Film", Assert.Single(await titles.GetAsync(CancellationToken.None)).Name);
        // A new visit of the page reads the saved list, so the title stays away.
        var again = Render<PremiereCalendar.Components.Pages.Calendar>();
        again.WaitForAssertion(() => Assert.Empty(again.FindAll("[data-canonical-id='movie:1']")));

        again.Find("button[data-command-palette-toggle]").Click();
        again.WaitForAssertion(() => again.Find("button[aria-label='Show Unwanted Film again']"));
        again.Find("button[aria-label='Show Unwanted Film again']").Click();

        again.WaitForAssertion(() => Assert.Single(again.FindAll("[data-canonical-id='movie:1']")));
        Assert.Empty(await titles.GetAsync(CancellationToken.None));
    }

    [Fact]
    public void States_FilteredEmptyDayOffersTheFilters()
    {
        var component = RenderStates(new FakePremiereService { Items = [] }, FilteredUrl);

        component.WaitForAssertion(() =>
            Assert.Contains("No premieres with these filters.", component.Find("[data-testid='calendar-day'] .empty-day").TextContent));
        ButtonWithText(component.Find("[data-testid='calendar-day']"), "Open filters").Click();
        component.WaitForAssertion(() => Assert.NotEmpty(component.FindAll("[role='dialog']")));
    }

    [Fact]
    public void States_FilterHintWaitsForSourcesThatStillAnswer()
    {
        Services.Configure<CalendarLoadOptions>(options => options.ForegroundLoadBudgetSeconds = 1);
        var component = RenderStates(new FakePremiereService
        {
            Items = [],
            ReportPartialProgress = true,
            DelayAfterPartialProgress = TimeSpan.FromSeconds(3)
        }, FilteredUrl);

        component.WaitForAssertion(() =>
        {
            Assert.NotEmpty(component.FindAll(MissingNotice));
            Assert.DoesNotContain("with these filters", component.Markup);
        }, TimeSpan.FromSeconds(3));
        component.WaitForAssertion(() =>
        {
            Assert.Empty(component.FindAll(MissingNotice));
            Assert.Contains("No premieres with these filters.", component.Markup);
        }, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void States_FailedWeekExplainsAndOffersRetryAndFilters()
    {
        var service = new FakePremiereService { FailuresLeft = 1 };
        var component = RenderStates(service, "/movies?week=2026-05-04");

        component.WaitForAssertion(() =>
        {
            var error = component.Find("[data-testid='error'][role='alert']");
            Assert.Contains("This week could not be loaded.", error.TextContent);
            Assert.Equal("Provider is unreachable", error.QuerySelector("small")!.TextContent);
        });
        ButtonWithText(component.Find("[data-testid='error']"), "Open filters").Click();
        component.WaitForAssertion(() => Assert.NotEmpty(component.FindAll("[role='dialog']")));
        ButtonWithText(component.Find("[data-testid='error']"), "Try again").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(2, service.Calls.Count);
            Assert.Empty(component.FindAll("[data-testid='error']"));
            Assert.NotEmpty(component.FindAll("[data-testid='premiere-card']"));
        });
    }

    [Theory]
    [InlineData("Try again")]
    [InlineData("Next week")]
    public void States_StoppedLoadShowsNoticeUntilANewLoadStarts(string action)
    {
        Services.Configure<CalendarLoadOptions>(options => options.ForegroundLoadBudgetSeconds = 1);
        var service = new FakePremiereService
        {
            ReportPartialProgress = true,
            DelayAfterPartialProgress = TimeSpan.FromSeconds(5),
            SuppressFinalProgress = true
        };
        var component = RenderStates(service, "/movies?week=2026-05-04");

        component.WaitForAssertion(() => Assert.Contains(
            "Not every source answered in time, so titles can be missing.",
            component.Find(MissingNotice).TextContent), TimeSpan.FromSeconds(3));
        if (action == "Try again") ButtonWithText(component.Find(MissingNotice), action).Click();
        else component.Find($"button[title='{action}']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(2, service.Calls.Count);
            Assert.Empty(component.FindAll(MissingNotice));
        });
    }

    [Fact]
    public async Task States_BackgroundStopShowsNotice()
    {
        ConfigureBackgroundCompletionBudget();
        Services.Configure<CalendarLoadOptions>(options => options.BackgroundCompletionBudgetSeconds = 1);
        var service = new GatedBackgroundPremiereService { WaitForCancellationAfterNonFinalUpdate = true };
        var component = RenderStates(service, "/movies?week=2026-05-04");
        WaitForForegroundRelease(component);
        Assert.Empty(component.FindAll(MissingNotice));
        Assert.Contains("Sources pending", component.Markup);

        service.Release.TrySetResult();
        await service.FirstStreamFinished.Task.WaitAsync(TimeSpan.FromSeconds(3), Xunit.TestContext.Current.CancellationToken);

        component.WaitForAssertion(() => Assert.NotEmpty(component.FindAll(MissingNotice)));
    }

    [Fact]
    public async Task States_UpdateButtonSaysThatItIsUpdating()
    {
        var service = new GatedBackgroundPremiereService();
        ConfigureBackgroundCompletionBudget();
        Services.Configure<CalendarLoadOptions>(options => options.StaleCacheForegroundBudgetSeconds = 3);
        var component = RenderStates(service, "/movies?week=2026-05-04");
        IElement UpdateButton() => component.Find("button[title='Update visible week']");

        component.WaitForAssertion(() => Assert.Equal("Updating...", UpdateButton().TextContent.Trim()));
        Assert.Null(UpdateButton().GetAttribute("aria-label"));

        service.Release.TrySetResult();
        await service.FirstStreamFinished.Task.WaitAsync(TimeSpan.FromSeconds(3), Xunit.TestContext.Current.CancellationToken);
        component.WaitForAssertion(() => Assert.Equal("Update week", UpdateButton().TextContent.Trim()));
    }

    private IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> RenderPresetPalette()
    {
        var component = RenderStates(new FakePremiereService(), "/movies?week=2026-05-04");
        component.Find("button[data-command-palette-toggle]").Click();
        return component;
    }

    [Fact]
    public async Task States_PresetWithoutNameIsNotSaved()
    {
        var component = RenderPresetPalette();

        component.Find("button[title='Save current filters as preset']").Click();

        component.WaitForAssertion(() =>
            Assert.Contains("Type a name for the preset first.", component.Find(".toast-host").TextContent));
        Assert.Null(await _appStateStore.GetValueAsync("Calendar.FilterPresets", CancellationToken.None));
    }

    [Fact]
    public void States_PresetSaveReplaceAndApplyAreConfirmed()
    {
        var component = RenderPresetPalette();
        string Toasts() => component.Find(".toast-polite").TextContent;

        component.Find("input[aria-label='Preset name']").Input("Belgian movies");
        component.Find("button[title='Save current filters as preset']").Click();
        component.WaitForAssertion(() => Assert.Contains("Preset saved", Toasts()));
        Assert.Equal("", component.Find("input[aria-label='Preset name']").GetAttribute("value") ?? "");
        component.Find("input[aria-label='Preset name']").Input("belgian movies");
        Assert.Equal("Replace preset", component.Find("button[title='Save current filters as preset']").TextContent.Trim());
        component.Find("button[title='Save current filters as preset']").Click();
        component.WaitForAssertion(() => Assert.Contains("Preset replaced", Toasts()));
        component.Find(".preset-apply").Click();
        component.WaitForAssertion(() =>
        {
            var applied = Assert.Single(component.FindAll(".toast-message"), toast => toast.TextContent.Contains("Preset applied"));
            Assert.Contains("belgian movies", applied.TextContent);
        });
    }

    [Fact]
    public void States_ADeletedPresetCanBeBroughtBack()
    {
        var component = RenderPresetPalette();
        component.Find("input[aria-label='Preset name']").Input("Belgian movies");
        component.Find("button[title='Save current filters as preset']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll(".preset-apply")));

        component.Find("button[aria-label='Delete preset Belgian movies']").Click();
        component.WaitForAssertion(() =>
        {
            Assert.Empty(component.FindAll(".preset-apply"));
            Assert.Contains("Deleted \"Belgian movies\"", component.Find(".preset-deleted").TextContent);
        });

        component.Find("button[title='Bring the deleted preset back']").Click();
        component.WaitForAssertion(() =>
        {
            Assert.Equal("Belgian movies", component.Find(".preset-apply").TextContent.Trim());
            Assert.Empty(component.FindAll("button[title='Bring the deleted preset back']"));
        });
    }

    [Fact]
    public void States_SavingAnotherPresetKeepsTheUndo()
    {
        var component = RenderPresetPalette();
        void Save(string name)
        {
            component.Find("input[aria-label='Preset name']").Input(name);
            component.Find("button[title='Save current filters as preset']").Click();
        }

        Save("First");
        component.WaitForAssertion(() => Assert.Single(component.FindAll(".preset-apply")));
        component.Find("button[aria-label='Delete preset First']").Click();
        component.WaitForAssertion(() => Assert.Empty(component.FindAll(".preset-apply")));
        Save("Second");

        component.WaitForAssertion(() => Assert.Single(component.FindAll(".preset-apply")));
        Assert.Single(component.FindAll("button[title='Bring the deleted preset back']"));
    }

    [Fact]
    public async Task States_UndoBringsBackWhatWasReallyDeleted()
    {
        var component = RenderPresetPalette();
        component.Find("input[aria-label='Preset name']").Input("Weekend");
        component.Find("button[title='Save current filters as preset']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll(".preset-apply")));
        // Another device replaces it; this page still shows the older one.
        var presets = Services.GetRequiredService<CalendarPresetService>();
        await presets.SaveAsync("Weekend", CalendarPageMode.Movies, new CalendarFilters { MinScore = 8 }, CancellationToken.None);

        component.Find("button[aria-label='Delete preset Weekend']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll("button[title='Bring the deleted preset back']")));
        component.Find("button[title='Bring the deleted preset back']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll(".preset-apply")));

        Assert.Equal(8, Assert.Single(await presets.GetPresetsAsync(CalendarPageMode.Movies, CancellationToken.None)).Filters.MinScore);
    }

    [Fact]
    public async Task States_MoreShowsPresetsThatAnotherDeviceSaved()
    {
        var component = RenderStates(new FakePremiereService(), "/movies?week=2026-05-04");
        await Services.GetRequiredService<CalendarPresetService>()
            .SaveAsync("From the phone", CalendarPageMode.Movies, new CalendarFilters { MinScore = 6 }, CancellationToken.None);

        component.Find("button[data-command-palette-toggle]").Click();
        component.WaitForAssertion(() => Assert.Equal("From the phone", component.Find(".preset-apply").TextContent.Trim()));
        component.Find("input[aria-label='Preset name']").Input("from the phone");

        Assert.Equal("Replace preset", component.Find("button[title='Save current filters as preset']").TextContent.Trim());
    }

    [Fact]
    public void States_AClickBesideMoreClosesItAlsoWhenItIsClosedAlready()
    {
        var component = RenderPresetPalette();

        component.Find("[data-command-palette-close]").Click();
        component.WaitForAssertion(() => Assert.Empty(component.FindAll("[data-testid='command-palette']")));
        component.Find("[data-command-palette-close]").Click();

        Assert.Empty(component.FindAll("[data-testid='command-palette']"));
    }

    [Fact]
    public void States_SortingByScorePutsTheBestFirst()
    {
        var component = RenderStates(new FakePremiereService(), "/movies?week=2026-05-04");
        component.Find("button[title='Open filters']").Click();
        string Direction() => component.Find("select[aria-label='Sort direction']").GetAttribute("value")!;

        component.Find("select[aria-label='Sort results by']").Change("Score");
        component.WaitForAssertion(() => Assert.Equal("Descending", Direction()));
        Assert.Equal(["Lowest first", "Highest first"], component.FindAll("select[aria-label='Sort direction'] option").Select(option => option.TextContent));

        component.Find("select[aria-label='Sort results by']").Change("Title");
        component.WaitForAssertion(() => Assert.Equal("Ascending", Direction()));
    }

    [Fact]
    public void States_EnterInThePresetNameSaves()
    {
        var component = RenderPresetPalette();

        component.Find("input[aria-label='Preset name']").Input("Belgian movies");
        component.Find("input[aria-label='Preset name']").KeyDown("Enter");

        component.WaitForAssertion(() =>
            Assert.Contains("Belgian movies", component.Find(".preset-list").TextContent));
    }
}
