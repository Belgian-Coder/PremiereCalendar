using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class SettingsPageTests
{
    [Fact]
    public void Opening_TheFormIsShownWhileSonarrHasNotAnsweredYet()
    {
        var sonarr = new TaskCompletionSource();
        var arr = new FakeArrIntegrationService { SonarrGate = sonarr };
        var store = new FakeIntegrationSettingsStore();
        store.Settings.Sonarr.Enabled = true;
        store.Settings.Sonarr.BaseUrl = "http://sonarr.test:8989";
        store.Settings.Sonarr.ApiKey = "sonarr-key";
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(arr);
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = Render<PremiereCalendar.Components.Pages.Settings>();

        component.WaitForAssertion(() => Assert.Single(component.FindAll("button[title='Save integration settings']")));
        component.WaitForAssertion(() => Assert.Contains("Loading Sonarr...", component.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Loading settings...", component.Markup, StringComparison.Ordinal);

        sonarr.SetResult();

        component.WaitForAssertion(() => Assert.DoesNotContain("Loading Sonarr...", component.Markup, StringComparison.Ordinal));
        Assert.Equal(1, arr.SonarrCallCount);
    }

    [Fact]
    public void Opening_TheSettingsComeBeforeTheTechnicalStatus()
    {
        UseSettingsFakes();

        var panels = RenderSettings().FindAll(".settings-grid .settings-panel");

        Assert.Equal("View sync settings", panels[0].GetAttribute("aria-label"));
        Assert.Equal("local-status-center", panels[^1].GetAttribute("data-testid"));
    }
}
