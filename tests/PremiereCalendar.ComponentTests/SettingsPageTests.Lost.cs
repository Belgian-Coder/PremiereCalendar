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

    [Fact]
    public async Task SettingsPage_SaveDoesNotReportSuccessWhenViewSyncFails()
    {
        UseSettingsFakes();
        _viewSyncService.SaveDeviceException = new IOException("Database is away.");
        var component = RenderSettings();
        component.WaitForElement("input[aria-label='This device name']").Change("Office PC");

        await component.Find("button[title='Save integration settings']").ClickAsync(new());

        Assert.Contains("View sync failed", component.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings saved", component.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPage_ConnectSimklAlsoSavesViewSync()
    {
        var store = new FakeIntegrationSettingsStore();
        store.Settings.Sources.Simkl.ClientId = "client";
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        component.WaitForElement("input[aria-label='This device name']").Change("Office PC");

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() => Assert.Equal("Office PC", _viewSyncService.LastSavedName));
    }

    [Fact]
    public void SettingsPage_ImportAsksBeforeDroppingUnsavedInput()
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        var drop = JSInterop.Setup<bool>("confirm", _ => true);
        drop.SetResult(false);
        component.Find("input[aria-label='Sonarr tag on add']").Change("changed");
        component.Find("textarea[aria-label='Settings backup JSON']").Change("{}");

        component.FindAll("section[aria-label='Backup and restore settings'] button")[1].Click();

        component.WaitForAssertion(() => Assert.Single(drop.Invocations));
        Assert.Equal("changed", component.Find("input[aria-label='Sonarr tag on add']").GetAttribute("value"));
        Assert.DoesNotContain("Import failed", component.Markup, StringComparison.Ordinal);
    }
}
