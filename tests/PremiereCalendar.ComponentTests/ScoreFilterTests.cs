using Bunit;
using Microsoft.AspNetCore.Components;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;

namespace PremiereCalendar.ComponentTests;

public sealed class ScoreFilterTests : BunitContext
{
    [Fact]
    public void ScoreFilter_ChangingMinimumUpdatesFiltersAndNotifies()
    {
        var filters = new CalendarFilters();
        var notifications = 0;

        var component = Render<ScoreFilter>(parameters => parameters
            .Add(x => x.Filters, filters)
            .Add(x => x.OnFiltersChanged, EventCallback.Factory.Create(this, () => notifications++)));

        component.FindAll("input[type='number']")[0].Change("4.5");

        Assert.Equal(4.5, filters.MinScore);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void ScoreFilter_ChangingMaximumUpdatesFilters()
    {
        var filters = new CalendarFilters { MaxScore = 10 };

        var component = Render<ScoreFilter>(parameters => parameters
            .Add(x => x.Filters, filters));

        component.FindAll("input[type='number']")[1].Change("8.5");

        Assert.Equal(8.5, filters.MaxScore);
    }

    [Theory]
    [InlineData(ScoreSource.RottenTomatoes, "0 to 10: 7 means 70%.")]
    [InlineData(ScoreSource.Metacritic, "0 to 10: 7 means 70/100.")]
    public void ScaleHint_IsShownAndDescribesBothFields(ScoreSource source, string expected)
    {
        var component = Render<ScoreFilter>(parameters => parameters
            .Add(x => x.Filters, new CalendarFilters { ScoreSource = ScoreSource.Tmdb }));
        Assert.All(component.FindAll("input[type='number']"), input => Assert.False(input.HasAttribute("aria-describedby")));

        component.Find("select").Change(source.ToString());

        var inputs = component.FindAll("input[type='number']");
        Assert.All(inputs, input => Assert.Equal(expected, component.Find($"#{input.GetAttribute("aria-describedby")}").TextContent.Trim()));
    }
}
