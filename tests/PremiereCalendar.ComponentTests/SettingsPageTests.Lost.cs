using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class SettingsPageTests
{
    [Fact]
    public void SettingsPage_MarksUnsavedInputForTheGuardOfMenuLinks()
    {
        UseSettingsFakes();
        var component = RenderSettings();
        Assert.Equal("false", component.Find(".settings-shell").GetAttribute("data-unsaved"));

        component.Find("input[aria-label='Sonarr tag on add']").Change("changed");

        Assert.Equal("true", component.Find(".settings-shell").GetAttribute("data-unsaved"));
    }
}
