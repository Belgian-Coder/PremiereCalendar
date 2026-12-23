using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class CalendarPageTests
{
    [Fact]
    public void ViewSync_AMenuLinkOpensTheViewOfTheGroupInsteadOfReplacingIt()
    {
        var (component, navigation) = RenderSynced("/?week=2026-05-04&day=2026-05-05");
        _viewSyncService.SetGroupState(StateOf("series", "/series?week=2026-05-11&day=2026-05-12&seriesLang=nl", 10));

        component.InvokeAsync(() => navigation.NavigateTo("/series"));

        component.WaitForAssertion(() => Assert.EndsWith("/series?week=2026-05-11&day=2026-05-12&seriesLang=nl", navigation.Uri, StringComparison.Ordinal));
        Assert.Empty(_viewSyncService.PublishedUrls);
    }

    [Fact]
    public void ViewSync_TheMenuLinkOfTheOpenPageKeepsTheViewOfTheGroup()
    {
        JSInterop.Setup<string?>("premiereFilterStorage.get", "premiere-calendar:filters:v2:series").SetResult("seriesLang=fr");
        const string view = "/series?week=2026-05-11&day=2026-05-12&seriesLang=nl";
        var (component, navigation) = RenderSynced(view);
        _viewSyncService.SetGroupState(StateOf("series", view, 10));

        component.InvokeAsync(() => navigation.NavigateTo("/series"));

        component.WaitForAssertion(() => Assert.EndsWith(view, navigation.Uri, StringComparison.Ordinal));
        Assert.Empty(_viewSyncService.PublishedUrls);
    }

    [Fact]
    public void ViewSync_AMenuLinkDuringTheFirstLoadDoesNotReplaceTheViewOfThatPage()
    {
        JSInterop.Setup<string?>("premiereFilterStorage.get", "premiere-calendar:filters:v2:movies").SetResult("movieLang=fr");
        const string movies = "/movies?week=2026-05-11&day=2026-05-12&movieLang=nl";
        _viewSyncService.SetGroupState(StateOf("movies", movies, 10));
        var firstRead = _viewSyncService.LatestStateGate = new TaskCompletionSource();
        Services.AddSingleton<IPremiereService>(new FakePremiereService());
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/series");
        var component = Render<PremiereCalendar.Components.Pages.Calendar>();
        component.WaitForAssertion(() => Assert.Null(_viewSyncService.LatestStateGate));

        // Both happen in one turn of the page, so its own answer to the click comes after the first read.
        component.InvokeAsync(() =>
        {
            navigation.NavigateTo("/movies");
            firstRead.SetResult();
        });

        component.WaitForAssertion(() => Assert.EndsWith(movies, navigation.Uri, StringComparison.Ordinal));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.EndsWith(movies, navigation.Uri, StringComparison.Ordinal);
        Assert.Empty(_viewSyncService.PublishedUrls);
    }

    [Theory]
    [InlineData(null, "/series")]
    [InlineData("seriesLang=fr", "/series?seriesLang=fr")]
    public void ViewSync_AMenuLinkOpensThePageButReplacesNothingWhenTheGroupCannotBeRead(string? saved, string opened)
    {
        JSInterop.Setup<string?>("premiereFilterStorage.get", "premiere-calendar:filters:v2:series").SetResult(saved);
        var (component, navigation) = RenderSynced("/?week=2026-05-04&day=2026-05-05");
        _viewSyncService.GetLatestStateException = new TimeoutException("Database away.");

        component.InvokeAsync(() => navigation.NavigateTo("/series"));

        component.WaitForAssertion(() => Assert.Equal("Series", component.Find(".calendar-mode-pill").TextContent.Trim()));
        component.WaitForAssertion(() => Assert.EndsWith(opened, navigation.Uri, StringComparison.Ordinal));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.Empty(_viewSyncService.PublishedUrls);

        // A choice that the user makes afterwards is shared again.
        component.Find("button[title='Next week']").Click();
        component.WaitForAssertion(() => Assert.Single(_viewSyncService.PublishedUrls));
    }

    [Fact]
    public void ViewSync_BackToAnotherPageOpensTheNewerViewOfTheGroup()
    {
        const string mine = "/movies?week=2026-05-11&day=2026-05-12&movieLang=nl";
        const string theirs = "/movies?week=2026-05-18&day=2026-05-19&movieLang=fr";
        var (component, navigation) = RenderSynced("/series?week=2026-05-04&day=2026-05-05&seriesLang=nl");
        JSInterop.Setup<ViewSyncLastSeen?>("premiereViewSync.getLastSeen", "movies").SetResult(new ViewSyncLastSeen(mine, 10, "group-a"));
        _viewSyncService.SetGroupState(StateOf("movies", theirs, 11));

        // The address that this device published before it went to Series, as the Back button of the browser gives it.
        component.InvokeAsync(() => navigation.NavigateTo(mine));

        component.WaitForAssertion(() => Assert.EndsWith(theirs, navigation.Uri, StringComparison.Ordinal));
        Assert.DoesNotContain(mine, _viewSyncService.PublishedUrls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ViewSync_BackToAnOlderViewShowsItOnlyHere(bool asNewPage)
    {
        const string older = "/movies?week=2026-05-11&day=2026-05-12&movieLang=nl";
        const string newest = "/movies?week=2026-05-18&day=2026-05-19&movieLang=nl";
        JSInterop.Setup<ViewSyncLastSeen?>("premiereViewSync.getLastSeen", "movies").SetResult(new ViewSyncLastSeen(newest, 11, "group-a"));
        _viewSyncService.SetGroupState(StateOf("movies", newest, 11));

        // Back also comes from Settings or another site, and then it opens the calendar as a new page.
        if (asNewPage) JSInterop.Setup<bool>("premiereViewSync.takeOpenedByUser").SetResult(false);
        var (component, navigation) = RenderSynced(asNewPage ? older : "/series?week=2026-05-04&day=2026-05-05&seriesLang=nl", keepPublished: asNewPage);
        if (!asNewPage) component.InvokeAsync(() => navigation.NavigateTo(older));

        component.WaitForAssertion(() => Assert.Equal("Movies", component.Find(".calendar-mode-pill").TextContent.Trim()));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.Contains("/movies?week=2026-05-11", navigation.Uri, StringComparison.Ordinal);
        Assert.Empty(_viewSyncService.PublishedUrls);

        // What the user chooses from there is for everyone again.
        component.Find("button[title='Next week']").Click();
        component.WaitForAssertion(() => Assert.Contains("week=2026-05-18", Assert.Single(_viewSyncService.PublishedUrls), StringComparison.Ordinal));
    }

    [Fact]
    public void ViewSync_ChoosingTheDayThatBackAlreadyShowsIsPublished()
    {
        const string older = "/series?week=2026-05-04&day=2026-05-05&seriesLang=en,nl&seriesRuntimeMin=0&seriesRuntimeMax=360";
        var (component, navigation) = RenderSynced("/series?week=2026-05-11&day=2026-05-12");
        component.InvokeAsync(() => navigation.NavigateTo(older));
        component.WaitForAssertion(() => Assert.Contains("active", component.Find("button[data-day-target='premiere-day-20260505']").ClassName, StringComparison.Ordinal));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.Empty(_viewSyncService.PublishedUrls);

        var shown = navigation.Uri;
        component.Find("button[data-day-target='premiere-day-20260505']").Click();

        // The address stays as it is, so the choice itself has to reach the group.
        component.WaitForAssertion(() => Assert.Equal(older, Assert.Single(_viewSyncService.PublishedUrls)));
        Assert.Equal(shown, navigation.Uri);
    }

    [Fact]
    public void ViewSync_ALinkWithOnlyACountingMarkChangesNothingForTheGroup()
    {
        JSInterop.Setup<bool>("premiereViewSync.takeOpenedByUser").SetResult(true);
        var (component, _) = RenderSynced("/movies?utm_source=shortcut&fbclid=abc", keepPublished: true);
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();

        Assert.Empty(_viewSyncService.PublishedUrls);
    }

    [Fact]
    public void ViewSync_TwoQuickBackPressesReplaceNothing()
    {
        const string movies = "/movies?week=2026-05-11&day=2026-05-12&movieLang=nl";
        JSInterop.Setup<ViewSyncLastSeen?>("premiereViewSync.getLastSeen", "movies").SetResult(new ViewSyncLastSeen(movies, 10, "group-a"));
        _viewSyncService.SetGroupState(StateOf("movies", movies, 10));
        var (component, navigation) = RenderSynced("/series?week=2026-05-18&day=2026-05-19&seriesLang=nl");
        var firstRead = _viewSyncService.LatestStateGate = new TaskCompletionSource();

        component.InvokeAsync(() => navigation.NavigateTo(movies));
        component.WaitForAssertion(() => Assert.Null(_viewSyncService.LatestStateGate));
        component.InvokeAsync(() => navigation.NavigateTo("/series?week=2026-05-04&day=2026-05-05&seriesLang=nl"));
        firstRead.SetResult();

        component.WaitForAssertion(() => Assert.Contains("active", component.Find("button[data-day-target='premiere-day-20260505']").ClassName, StringComparison.Ordinal));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.Empty(_viewSyncService.PublishedUrls);
    }

    [Fact]
    public void ViewSync_AChoiceIsPublishedAlsoWhenTheGroupHadThatViewBefore()
    {
        var (component, navigation) = RenderSynced("/series?week=2026-05-04&day=2026-05-05", keepPublished: true);
        var opened = Assert.Single(_viewSyncService.PublishedUrls);

        component.InvokeAsync(() => navigation.NavigateTo("/series?week=2026-05-11&day=2026-05-12&seriesLang=en,nl&seriesRuntimeMin=0&seriesRuntimeMax=360"));
        component.WaitForAssertion(() => Assert.Contains("active", component.Find("button[data-day-target='premiere-day-20260512']").ClassName, StringComparison.Ordinal));
        component.Find("button[title='Previous week']").Click();
        component.WaitForAssertion(() => Assert.Equal(2, _viewSyncService.PublishedUrls.Count));
        component.Find("button[data-day-target='premiere-day-20260505']").Click();

        component.WaitForAssertion(() => Assert.Equal(3, _viewSyncService.PublishedUrls.Count));
        Assert.Equal(opened, _viewSyncService.PublishedUrls[^1]);
    }

    [Fact]
    public void ViewSync_TheFirstPageReplacesNothingWhenTheGroupCannotBeRead()
    {
        _viewSyncService.GetLatestStateException = new TimeoutException("Database away.");

        var (component, navigation) = RenderSynced("/series?week=2026-05-04", keepPublished: true);

        component.WaitForAssertion(() => Assert.Contains("seriesLang=", navigation.Uri, StringComparison.Ordinal));
        component.InvokeAsync(() => { }).GetAwaiter().GetResult();
        Assert.Empty(_viewSyncService.PublishedUrls);

        // A choice that the user makes afterwards is shared again.
        component.Find("button[title='Next week']").Click();
        component.WaitForAssertion(() => Assert.Single(_viewSyncService.PublishedUrls));
    }

    [Fact]
    public void SavedFilters_AnAnswerThatComesLateDoesNotPullTheUserBack()
    {
        var (component, navigation) = RenderSynced("/?week=2026-05-04&day=2026-05-05");
        var saved = JSInterop.Setup<string?>("premiereFilterStorage.get", "premiere-calendar:filters:v2:series");
        component.InvokeAsync(() => navigation.NavigateTo("/series"));
        component.WaitForAssertion(() => Assert.Single(saved.Invocations));

        component.InvokeAsync(() => navigation.NavigateTo("/movies?week=2026-05-04&day=2026-05-05"));
        saved.SetResult("seriesLang=fr");

        // Nothing on the page shows that the late answer was handled, so this gives it time to go wrong.
        Assert.False(SpinWait.SpinUntil(() => navigation.Uri.Contains("/series", StringComparison.Ordinal), TimeSpan.FromMilliseconds(400)));
    }

    [Fact]
    public void ViewSync_TheMessageAboutAWaitingViewDisappearsOnAnotherPage()
    {
        var (component, navigation) = RenderSynced("/series?week=2026-05-04&day=2026-05-05");
        QueueAView(component);

        component.InvokeAsync(() => navigation.NavigateTo("/movies?week=2026-05-04&day=2026-05-05"));

        component.WaitForAssertion(() => Assert.Empty(component.FindAll("[data-testid='view-sync-queued']")));
    }

    [Fact]
    public void ViewSync_TheMessageAboutAWaitingViewDisappearsAfterANewerChoiceHere()
    {
        var (component, navigation) = RenderSynced("/series?week=2026-05-04&day=2026-05-05");
        QueueAView(component);

        component.Find("button[title='Next week']").Click();

        component.WaitForAssertion(() => Assert.Empty(component.FindAll("[data-testid='view-sync-queued']")));
        Assert.Contains("week=2026-05-11", navigation.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewSync_ATabFollowsTheNewGroupAfterAnotherTabChangedIt()
    {
        var (component, navigation) = RenderSynced("/series?week=2026-05-04&day=2026-05-05");
        component.InvokeAsync(() => _viewSyncService.RaiseStateChanged(StateOf("series", "/series?week=2026-05-11&day=2026-05-12", 10)));
        component.WaitForAssertion(() => Assert.Contains("week=2026-05-11", navigation.Uri, StringComparison.Ordinal));

        component.InvokeAsync(() => _viewSyncService.MoveDevice("device-a", "group-b"));
        component.InvokeAsync(() => _viewSyncService.RaiseStateChanged(StateOf("series", "/series?week=2026-05-18&day=2026-05-19", 11)));
        Assert.False(SpinWait.SpinUntil(() => navigation.Uri.Contains("week=2026-05-18", StringComparison.Ordinal), TimeSpan.FromMilliseconds(300)));
        // The first change in the other group has a lower number than the last one of the old group.
        component.InvokeAsync(() => _viewSyncService.RaiseStateChanged(StateOf("series", "/series?week=2026-05-25&day=2026-05-26", 1) with { GroupId = "group-b" }));

        component.WaitForAssertion(() => Assert.Contains("week=2026-05-25", navigation.Uri, StringComparison.Ordinal));
    }

    [Fact]
    public void Filters_SavingRemovesTheSharedFiltersOfAnOldLink()
    {
        var (component, navigation) = RenderSynced("/?week=2026-05-04&day=2026-05-05&lang=nl&genres=18&q=dune&runtimeMin=30");
        component.Find("button[title='Open filters']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll("[data-testid='filter-pane']")));

        component.Find("button[title='Save filters']").Click();

        component.WaitForAssertion(() => Assert.Contains("seriesLang=nl", navigation.Uri, StringComparison.Ordinal));
        foreach (var old in new[] { "&lang=", "?lang=", "&genres=", "&q=", "&runtimeMin=" })
            Assert.DoesNotContain(old, navigation.Uri, StringComparison.Ordinal);
    }

    private (IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> Component, NavigationManager Navigation) RenderSynced(string url, bool keepPublished = false)
    {
        var service = new FakePremiereService();
        Services.AddSingleton<IPremiereService>(service);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var component = Render<PremiereCalendar.Components.Pages.Calendar>();
        component.WaitForAssertion(() => Assert.Single(service.Calls));
        if (!keepPublished) _viewSyncService.PublishedUrls.Clear();
        return (component, navigation);
    }

    private void QueueAView(IRenderedComponent<PremiereCalendar.Components.Pages.Calendar> component)
    {
        component.Find("button[title='Open filters']").Click();
        component.InvokeAsync(() => _viewSyncService.RaiseStateChanged(StateOf("series", "/series?week=2026-05-11&day=2026-05-12", 10)));
        component.Find("button[title='Cancel filter changes']").Click();
        component.WaitForAssertion(() => Assert.Single(component.FindAll("[data-testid='view-sync-queued']")));
    }

    private static ViewSyncGroupState StateOf(string route, string url, long revision) =>
        new("group-a", route, url, revision, DateTimeOffset.Parse("2026-05-10T10:01:00Z"), "device-b", "Tablet");
}
