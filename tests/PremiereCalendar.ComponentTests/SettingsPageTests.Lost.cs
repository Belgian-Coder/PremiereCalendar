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

    [Fact]
    public void SettingsPage_AFailedViewSyncLoadCannotBeSavedAndCanBeTriedAgain()
    {
        UseSettingsFakes();
        _viewSyncService.GetOverviewException = new IOException("Database is away.");
        var component = RenderSettings();

        var retry = component.WaitForElement("button[aria-label='Try loading view sync again']");
        Assert.Empty(component.FindAll("button[aria-label='Save view sync settings']"));
        Assert.True(component.Find("input[aria-label='Sync viewing on this browser']").HasAttribute("disabled"));

        _viewSyncService.GetOverviewException = null;
        retry.Click();

        component.WaitForElement("button[aria-label='Save view sync settings']");
    }
}
