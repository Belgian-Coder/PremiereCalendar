using Bunit;
using Microsoft.AspNetCore.Components.Web;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;

namespace PremiereCalendar.ComponentTests;

public sealed class ScreenComponentTests : BunitContext
{
    [Fact]
    public void FilterDialog_StaysOpenWhenASelectionDragEndsBesideIt()
    {
        var closed = 0;
        var component = Render<CalendarFilterDialog>(parameters => parameters
            .Add(x => x.PageMode, CalendarPageMode.All)
            .Add(x => x.Filters, CalendarFilters.CreateDefault())
            .Add(x => x.OnClose, () => { closed++; }));
        var overlay = component.Find(".filter-overlay");

        // Pressed in the panel and released beside it: the browser clicks the overlay, which saw no press.
        component.Find(".filter-pane").MouseDown(new MouseEventArgs());
        overlay.Click();
        Assert.Equal(0, closed);

        overlay.MouseDown(new MouseEventArgs());
        overlay.Click();
        Assert.Equal(1, closed);
    }

    [Fact]
    public void CalendarDay_PassesACorrectedTvdbNumberToSonarr()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var item = new PremiereItem
        {
            CanonicalId = "tv:100", Type = PremiereItemType.SeriesPremiere, MediaType = PremiereMediaType.Series,
            TmdbId = 100, TvdbId = 111, Title = "New Series", PremiereDate = new DateOnly(2026, 5, 4)
        };
        int? added = null;
        var component = Render<CalendarDay>(parameters => parameters
            .Add(x => x.Day, item.PremiereDate)
            .Add(x => x.Items, [item])
            .Add(x => x.IntegrationSettings, new IntegrationSettings { Sonarr = new SonarrIntegrationSettings { Enabled = true } })
            .Add(x => x.OnAddToArr, sent => { added = sent.TvdbId; }));

        component.Render(parameters => parameters.Add(x => x.Items, [item with { TvdbId = 222 }]));
        component.Find(".arr-add-button.sonarr").Click();

        Assert.Equal(222, added);
    }
}
