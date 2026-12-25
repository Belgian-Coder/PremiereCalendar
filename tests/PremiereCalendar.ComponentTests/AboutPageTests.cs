using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed class AboutPageTests : BunitContext
{
    [Fact]
    public void AboutStillOpensAndSaysTheStatusIsNotAvailableWhenTheDatabaseIsDown()
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new DownStore());

        var cut = Render<PremiereCalendar.Components.Pages.About>();

        Assert.Contains("Source status is not available right now.", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".source-status-item"));
    }

    private sealed class DownStore : IIntegrationSettingsStore
    {
        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default)
            => throw new IOException("Settings database is unavailable.");

        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
            => throw new IOException("Settings database is unavailable.");
    }
}
