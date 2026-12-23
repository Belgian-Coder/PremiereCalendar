using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Components.Shared;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class SettingsPageTests
{
    [Fact]
    public async Task SettingsPage_AsksBeforeLeavingWithUnsavedChanges()
    {
        UseSettingsFakes();
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/settings");
        var component = RenderSettings();
        var leave = JSInterop.Setup<bool>("confirm", _ => true);
        leave.SetResult(false);
        component.Find("input[aria-label='Sonarr tag on add']").Change("changed");

        await component.InvokeAsync(() => navigation.NavigateTo("/movies"));

        component.WaitForAssertion(() => Assert.Single(leave.Invocations));
        Assert.EndsWith("/settings", navigation.Uri);
    }

    [Fact]
    public void SettingsPage_MainSaveButtonAlsoStoresViewSync()
    {
        UseSettingsFakes();
        _viewSyncService.Overview = _viewSyncService.Overview with
        {
            Groups = [new ViewSyncGroup("group-a", "Home", DateTimeOffset.Parse("2026-05-10T10:00:00Z"))]
        };
        var component = RenderSettings();
        component.WaitForElement("select[aria-label='View sync group']").Change("group-a");
        component.Find("input[aria-label='Sync viewing on this browser']").Change(true);
        Assert.Equal("Unsaved changes", component.Find(".settings-dirty").TextContent);

        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() => Assert.Equal("group-a", _viewSyncService.LastSavedGroupId));
        Assert.True(_viewSyncService.LastSavedEnabled);
        component.WaitForAssertion(() => Assert.Equal("All changes saved", component.Find(".settings-dirty").TextContent));
    }

    [Fact]
    public void SettingsPage_ConnectSimklAsksBeforeSavingOtherChanges()
    {
        var store = new FakeIntegrationSettingsStore();
        store.Settings.Sources.Simkl.ClientId = "client";
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        var save = JSInterop.Setup<bool>("confirm", _ => true);
        save.SetResult(false);
        component.Find("input[aria-label='Sonarr tag on add']").Change("changed");

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() => Assert.Single(save.Invocations));
        Assert.Empty(store.Saves);
    }

    [Fact]
    public void SettingsPage_LoadsViewSyncWhenThePhoneSleptDuringTheBrowserCall()
    {
        UseSettingsFakes();
        JSInterop.Setup<string>("premiereViewSync.getOrCreateDeviceId").SetException(new TaskCanceledException());

        var component = RenderSettings();

        component.WaitForAssertion(() => Assert.DoesNotContain("Loading view sync...", component.Markup));
    }

    [Fact]
    public async Task SettingsPage_ExportMessageNamesWhatTheExportHolds()
    {
        var store = new FakeIntegrationSettingsStore();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        var secrets = "section[aria-label='Backup and restore settings'] input[type='checkbox']";
        component.Find(secrets).Change(true);
        store.ReadGate = read;
        var export = component.FindAll("button").Single(button => button.TextContent.Trim() == "Export").ClickAsync(new());
        component.Find(secrets).Change(false);

        read.SetResult();
        await export;

        component.WaitForAssertion(() => Assert.Contains("with API secrets included", component.Markup));
    }

    [Fact]
    public void BackupPanel_TakesPastedTextBeforeTheFieldLosesFocus()
    {
        var pasted = "";
        var component = Render<SettingsBackupRestorePanel>(parameters => parameters
            .Add(x => x.BackupJsonChanged, value => pasted = value));

        component.Find("textarea").Input("{}");

        Assert.Equal("{}", pasted);
    }
}
