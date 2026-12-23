using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class CalendarPageTests
{
    [Fact]
    public async Task CalendarPage_DayChosenBeforeTheOtherPageIsReadyStillLoadsIt()
    {
        var service = new FakePremiereService();
        Services.AddSingleton<IPremiereService>(service);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/series?week=2026-05-04&day=2026-05-06");
        var component = Render<PremiereCalendar.Components.Pages.Calendar>();
        component.WaitForAssertion(() => Assert.Single(service.Calls));
        // The browser does not answer, so the switch to Movies is still busy when the day is chosen.
        JSInterop.SetupVoid("premiereCalendarWeek.scrollCalendarToTop");

        await component.InvokeAsync(() => navigation.NavigateTo("/movies?week=2026-05-04&day=2026-05-06"));
        await component.InvokeAsync(() => navigation.NavigateTo("/movies?week=2026-05-04&day=2026-05-07"));

        component.WaitForAssertion(() => Assert.Equal(2, service.Calls.Count));
    }

    [Fact]
    public void CalendarPage_LoadsWhenThePhoneSleptDuringTheFirstBrowserCall()
    {
        var service = new FakePremiereService();
        Services.AddSingleton<IPremiereService>(service);
        JSInterop.Setup<bool>("premiereCalendarDensity.initialize", _ => true).SetException(new TaskCanceledException());

        var component = Render<PremiereCalendar.Components.Pages.Calendar>();

        component.WaitForAssertion(() => Assert.Single(service.Calls));
    }
}
