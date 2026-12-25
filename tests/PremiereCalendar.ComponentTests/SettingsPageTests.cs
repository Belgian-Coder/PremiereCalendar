using System.Reflection;
using Bunit;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PremiereCalendar.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.ComponentTests;

public sealed partial class SettingsPageTests : BunitContext
{
    private readonly FakeViewSyncService _viewSyncService = new();
    private readonly InMemoryAppStateStore _appStateStore = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"premiere-settings-tests-{Guid.NewGuid():N}");

    public SettingsPageTests()
    {
        Directory.CreateDirectory(_root);
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.Setup<string>("premiereViewSync.getOrCreateDeviceId").SetResult("device-a");
        // The user answers yes, unless a test says otherwise.
        JSInterop.Setup<bool>("confirm", _ => true).SetResult(true);
        Services.AddLogging();
        Services.AddSingleton<IViewSyncService>(_viewSyncService);
        Services.AddSingleton<IAppStateStore>(_appStateStore);
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton(sp => new CacheInspectorService(
            Microsoft.Extensions.Options.Options.Create(new CalendarCacheOptions { Directory = "cache/calendar" }),
            Microsoft.Extensions.Options.Options.Create(new ImageCacheOptions { Directory = "cache/images" }),
            new FakeWebHostEnvironment(_root)));
        Services.AddSingleton<BackgroundJobTimelineService>();
        Services.AddSingleton<IProviderCacheStateStore, FakeProviderCacheStateStore>();
        Services.AddSingleton<IOmdbCacheStore, FakeOmdbCacheStore>();
        Services.AddSingleton<IImdbRatingsStore, FakeImdbRatingsStore>();
        Services.AddSingleton<IOmdbClient, FakeOmdbClient>();
        Services.AddSingleton<IRottenTomatoesClient, FakeRottenTomatoesClient>();
        Services.AddSingleton<ITmdbClient, FakeTmdbClient>();
        Services.AddSingleton<RatingMapper>();
        Services.AddSingleton<ScoreBackfillService>();
        Services.AddSingleton<MissingExternalIdRepairService>();
        Services.AddSingleton<ICalendarCache, FakeCalendarCache>();
        Services.AddSingleton<SourceHealthService>();
        Services.AddSingleton<CalendarDataMaintenanceService>();
        Services.AddSingleton<SettingsBackupService>();
    }

    [Fact]
    public void SettingsPage_ShowsFailedImdbImportNextToTheLastSuccessfulOne()
    {
        UseSettingsFakes();
        Services.AddSingleton<IImdbRatingsStore>(new FakeImdbRatingsStore
        {
            State = new(new DateTimeOffset(2026, 5, 4, 3, 0, 0, TimeSpan.Zero), 12, "Download failed with 404.")
        });

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var row = component.FindAll(".source-health-row").Single(row => row.TextContent.Contains("IMDb dataset"));
            Assert.Contains("Imported ", row.TextContent);
            Assert.Contains("Last try failed: Download failed with 404.", row.TextContent);
        });
    }

    [Fact]
    public void SettingsPage_DoesNotWalkTheCacheOnThePageThread()
    {
        UseSettingsFakes();
        using var release = new ManualResetEventSlim();
        var released = true;
        Services.AddSingleton(new CacheInspectorService(
            Microsoft.Extensions.Options.Options.Create(new CalendarCacheOptions { Directory = "cache/calendar" }),
            Microsoft.Extensions.Options.Options.Create(new ImageCacheOptions { Directory = "cache/images" }),
            new FakeWebHostEnvironment(_root) { BeforeContentRoot = () => released &= release.Wait(TimeSpan.FromSeconds(5)) }));

        var component = Render<PremiereCalendar.Components.Pages.Settings>();
        release.Set();

        component.WaitForAssertion(() => Assert.Contains("Calendar cache", component.Markup));
        Assert.True(released, "Rendering waited for the cache walk.");
    }

    [Fact]
    public void SettingsPage_DropsOldRuntimeStatusWhenReadingStatusFails()
    {
        UseSettingsFakes();
        var ratings = new FakeImdbRatingsStore();
        Services.AddSingleton<IImdbRatingsStore>(ratings);
        var component = RenderSettings();
        component.WaitForAssertion(() => Assert.Contains("Calendar cache", component.Markup));
        typeof(PremiereCalendar.Components.Pages.Settings)
            .GetField("_systemStatus", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(component.Instance, new SystemStatusSnapshot(new Dictionary<string, int>(), [],
                new DatabaseStatusSnapshot(4, 4, true, "Connected.", null), BuildVersionInfo.Current));
        component.Render();
        Assert.Contains("healthy", component.Find("[data-testid='runtime-status']").TextContent);

        ratings.Failure = new InvalidOperationException("Database is away.");
        component.FindAll("button").Single(button => button.TextContent.Trim() == "Refresh").Click();

        component.WaitForAssertion(() => Assert.Contains("Runtime status is not loaded yet.",
            component.Find("[data-testid='runtime-status']").TextContent));
        // "No history" and an old import time would look like good news.
        Assert.Contains("Jobs: Unknown", component.Markup, StringComparison.Ordinal);
        Assert.Contains("Background jobs are not loaded yet.", component.Markup, StringComparison.Ordinal);
        Assert.Contains("Source health is not loaded yet.", component.Markup, StringComparison.Ordinal);
    }

    // The form comes first; the status and the options of Sonarr and Radarr follow.
    private IRenderedComponent<PremiereCalendar.Components.Pages.Settings> RenderSettings()
    {
        var page = Render<PremiereCalendar.Components.Pages.Settings>();
        page.WaitForState(() => page.FindAll(".integration-status").All(badge => !badge.TextContent.EndsWith(": Loading", StringComparison.Ordinal))
            && !new[] { "Loading settings...", "Loading Sonarr...", "Loading Radarr..." }.Any(page.Markup.Contains));
        // The wait can end inside a render that still runs. An event sent then waits for that render, and the test does not.
        page.InvokeAsync(() => { }).GetAwaiter().GetResult();
        return page;
    }

    private void UseSettingsFakes()
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore());
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
    }

    [Fact]
    public void SettingsPage_ShowsRequiredTmdbNoticeWhenCalendarRedirectsForMissingToken()
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/settings?reason=tmdb&returnUrl=%2Fmovies%3Fweek%3D2026-05-04%26score%3Dimdb");

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var notice = component.Find("[data-testid='tmdb-required-notice']");
            Assert.Contains("TMDb token required", notice.TextContent);
            Assert.Contains("Save settings", notice.TextContent);
            Assert.Equal("alert", notice.GetAttribute("role"));
            Assert.Single(notice.QuerySelectorAll("a[href='settings#tmdb-token']"));
            Assert.Empty(notice.QuerySelectorAll("a[href='/movies?week=2026-05-04&score=imdb']"));
            Assert.Single(component.FindAll("#tmdb-token"));
            Assert.Contains("TMDb API read access token", component.Markup);
        });
    }

    [Fact]
    public void SettingsPage_HidesRequiredTmdbNoticeWhenTokenAlreadyExists()
    {
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-token" }
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/settings?reason=tmdb");

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.Empty(component.FindAll("[data-testid='tmdb-required-notice']"));
        });
    }

    [Fact]
    public void SettingsPage_SaveAfterTmdbSetupReturnsToOriginalCalendarUrl()
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/settings?reason=tmdb&returnUrl=%2Fmovies%3Fweek%3D2026-05-04%26score%3Dimdb");

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='TMDb API read access token']");
        component.Find("input[aria-label='TMDb API read access token']").Change("tmdb-token");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("tmdb-token", store.Settings.Sources.Tmdb.BearerToken);
            Assert.EndsWith("/movies?week=2026-05-04&score=imdb", new Uri(navigation.Uri).PathAndQuery);
        });
    }

    [Theory]
    [InlineData("%2F%5Cevil.example")]
    [InlineData("%5C%5Cevil.example")]
    [InlineData("%2Fmovies%0AHost%3A%20evil.example")]
    public void SettingsPage_SaveAfterTmdbSetupRejectsUnsafeReturnUrl(string encodedReturnUrl)
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo($"/settings?reason=tmdb&returnUrl={encodedReturnUrl}");

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='TMDb API read access token']");
        component.Find("input[aria-label='TMDb API read access token']").Change("tmdb-token");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("tmdb-token", store.Settings.Sources.Tmdb.BearerToken);
            Assert.Equal("/settings", new Uri(navigation.Uri).AbsolutePath);
        });
    }

    [Fact]
    public void SettingsPage_SettingsLoadFailureShowsErrorPanel()
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new ThrowingIntegrationSettingsStore());
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var error = component.Find("[data-testid='settings-load-error']");
            Assert.Equal("alert", error.GetAttribute("role"));
            Assert.Contains("Settings could not be loaded", error.TextContent);
            Assert.Empty(component.FindAll("form"));
        });
    }

    [Fact]
    public void SettingsPage_ShowsLocalStatusCenterAndChecksForUpdates()
    {
        Directory.CreateDirectory(Path.Combine(_root, "cache", "calendar"));
        File.WriteAllText(Path.Combine(_root, "cache", "calendar", "20260511-20260517-default.json"), "{}");
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var status = component.Find("[data-testid='local-status-center']");
            Assert.Contains("Local status", status.TextContent);
            Assert.Contains("Calendar cache", status.TextContent);
            Assert.Contains("Source health", status.TextContent);
            Assert.Contains("Fill missing scores", status.TextContent);
            Assert.Contains("Repair IDs", status.TextContent);
            Assert.Contains("Backup", status.TextContent);
        });
    }

    [Fact]
    public async Task SettingsPage_JobTimelineKeepsProviderDeltaFailureVisibleAboveRoutineJobs()
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var timeline = Services.GetRequiredService<BackgroundJobTimelineService>();
        var failedAt = DateTimeOffset.Parse("2026-05-16T09:00:00Z");

        await timeline.RecordAsync(
            "Provider delta sync",
            BackgroundJobStatus.Failed,
            "TMDb change tracking timed out after 20 seconds.",
            failedAt,
            TimeSpan.FromSeconds(20),
            CancellationToken.None);
        for (var index = 0; index < 8; index++)
        {
            await timeline.RecordAsync(
                "Adjacent week prefetch",
                BackgroundJobStatus.Succeeded,
                $"Prefetched adjacent week {index.ToString(System.Globalization.CultureInfo.InvariantCulture)}.",
                failedAt.AddMinutes(index + 1),
                TimeSpan.FromMilliseconds(100),
                CancellationToken.None);
        }

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var jobTimeline = component.Find(".job-timeline");
            var firstJob = Assert.Single(jobTimeline.QuerySelectorAll("li").Take(1));
            Assert.Contains("Provider delta sync", firstJob.TextContent);
            Assert.Contains("TMDb change tracking timed out", firstJob.TextContent);
        });
    }

    [Fact]
    public void SettingsPage_BackupExportRedactsSecretsByDefault()
    {
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings { ApiKey = "sonarr-secret" },
                Sources = new SourceIntegrationSettings
                {
                    Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-secret" },
                    Watchmode = new WatchmodeSourceSettings { ApiKey = "watchmode-secret" },
                    Simkl = new SimklSourceSettings { ClientSecret = "simkl-secret", AccessToken = "simkl-token" }
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForElement("section[aria-label='Backup and restore settings']");
        component.Find("section[aria-label='Backup and restore settings'] button").Click();

        component.WaitForAssertion(() =>
        {
            var backupJson = component.Find("textarea[aria-label='Settings backup JSON']").TextContent;
            Assert.DoesNotContain("sonarr-secret", backupJson, StringComparison.Ordinal);
            Assert.DoesNotContain("tmdb-secret", backupJson, StringComparison.Ordinal);
            Assert.DoesNotContain("watchmode-secret", backupJson, StringComparison.Ordinal);
            Assert.DoesNotContain("simkl-secret", backupJson, StringComparison.Ordinal);
            Assert.DoesNotContain("simkl-token", backupJson, StringComparison.Ordinal);
        });
    }

    private static IntegrationSettings SettingsWithStoredSecrets() => new()
    {
        Sonarr = new SonarrIntegrationSettings { ApiKey = "stored-sonarr-key" },
        Radarr = new RadarrIntegrationSettings { ApiKey = "stored-radarr-key" },
        Sources = new SourceIntegrationSettings
        {
            Tmdb = new TmdbSourceSettings { BearerToken = "stored-tmdb-token" },
            Trakt = new TraktSourceSettings { ClientId = "stored-trakt-id" },
            Watchmode = new WatchmodeSourceSettings { ApiKey = "stored-watchmode-key" },
            Omdb = new OmdbSourceSettings { ApiKey = "stored-omdb-key" },
            Fanart = new FanartSourceSettings { ApiKey = "stored-fanart-key" },
            TheTvdb = new TheTvdbSourceSettings { ApiKey = "stored-tvdb-key" },
            Simkl = new SimklSourceSettings
            {
                ClientId = "stored-simkl-id",
                ClientSecret = "stored-simkl-secret",
                AccessToken = "stored-simkl-token"
            }
        }
    };

    private static readonly string[] StoredSecretValues =
    [
        "stored-sonarr-key", "stored-radarr-key", "stored-tmdb-token", "stored-trakt-id", "stored-watchmode-key",
        "stored-omdb-key", "stored-fanart-key", "stored-tvdb-key", "stored-simkl-id", "stored-simkl-secret",
        "stored-simkl-token"
    ];

    private FakeIntegrationSettingsStore RegisterStoreWithStoredSecrets(FakeArrIntegrationService? arr = null)
    {
        var store = new FakeIntegrationSettingsStore { Settings = SettingsWithStoredSecrets() };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(arr ?? new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        return store;
    }

    [Fact]
    public void SettingsPage_NeverRendersStoredSecretsAndShowsSavedIndicator()
    {
        RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='OMDb API key']");
        component.WaitForAssertion(() =>
        {
            foreach (var secret in StoredSecretValues)
            {
                Assert.DoesNotContain(secret, component.Markup, StringComparison.Ordinal);
            }

            var passwordInputs = component.FindAll("input[type='password']");
            Assert.Equal(StoredSecretValues.Length, passwordInputs.Count);
            Assert.All(passwordInputs, input => Assert.True(string.IsNullOrEmpty(input.GetAttribute("value"))));
            Assert.Contains("Saved", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
            Assert.NotEmpty(component.FindAll("button[aria-label='Clear OMDb API key']"));
        });
    }

    [Fact]
    public void SettingsPage_ShowsNotSetAndNoClearButtonWhenNoSecretIsStored()
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore());
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Not set", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
            Assert.Empty(component.FindAll("button[aria-label='Clear OMDb API key']"));
        });
    }

    [Fact]
    public void SettingsPage_SavingANonSecretEditKeepsEveryStoredSecret()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='TVmaze schedule countries']");
        component.Find("input[aria-label='TVmaze schedule countries']").Change("be");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(["BE"], store.Settings.Sources.Tvmaze.ScheduleCountries);
            Assert.Equal("stored-sonarr-key", store.Settings.Sonarr.ApiKey);
            Assert.Equal("stored-radarr-key", store.Settings.Radarr.ApiKey);
            Assert.Equal("stored-tmdb-token", store.Settings.Sources.Tmdb.BearerToken);
            Assert.Equal("stored-trakt-id", store.Settings.Sources.Trakt.ClientId);
            Assert.Equal("stored-watchmode-key", store.Settings.Sources.Watchmode.ApiKey);
            Assert.Equal("stored-omdb-key", store.Settings.Sources.Omdb.ApiKey);
            Assert.Equal("stored-fanart-key", store.Settings.Sources.Fanart.ApiKey);
            Assert.Equal("stored-tvdb-key", store.Settings.Sources.TheTvdb.ApiKey);
            Assert.Equal("stored-simkl-id", store.Settings.Sources.Simkl.ClientId);
            Assert.Equal("stored-simkl-secret", store.Settings.Sources.Simkl.ClientSecret);
            Assert.Equal("stored-simkl-token", store.Settings.Sources.Simkl.AccessToken);
        });
    }

    [Fact]
    public void SettingsPage_TmdbRequiredRedirectFlowWorksAfterTypingATokenAndSaving()
    {
        var store = new FakeIntegrationSettingsStore();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/settings?reason=tmdb&returnUrl=%2Fmovies%3Fweek%3D2026-05-04");

        var component = RenderSettings();

        component.WaitForAssertion(() => Assert.NotEmpty(component.FindAll("[data-testid='tmdb-required-notice']")));
        Assert.Contains("Not set", component.Find("[data-testid='secret-status-TmdbBearerToken']").TextContent);
        component.Find("input[aria-label='TMDb API read access token']").Change("typed-tmdb-token");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("typed-tmdb-token", store.Settings.Sources.Tmdb.BearerToken);
            Assert.EndsWith("/movies?week=2026-05-04", new Uri(navigation.Uri).PathAndQuery);
        });
    }

    [Fact]
    public void SettingsPage_ChangedArrUrlNeverSendsTheStoredKeyToTheNewHost()
    {
        var arr = new FakeArrIntegrationService();
        var store = RegisterStoreWithStoredSecrets(arr);
        store.Settings.Sonarr.Enabled = true;
        store.Settings.Sonarr.BaseUrl = "http://sonarr.test/";

        var component = RenderSettings();

        component.WaitForAssertion(() => Assert.Equal(1, arr.SonarrCallCount));
        component.Find("input[aria-label='Sonarr URL']").Change("http://evil.example/");
        component.Find("button[aria-label='Load Sonarr options: quality profiles and root folders']").Click();

        component.WaitForAssertion(() => Assert.Contains("Sonarr API key required", component.Markup));
        Assert.Equal(1, arr.SonarrCallCount);

        component.Find("input[aria-label='Sonarr API key']").Change("typed-sonarr-key");
        component.Find("button[aria-label='Load Sonarr options: quality profiles and root folders']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(2, arr.SonarrCallCount);
            Assert.Equal("typed-sonarr-key", arr.LastSonarrApiKey);
        });
    }

    [Fact]
    public void SettingsPage_ChangedArrUrlWithBlankKeyClearsTheStoredKeyOnSave()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        component.Find("input[aria-label='Radarr URL']").Change("http://evil.example/");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("http://evil.example/", store.Settings.Radarr.BaseUrl);
            Assert.Equal("", store.Settings.Radarr.ApiKey);
            Assert.Equal("stored-sonarr-key", store.Settings.Sonarr.ApiKey);
            Assert.Contains("saved API key was removed", component.Markup);
            Assert.Contains("Not set", component.Find("[data-testid='secret-status-RadarrApiKey']").TextContent);
        });
    }

    [Fact]
    public void SettingsPage_ShowsInlineHintAsSoonAsAnArrUrlDiffersFromTheSavedOne()
    {
        RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        Assert.Empty(component.FindAll("[data-testid='secret-url-hint-RadarrApiKey']"));

        component.Find("input[aria-label='Radarr URL']").Change("http://radarr.new/");

        component.WaitForAssertion(() =>
        {
            Assert.Contains("URL changed", component.Find("[data-testid='secret-url-hint-RadarrApiKey']").TextContent);
            Assert.Contains("enter the API key again", component.Find("[data-testid='secret-url-hint-RadarrApiKey']").TextContent);
            Assert.Empty(component.FindAll("[data-testid='secret-url-hint-SonarrApiKey']"));
        });

        component.Find("input[aria-label='Radarr API key']").Change("typed-radarr-key");
        component.WaitForAssertion(() =>
            Assert.Empty(component.FindAll("[data-testid='secret-url-hint-RadarrApiKey']")));

        component.Find("input[aria-label='Radarr API key']").Change("");
        component.Find("input[aria-label='Radarr URL']").Change("http://radarr.test");
        component.Find("input[aria-label='Radarr URL']").Change("");
        component.Find("input[aria-label='Radarr URL']").Change("http://other/");
        component.WaitForAssertion(() =>
            Assert.NotEmpty(component.FindAll("[data-testid='secret-url-hint-RadarrApiKey']")));
    }

    [Fact]
    public void SettingsPage_ChangedArrUrlAsksToCheckAKeptFolderAndProfile()
    {
        var store = RegisterStoreWithStoredSecrets();
        store.Settings.Radarr.RootFolderPath = "/movies";
        store.Settings.Radarr.QualityProfileId = 1;

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        component.Find("input[aria-label='Radarr URL']").Change("http://radarr.new/");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() => Assert.Contains("Radarr address changed", component.Markup));
        Assert.DoesNotContain("Sonarr address changed", component.Markup);
    }

    [Fact]
    public void SettingsPage_ChangedArrUrlStillAsksAfterTheOptionsWereLoadedBeforeSaving()
    {
        var store = RegisterStoreWithStoredSecrets();
        store.Settings.Radarr.RootFolderPath = "/movies";
        store.Settings.Radarr.QualityProfileId = 1;

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        component.Find("input[aria-label='Radarr URL']").Change("http://radarr.new/");
        component.Find("input[aria-label='Radarr API key']").Change("typed-radarr-key");
        component.Find("button[aria-label='Load Radarr options: quality profiles and root folders']").Click();
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() => Assert.Contains("Radarr address changed", component.Markup));
    }

    [Fact]
    public void SettingsPage_RemovedKeyNoticeStaysUntilDismissed()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        component.Find("input[aria-label='Radarr URL']").Change("http://evil.example/");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("", store.Settings.Radarr.ApiKey);
            Assert.Contains("saved API key was removed", component.Find("[data-testid='api-key-notice']").TextContent);
        });

        System.Threading.Thread.Sleep(3500);
        Assert.Single(component.FindAll("[data-testid='api-key-notice']"));

        component.Find("[data-testid='api-key-notice'] button").Click();
        Assert.Empty(component.FindAll("[data-testid='api-key-notice']"));
    }

    [Fact]
    public void SettingsPage_ChangedArrUrlWithATypedKeySavesTheTypedKey()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='Radarr URL']");
        component.Find("input[aria-label='Radarr URL']").Change("http://radarr.new/");
        component.Find("input[aria-label='Radarr API key']").Change("typed-radarr-key");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("http://radarr.new/", store.Settings.Radarr.BaseUrl);
            Assert.Equal("typed-radarr-key", store.Settings.Radarr.ApiKey);
        });
    }

    [Fact]
    public void SettingsPage_SimklAuthorizationPersistsOnlyTheReturnedTokenAndLeavesOtherDraftsPending()
    {
        var store = RegisterStoreWithStoredSecretsAndSimkl(out _);

        var component = RenderSettings();

        component.WaitForElement("button[aria-label='Reconnect SIMKL']");
        component.Find("button[aria-label='Reconnect SIMKL']").Click();
        component.WaitForElement("button[aria-label='I authorized SIMKL - save token']");

        component.Find("input[aria-label='SIMKL access token']").Change("typed-token-draft");
        component.Find("input[aria-label='OMDb API key']").Change("typed-omdb-key");
        component.Find("button[aria-label='Clear Fanart.tv API key']").Click();
        component.Find("button[aria-label='I authorized SIMKL - save token']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("returned-token", store.Settings.Sources.Simkl.AccessToken);
            Assert.Equal("stored-omdb-key", store.Settings.Sources.Omdb.ApiKey);
            Assert.Equal("stored-fanart-key", store.Settings.Sources.Fanart.ApiKey);
            Assert.Contains("New value will replace", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
            Assert.Contains("Not set", component.Find("[data-testid='secret-status-FanartApiKey']").TextContent);
        });

        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("typed-omdb-key", store.Settings.Sources.Omdb.ApiKey);
            Assert.Equal("", store.Settings.Sources.Fanart.ApiKey);
            Assert.Equal("returned-token", store.Settings.Sources.Simkl.AccessToken);
        });
    }

    [Fact]
    public async Task SettingsPage_ShowsAFailedSimklSyncUntilSimklIsConnectedAgain()
    {
        var store = RegisterStoreWithStoredSecretsAndSimkl(out _);
        store.Settings.Sources.Simkl.MinimumActivityCheckMinutes = 0;
        var simklAccount = new FakeSimklAccount();
        var library = new SimklLibraryService(simklAccount, store, new InMemoryAppStateStore(),
            Microsoft.Extensions.Options.Options.Create(new SimklOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SimklLibraryService>.Instance);
        Services.AddSingleton<ISimklLibrary>(library);
        await library.RefreshAsync();
        simklAccount.Refuses = true;
        await library.RefreshAsync();

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("Sync failed", component.Find("[data-testid='simkl-auth-status']").TextContent.Trim());
            var sync = component.Find("[data-testid='simkl-sync']").TextContent;
            Assert.Contains("The last sync with SIMKL failed", sync);
            Assert.Contains("Last successful sync: ", sync);
            Assert.Contains("click Reconnect SIMKL", sync);
        });

        component.Find("button[aria-label='Reconnect SIMKL']").Click();
        component.WaitForElement("button[aria-label='I authorized SIMKL - save token']").Click();

        // The failure belongs to the old token.
        component.WaitForAssertion(() =>
        {
            Assert.Equal("returned-token", store.Settings.Sources.Simkl.AccessToken);
            Assert.Equal("Connected", component.Find("[data-testid='simkl-auth-status']").TextContent.Trim());
            Assert.Empty(component.FindAll("[data-testid='simkl-sync']"));
        });
    }

    private sealed class FakeSimklAccount : HttpMessageHandler, IHttpClientFactory
    {
        public bool Refuses { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://api.simkl.com/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Refuses
                ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                : new HttpResponseMessage
                {
                    Content = new StringContent(request.RequestUri!.AbsolutePath == "/sync/activities" ? """{"all":"2026-05-01"}""" : "{}")
                });
    }

    private FakeIntegrationSettingsStore RegisterStoreWithStoredSecretsAndSimkl(out FakeSimklClient simkl)
    {
        var store = new FakeIntegrationSettingsStore { Settings = SettingsWithStoredSecrets() };
        store.Settings.Sources.Simkl.Enabled = true;
        simkl = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(
                Success: true,
                UserCode: "ABCD-EFGH",
                VerificationUrl: "https://simkl.com/pin/",
                ExpiresInSeconds: 600,
                IntervalSeconds: 30),
            PinStatusResult = new SimklPinStatusResult(SimklPinStatus.Authorized, AccessToken: "returned-token")
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(simkl);
        return store;
    }

    [Fact]
    public void SettingsPage_FailedSaveKeepsTypedSecretsPendingInsteadOfShowingThemSaved()
    {
        var store = RegisterStoreWithStoredSecrets();
        store.Settings.Sources.Omdb.ApiKey = "";

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='OMDb API key']");
        store.FailSave = true;
        component.Find("input[aria-label='OMDb API key']").Change("typed-omdb-key");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Settings not saved", component.Markup);
            Assert.Contains("New value will replace", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
            Assert.Equal("", store.Settings.Sources.Omdb.ApiKey);
        });

        store.FailSave = false;
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("typed-omdb-key", store.Settings.Sources.Omdb.ApiKey);
            Assert.Contains("Saved", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
        });
    }

    [Fact]
    public void SettingsPage_TypingASecretReplacesOnlyThatStoredValueAndNeverEchoesIt()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='OMDb API key']");
        component.Find("input[aria-label='OMDb API key']").Change("  replaced-omdb-key ");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("replaced-omdb-key", store.Settings.Sources.Omdb.ApiKey);
            Assert.Equal("stored-fanart-key", store.Settings.Sources.Fanart.ApiKey);
            Assert.Equal("stored-sonarr-key", store.Settings.Sonarr.ApiKey);
            Assert.DoesNotContain("stored-omdb-key", component.Markup, StringComparison.Ordinal);
            Assert.True(string.IsNullOrEmpty(component.Find("input[aria-label='OMDb API key']").GetAttribute("value")));
            Assert.Contains("Saved", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
        });
    }

    [Fact]
    public void SettingsPage_ClearRemovesOnlyThatStoredSecretOnSave()
    {
        var store = RegisterStoreWithStoredSecrets();

        var component = RenderSettings();

        component.WaitForElement("button[aria-label='Clear OMDb API key']");
        component.Find("button[aria-label='Clear OMDb API key']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Not set", component.Find("[data-testid='secret-status-OmdbApiKey']").TextContent);
            Assert.Empty(component.FindAll("button[aria-label='Clear OMDb API key']"));
        });

        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("", store.Settings.Sources.Omdb.ApiKey);
            Assert.Equal("stored-fanart-key", store.Settings.Sources.Fanart.ApiKey);
            Assert.Equal("stored-tmdb-token", store.Settings.Sources.Tmdb.BearerToken);
        });
    }

    [Fact]
    public void SettingsPage_ConnectionTestUsesStoredSecretWhenBlankAndTypedSecretOtherwise()
    {
        var arr = new FakeArrIntegrationService();
        var store = RegisterStoreWithStoredSecrets(arr);
        store.Settings.Sonarr.Enabled = true;
        store.Settings.Sonarr.BaseUrl = "http://sonarr.test/";

        var component = RenderSettings();

        component.WaitForAssertion(() => Assert.Equal("stored-sonarr-key", arr.LastSonarrApiKey));

        component.Find("button[aria-label='Load Sonarr options: quality profiles and root folders']").Click();
        component.WaitForAssertion(() => Assert.Equal("stored-sonarr-key", arr.LastSonarrApiKey));

        component.Find("input[aria-label='Sonarr API key']").Change("typed-sonarr-key");
        component.Find("button[aria-label='Load Sonarr options: quality profiles and root folders']").Click();

        component.WaitForAssertion(() => Assert.Equal("typed-sonarr-key", arr.LastSonarrApiKey));
        Assert.Equal("stored-sonarr-key", store.Settings.Sonarr.ApiKey);
    }

    [Fact]
    public void SettingsPage_LoadsABackupFileThatIsTooLargeToPaste()
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore { Settings = new IntegrationSettings() });
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        var backup = "{\"note\":\"" + new string('x', 1_500_000) + "\"}";

        component.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>()
            .UploadFiles(InputFileContent.CreateFromText(backup, "backup.json"));

        component.WaitForAssertion(() => Assert.Equal(backup,
            component.Find("textarea[aria-label='Settings backup JSON']").GetAttribute("value")));
    }

    [Fact]
    public async Task SettingsPage_ImportRehydratesDerivedCountryFieldsBeforeNextSave()
    {
        var sourceSettingsStore = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Tvmaze = new TvmazeSourceSettings { ScheduleCountries = ["BE", "NL"] },
                    Watchmode = new WatchmodeSourceSettings { Regions = ["BE", "NL"] }
                }
            }
        };
        var sourceBackup = new SettingsBackupService(sourceSettingsStore, _appStateStore, TimeProvider.System);
        var backupJson = await sourceBackup.ExportAsync(includeSecrets: true, CancellationToken.None);
        var targetStore = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Tvmaze = new TvmazeSourceSettings { ScheduleCountries = ["US"] },
                    Watchmode = new WatchmodeSourceSettings { Regions = ["US"] }
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(targetStore);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();

        component.WaitForElement("textarea[aria-label='Settings backup JSON']");
        component.Find("textarea[aria-label='Settings backup JSON']").Change(backupJson);
        component.FindAll("section[aria-label='Backup and restore settings'] button")[1].Click();
        component.WaitForAssertion(() => Assert.Equal(["BE", "NL"], targetStore.Settings.Sources.Tvmaze.ScheduleCountries));

        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(["BE", "NL"], targetStore.Settings.Sources.Tvmaze.ScheduleCountries);
            Assert.Equal(["BE", "NL"], targetStore.Settings.Sources.Watchmode.Regions);
        });
    }

    [Fact]
    public void SettingsPage_LoadsQualityProfileNamesOnOpenWhenIntegrationsAreConfigured()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key",
                    QualityProfileId = 4
                },
                Radarr = new RadarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://radarr.test/",
                    ApiKey = "radarr-key",
                    QualityProfileId = 5
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var sonarrSelect = component.Find("select[aria-label='Sonarr quality profile']");
            var radarrSelect = component.Find("select[aria-label='Radarr quality profile']");

            Assert.Contains("HD-1080p", sonarrSelect.TextContent);
            Assert.Contains("Ultra-HD", radarrSelect.TextContent);
            Assert.Equal("4", sonarrSelect.GetAttribute("value"));
            Assert.Equal("5", radarrSelect.GetAttribute("value"));
            Assert.Empty(component.FindAll("input[aria-label='Sonarr quality profile ID']"));
            Assert.Empty(component.FindAll("input[aria-label='Radarr quality profile ID']"));
        });
    }

    [Fact]
    public void SettingsPage_SelectsQualityProfilesByNameAfterOptionsLoad()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key",
                    QualityProfileId = 4
                },
                Radarr = new RadarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://radarr.test/",
                    ApiKey = "radarr-key",
                    QualityProfileId = 5
                },
                Sources = new SourceIntegrationSettings
                {
                    Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-token" },
                    Tvmaze = new TvmazeSourceSettings
                    {
                        Enabled = true,
                        EnableScheduleDiscovery = true,
                        ScheduleCountries = ["BE"]
                    },
                    Trakt = new TraktSourceSettings { Enabled = true },
                    Omdb = new OmdbSourceSettings { Enabled = false },
                    Fanart = new FanartSourceSettings { Enabled = false },
                    TheTvdb = new TheTvdbSourceSettings { Enabled = false },
                    Wikimedia = new WikimediaSourceSettings { Enabled = true }
                }
            }
        };
        var arrService = new FakeArrIntegrationService();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(arrService);
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.Find("button[aria-label='Load Sonarr options: quality profiles and root folders']").Click();
        component.Find("button[aria-label='Load Radarr options: quality profiles and root folders']").Click();

        component.WaitForAssertion(() =>
        {
            var sonarrSelect = component.Find("select[aria-label='Sonarr quality profile']");
            var radarrSelect = component.Find("select[aria-label='Radarr quality profile']");

            Assert.Contains("HD-1080p", sonarrSelect.TextContent);
            Assert.Contains("Ultra-HD", radarrSelect.TextContent);
            Assert.Equal("4", sonarrSelect.GetAttribute("value"));
            Assert.Equal("5", radarrSelect.GetAttribute("value"));
            Assert.Empty(component.FindAll(".settings-options-list"));
        });

        component.Find("select[aria-label='Sonarr quality profile']").Change("7");
        component.Find("select[aria-label='Radarr quality profile']").Change("6");
        component.Find("input[aria-label='TVmaze schedule countries']").Change("be, us, BE");
        component.Find("input[aria-label='Trakt client ID']").Change("trakt-client");
        component.Find("input[aria-label='OMDb API key']").Change("omdb-key");
        component.Find("button[title='Save integration settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(7, store.Settings.Sonarr.QualityProfileId);
            Assert.Equal(6, store.Settings.Radarr.QualityProfileId);
            Assert.Equal(["BE", "US"], store.Settings.Sources.Tvmaze.ScheduleCountries);
            Assert.Equal("trakt-client", store.Settings.Sources.Trakt.ClientId);
            Assert.Equal("omdb-key", store.Settings.Sources.Omdb.ApiKey);
        });
    }

    [Theory]
    [InlineData("Sonarr quality profile", "7")]
    [InlineData("Sonarr series type", "anime")]
    [InlineData("Sonarr monitor mode", "future")]
    [InlineData("Radarr quality profile", "6")]
    [InlineData("Radarr minimum availability", "announced")]
    public void SettingsPage_ChangedLibraryAppDropdownShowsUnsavedChanges(string label, string value)
    {
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore { Settings = ConfiguredLibraryApps(4, 5) });
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        component.WaitForAssertion(() => Assert.Contains("All changes saved", component.Find(".settings-dirty").TextContent));

        component.Find($"select[aria-label='{label}']").Change(value);

        Assert.Contains("Unsaved changes", component.Find(".settings-dirty").TextContent);
    }

    private static IntegrationSettings ConfiguredLibraryApps(int? sonarrProfile, int? radarrProfile) => new()
    {
        Sonarr = new SonarrIntegrationSettings
        {
            Enabled = true, BaseUrl = "http://sonarr.test/", ApiKey = "sonarr-key", RootFolderPath = "/series", QualityProfileId = sonarrProfile
        },
        Radarr = new RadarrIntegrationSettings
        {
            Enabled = true, BaseUrl = "http://radarr.test/", ApiKey = "radarr-key", RootFolderPath = "/movies", QualityProfileId = radarrProfile
        }
    };

    [Fact]
    public void SettingsPage_RendersClearSimklConnectionFlowAndRecommendedActivityInterval()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Simkl = new SimklSourceSettings
                    {
                        Enabled = true,
                        ClientId = "simkl-client-id",
                        ClientSecret = "simkl-client-secret"
                    }
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.Empty(component.FindAll("button[aria-label='Request SIMKL PIN']"));
            Assert.Contains("Connect SIMKL", component.Find("button[aria-label='Connect SIMKL']").TextContent);
            // The interval does nothing until the app syncs the library, so there is no field for it.
            Assert.Empty(component.FindAll("input[aria-label='SIMKL activity check interval minutes']"));
        });
    }

    [Fact]
    public void SettingsPage_GroupsProvidersByKindAndShowsAvailabilityStatus()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key"
                },
                Radarr = new RadarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://radarr.test/",
                    ApiKey = "radarr-key"
                },
                Sources = new SourceIntegrationSettings
                {
                    Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-token" },
                    Tvmaze = new TvmazeSourceSettings { Enabled = true, EnableScheduleDiscovery = true },
                    Trakt = new TraktSourceSettings { Enabled = true },
                    Watchmode = new WatchmodeSourceSettings
                    {
                        Enabled = true,
                        ApiKey = "watchmode-key",
                        EnableReleaseDiscovery = true,
                        EnableAvailabilityEnrichment = true
                    },
                    Omdb = new OmdbSourceSettings { Enabled = false },
                    Fanart = new FanartSourceSettings { Enabled = true },
                    TheTvdb = new TheTvdbSourceSettings { Enabled = false },
                    Wikimedia = new WikimediaSourceSettings { Enabled = true }
                }
            }
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.NotEmpty(component.FindAll("[aria-label='Library app integration status']"));
            Assert.NotEmpty(component.FindAll("[aria-label='Movie and series provider settings']"));
            Assert.NotEmpty(component.FindAll("[aria-label='Watch availability provider settings']"));
            Assert.NotEmpty(component.FindAll("[aria-label='Score provider settings']"));
            Assert.NotEmpty(component.FindAll("[aria-label='Artwork provider settings']"));

            var discovery = component.Find("[aria-label='Movie and series provider settings']").TextContent;
            Assert.Contains("TMDb: Configured", discovery);
            Assert.Contains("Trakt: Needs setup", discovery);
            Assert.DoesNotContain("Watchmode releases", discovery);

            var availability = component.Find("[aria-label='Watch availability provider settings']").TextContent;
            Assert.Contains("Watchmode availability: Configured", availability);
            Assert.Contains("Used only as a fallback for streaming availability", availability);

            var scores = component.Find("[aria-label='Score provider settings']").TextContent;
            Assert.Contains("OMDb: Disabled", scores);

            var artwork = component.Find("[aria-label='Artwork provider settings']").TextContent;
            Assert.Contains("Fanart.tv: Needs setup", artwork);
            Assert.Contains("Wikimedia: Configured", artwork);
        });
    }

    [Fact]
    public void SettingsPage_ConnectsSimklWithManualAuthorizedFallback()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Simkl = new SimklSourceSettings
                    {
                        Enabled = true,
                        ClientId = "simkl-client-id",
                        ClientSecret = "simkl-client-secret"
                    }
                }
            }
        };
        var simklClient = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(
                Success: true,
                UserCode: "ABCD-EFGH",
                VerificationUrl: "https://simkl.com/pin/",
                ExpiresInSeconds: 600,
                IntervalSeconds: 30),
            PinStatusResult = new SimklPinStatusResult(
                SimklPinStatus.Authorized,
                AccessToken: "simkl-access-token")
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(simklClient);

        var component = RenderSettings();

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Contains("ABCD-EFGH", component.Markup);
            Assert.Contains("https://simkl.com/pin/", component.Markup);
            Assert.Contains("Waiting for authorization", component.Markup);
            Assert.Equal("status", component.Find("[data-testid='simkl-auth-status']").GetAttribute("role"));
            Assert.Equal("polite", component.Find("[data-testid='simkl-auth-status']").GetAttribute("aria-live"));
            Assert.Null(component.Find("[data-testid='simkl-pin-panel']").GetAttribute("role"));
            Assert.Null(component.Find("[data-testid='simkl-pin-panel']").GetAttribute("aria-live"));
            Assert.Equal("status", component.Find("[data-testid='simkl-pin-status']").GetAttribute("role"));
            Assert.Equal("polite", component.Find("[data-testid='simkl-pin-status']").GetAttribute("aria-live"));
            Assert.Empty(component.Find("[data-testid='simkl-pin-status']").QuerySelectorAll("a,button"));
            Assert.Contains("this page will save the token automatically", component.Markup);
            Assert.Equal(1, simklClient.RequestPinCodeCallCount);
        });

        component.Find("button[aria-label='I authorized SIMKL - save token']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("simkl-access-token", store.Settings.Sources.Simkl.AccessToken);
            Assert.Equal(1, simklClient.CheckPinCodeCallCount);
            Assert.Equal("ABCD-EFGH", simklClient.LastCheckedUserCode);
        });
    }

    [Fact]
    public void SettingsPage_AutoPollsSimklAuthorizationAndSavesToken()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Simkl = new SimklSourceSettings
                    {
                        Enabled = true,
                        ClientId = "simkl-client-id",
                        ClientSecret = "simkl-client-secret"
                    }
                }
            }
        };
        var simklClient = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(
                Success: true,
                UserCode: "ABCD-EFGH",
                VerificationUrl: "https://simkl.com/pin/",
                ExpiresInSeconds: 10,
                IntervalSeconds: 1)
        };
        simklClient.PinStatusResults.Enqueue(new SimklPinStatusResult(
            SimklPinStatus.Authorized,
            AccessToken: "simkl-access-token"));
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(simklClient);

        var component = RenderSettings();

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("simkl-access-token", store.Settings.Sources.Simkl.AccessToken);
            Assert.Equal("ABCD-EFGH", simklClient.LastCheckedUserCode);
            Assert.True(simklClient.CheckPinCodeCallCount >= 1);
        }, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void SettingsPage_AutoPollsSimklAuthorizationAfterTransientFailure()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Simkl = new SimklSourceSettings
                    {
                        Enabled = true,
                        ClientId = "simkl-client-id",
                        ClientSecret = "simkl-client-secret"
                    }
                }
            }
        };
        var simklClient = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(
                Success: true,
                UserCode: "ABCD-EFGH",
                VerificationUrl: "https://simkl.com/pin/",
                ExpiresInSeconds: 10,
                IntervalSeconds: 1)
        };
        simklClient.PinStatusFailures.Enqueue(new TimeoutException("Temporary SIMKL timeout."));
        simklClient.PinStatusResults.Enqueue(new SimklPinStatusResult(
            SimklPinStatus.Authorized,
            AccessToken: "simkl-access-token"));
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(simklClient);

        var component = RenderSettings();

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("simkl-access-token", store.Settings.Sources.Simkl.AccessToken);
            Assert.True(simklClient.CheckPinCodeCallCount >= 2);
        }, TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task SettingsPage_StopsSimklPollingAfterTerminalFailure()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FakeIntegrationSettingsStore
        {
            Settings = new IntegrationSettings
            {
                Sources = new SourceIntegrationSettings
                {
                    Simkl = new SimklSourceSettings
                    {
                        Enabled = true,
                        ClientId = "simkl-client-id",
                        ClientSecret = "simkl-client-secret"
                    }
                }
            }
        };
        var simklClient = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(
                Success: true,
                UserCode: "ABCD-EFGH",
                VerificationUrl: "https://simkl.com/pin/",
                ExpiresInSeconds: 10,
                IntervalSeconds: 1),
            PinStatusResult = new SimklPinStatusResult(SimklPinStatus.Failed, Message: "PIN rejected.")
        };
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(simklClient);

        var component = RenderSettings();

        component.Find("button[aria-label='Connect SIMKL']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal(1, simklClient.CheckPinCodeCallCount);
            Assert.Contains("PIN rejected.", component.Markup);
            Assert.Empty(component.FindAll("[aria-label='SIMKL authorization code']"));
        }, TimeSpan.FromSeconds(3));

        await Task.Delay(TimeSpan.FromMilliseconds(1300), Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(1, simklClient.CheckPinCodeCallCount);
    }

    [Fact]
    public void SettingsPage_ViewSyncOverviewFailureDoesNotBreakSettings()
    {
        var store = new FakeIntegrationSettingsStore();
        _viewSyncService.GetOverviewException = new ArgumentOutOfRangeException("value", "View-sync schema initialization failed.");
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Settings", component.Markup);
            Assert.Contains("View sync", component.Markup);
        });
    }

    [Fact]
    public void SettingsPage_RendersViewSyncControlsAndSavesDeviceGroup()
    {
        var store = new FakeIntegrationSettingsStore();
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice(
                "device-a",
                "Office PC",
                SyncEnabled: false,
                GroupId: null,
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [],
            null);
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            Assert.NotEmpty(component.FindAll("[aria-label='View sync settings']"));
            Assert.Contains("View sync", component.Markup);
            Assert.Equal(
                "Office PC",
                component.Find("input[aria-label='This device name']").GetAttribute("value"));
            Assert.Contains("Living room", component.Find("select[aria-label='View sync group']").TextContent);
        });

        component.Find("input[aria-label='Sync viewing on this browser']").Change(true);
        component.Find("input[aria-label='This device name']").Change("Kitchen tablet");
        component.Find("select[aria-label='View sync group']").Change("group-a");
        component.Find("button[aria-label='Save view sync settings']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("device-a", _viewSyncService.LastSavedDeviceId);
            Assert.Equal("Kitchen tablet", _viewSyncService.LastSavedName);
            Assert.True(_viewSyncService.LastSavedEnabled);
            Assert.Equal("group-a", _viewSyncService.LastSavedGroupId);
        });
    }

    [Theory]
    [InlineData("simkl-id", "SIMKL: Configured")]     // the release calendar needs no access token
    [InlineData("", "SIMKL: Needs setup")]
    public void SettingsPage_SimklStatusFollowsWhatTheCalendarNeeds(string clientId, string expected)
    {
        var store = new FakeIntegrationSettingsStore();
        store.Settings.Sources.Simkl.Enabled = true;
        store.Settings.Sources.Simkl.ClientId = clientId;
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() => Assert.Contains(expected, component.Markup));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "group-a")]    // off and on again before saving keeps the group
    public void SettingsPage_SwitchingViewSyncOffInAGroupStopsIt(bool onAgain, string? group)
    {
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice("device-a", "Office PC", SyncEnabled: true, GroupId: "group-a",
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [],
            null);
        Services.AddSingleton<IIntegrationSettingsStore>(new FakeIntegrationSettingsStore());
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());
        var component = RenderSettings();
        component.WaitForAssertion(() => Assert.True(component.Find("input[aria-label='Sync viewing on this browser']").HasAttribute("checked")));

        component.Find("input[aria-label='Sync viewing on this browser']").Change(false);
        if (onAgain) component.Find("input[aria-label='Sync viewing on this browser']").Change(true);
        component.Find("button[aria-label='Save view sync settings']").Click();
        if (!onAgain)
        {
            // Saved as left: ticking again must not bring the old group back.
            component.WaitForAssertion(() => Assert.False(component.Find("input[aria-label='Sync viewing on this browser']").HasAttribute("checked")));
            component.Find("input[aria-label='Sync viewing on this browser']").Change(true);
            component.Find("button[aria-label='Save view sync settings']").Click();
            component.WaitForAssertion(() => Assert.True(_viewSyncService.LastSavedEnabled));
            Assert.Null(_viewSyncService.LastSavedGroupId);
            return;
        }


        component.WaitForAssertion(() => Assert.Equal("device-a", _viewSyncService.LastSavedDeviceId));
        Assert.Equal(onAgain, _viewSyncService.LastSavedEnabled);
        Assert.Equal(group, _viewSyncService.LastSavedGroupId);
    }

    [Fact]
    public void SettingsPage_AddsCurrentBrowserToSelectedGroupWithoutSeparateToggle()
    {
        var store = new FakeIntegrationSettingsStore();
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice(
                "device-a",
                "Office PC",
                SyncEnabled: false,
                GroupId: null,
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [],
            null);
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForElement("select[aria-label='View sync group']");
        component.Find("select[aria-label='View sync group']").Change("group-a");

        component.WaitForAssertion(() =>
            Assert.Contains("Add this browser", component.Find("button[aria-label='Add this browser to view sync']").TextContent));

        component.Find("button[aria-label='Add this browser to view sync']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.True(_viewSyncService.LastSavedEnabled);
            Assert.Equal("group-a", _viewSyncService.LastSavedGroupId);
        });
    }

    [Fact]
    public void SettingsPage_CreatesViewSyncGroupAndUngroupsDevice()
    {
        var store = new FakeIntegrationSettingsStore();
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice(
                "device-a",
                "Office PC",
                SyncEnabled: true,
                "group-a",
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [new ViewSyncDevice("device-a", "Office PC", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:00:00Z"))],
            new ViewSyncGroupState(
                "group-a",
                "series",
                "/series?week=2026-05-04&day=2026-05-05",
                2,
                DateTimeOffset.Parse("2026-05-10T10:05:00Z"),
                "device-a",
                "Office PC"));
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForElement("input[aria-label='New view sync group name']");
        component.WaitForAssertion(() =>
        {
            var devices = component.Find("[aria-label='Devices in Living room']");
            Assert.Contains("Office PC", devices.TextContent);
            Assert.Contains("me", devices.TextContent);
            Assert.NotEmpty(component.FindAll("[data-testid='view-sync-me-badge']"));
        });
        component.Find("input[aria-label='New view sync group name']").Change("Bedroom");
        component.Find("button[aria-label='Create group for view sync']").Click();
        component.Find("button[aria-label='Ungroup this device']").Click();

        component.WaitForAssertion(() =>
        {
            Assert.Equal("Bedroom", _viewSyncService.CreatedGroupName);
            Assert.Equal("device-a", _viewSyncService.UngroupedDeviceId);
        });
    }

    [Fact]
    public void SettingsPage_ShowsLatestViewSyncUrlForEachCalendarRoute()
    {
        var store = new FakeIntegrationSettingsStore();
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice(
                "device-a",
                "Office PC",
                SyncEnabled: true,
                "group-a",
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [new ViewSyncDevice("device-a", "Office PC", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:00:00Z"))],
            new ViewSyncGroupState(
                "group-a",
                "series",
                "/series?week=2026-05-04&day=2026-05-05",
                3,
                DateTimeOffset.Parse("2026-05-10T10:05:00Z"),
                "device-a",
                "Office PC"),
            [
                new ViewSyncGroupState(
                    "group-a",
                    "all",
                    "/?week=2026-05-04&day=2026-05-04",
                    1,
                    DateTimeOffset.Parse("2026-05-10T10:01:00Z"),
                    "device-b",
                    "Tablet"),
                new ViewSyncGroupState(
                    "group-a",
                    "movies",
                    "/movies?week=2026-05-11&day=2026-05-12",
                    2,
                    DateTimeOffset.Parse("2026-05-10T10:03:00Z"),
                    "device-c",
                    "TV"),
                new ViewSyncGroupState(
                    "group-a",
                    "series",
                    "/series?week=2026-05-04&day=2026-05-05",
                    3,
                    DateTimeOffset.Parse("2026-05-10T10:05:00Z"),
                    "device-a",
                    "Office PC")
            ]);
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var routes = component.Find("[aria-label='Latest synced calendar routes']");
            Assert.Contains("All", routes.TextContent);
            Assert.Contains("Week of 4 May, no filters", routes.TextContent);
            Assert.Contains("Movies", routes.TextContent);
            Assert.Contains("Week of 11 May, no filters", routes.TextContent);
            Assert.Contains("Series", routes.TextContent);
            Assert.DoesNotContain("?week=", routes.TextContent);
        });
    }

    [Fact]
    public void SettingsPage_GroupsViewSyncDevicesAndUrlsByGroup()
    {
        var store = new FakeIntegrationSettingsStore();
        var livingRoom = new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"));
        var bedroom = new ViewSyncGroup("group-b", "Bedroom", DateTimeOffset.Parse("2026-05-10T09:30:00Z"));
        var currentDevice = new ViewSyncDevice("device-a", "Office PC", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:00:00Z"));
        _viewSyncService.Overview = new ViewSyncOverview(
            currentDevice,
            [livingRoom, bedroom],
            [currentDevice],
            null,
            [],
            [
                new ViewSyncGroupOverview(
                    livingRoom,
                    [
                        currentDevice,
                        new ViewSyncDevice("device-b", "Kitchen tablet", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:02:00Z"))
                    ],
                    [
                        new ViewSyncGroupState(
                            "group-a",
                            "all",
                            "/?week=2026-05-04&day=2026-05-04",
                            1,
                            DateTimeOffset.Parse("2026-05-10T10:01:00Z"),
                            "device-b",
                            "Kitchen tablet"),
                        new ViewSyncGroupState(
                            "group-a",
                            "series",
                            "/series?week=2026-05-04&day=2026-05-05",
                            2,
                            DateTimeOffset.Parse("2026-05-10T10:03:00Z"),
                            "device-a",
                            "Office PC")
                    ]),
                new ViewSyncGroupOverview(
                    bedroom,
                    [new ViewSyncDevice("device-c", "Bedroom TV", true, "group-b", DateTimeOffset.Parse("2026-05-10T10:04:00Z"))],
                    [
                        new ViewSyncGroupState(
                            "group-b",
                            "movies",
                            "/movies?week=2026-05-11&day=2026-05-12",
                            1,
                            DateTimeOffset.Parse("2026-05-10T10:05:00Z"),
                            "device-c",
                            "Bedroom TV")
                    ])
            ]);
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<IArrIntegrationService>(new FakeArrIntegrationService());
        Services.AddSingleton<ISimklClient>(new FakeSimklClient());

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var groups = component.Find("[aria-label='View sync groups']");
            var livingRoomCard = component.Find("[aria-label='View sync group Living room']");
            var bedroomCard = component.Find("[aria-label='View sync group Bedroom']");
            Assert.Contains("Living room", groups.TextContent);
            Assert.Contains("Office PC", livingRoomCard.TextContent);
            Assert.Contains("me", livingRoomCard.TextContent);
            Assert.Contains("Kitchen tablet", livingRoomCard.TextContent);
            Assert.Contains("Week of 4 May, no filters", livingRoomCard.TextContent);
            Assert.DoesNotContain("?week=", groups.TextContent);
            Assert.Contains("Bedroom", groups.TextContent);
            Assert.Contains("Bedroom TV", bedroomCard.TextContent);
            Assert.Contains("Week of 11 May, no filters", bedroomCard.TextContent);
            Assert.DoesNotContain("Kitchen tablet", bedroomCard.TextContent);
        });
    }

    [Theory]
    [InlineData("movies", "/movies?week=2026-08-10&day=2026-08-10&movieLang=en,nl&movieRuntimeMin=45",
        "Week of 10 Aug · language EN, NL · runtime from 45 min")]
    [InlineData("series", "/series?week=2026-08-10&seriesLang=nl&utm_source=mail",
        "Week of 10 Aug · language NL")]
    [InlineData("all", "/?week=2026-08-10&seriesLang=all&movieLang=fr&movieRuntimeMin=0",
        "Week of 10 Aug · Movie language FR")]
    [InlineData("all", "/", "Current week, no filters")]
    [InlineData("all", "/?week=invalid", "Current week, no filters")]
    [InlineData("all", "/?week=2026-08-03&week=2026-08-10", "Week of 10 Aug, no filters")]
    [InlineData("all", "http://[", "This view cannot be read")]
    [InlineData("all", "//other.example/movies", "This view cannot be read")]
    [InlineData("movies", "https://other.example/movies?movieLang=fr", "This view cannot be read")]
    public void SettingsPage_DescribesASyncedViewInsteadOfItsAddress(string route, string url, string expected)
    {
        _viewSyncService.Overview = new ViewSyncOverview(
            new ViewSyncDevice("device-a", "Office PC", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [new ViewSyncGroup("group-a", "Living room", DateTimeOffset.Parse("2026-05-10T09:00:00Z"))],
            [new ViewSyncDevice("device-a", "Office PC", true, "group-a", DateTimeOffset.Parse("2026-05-10T10:00:00Z"))],
            null,
            [new ViewSyncGroupState("group-a", route, url, 1, DateTimeOffset.Parse("2026-05-10T10:01:00Z"), "device-a", "Office PC")]);
        UseSettingsFakes();

        var component = RenderSettings();

        component.WaitForAssertion(() =>
        {
            var line = Assert.Single(component.FindAll(".view-sync-route-row span:not(.muted)"));
            Assert.Equal(expected, line.TextContent);
            Assert.Contains("Groups and synced views", component.Markup);
            Assert.Contains("By Office PC", component.Markup);
        });
    }

    private sealed class FakeIntegrationSettingsStore : IIntegrationSettingsStore
    {
        private long _revision;
        public IntegrationSettings Settings { get; set; } = new();
        public bool FailSave { get; set; }
        public bool FailRead { get; set; }

        /// <summary>The next save fails at the commit and nothing is stored. The store cannot tell, so it counts a new revision.</summary>
        public bool RollBackNextSave { get; set; }

        /// <summary>The next save is stored, but the page gets an error, as when the connection breaks at the commit.</summary>
        public bool LoseNextAnswer { get; set; }

        /// <summary>Another page saves just before each of the next saves of this page.</summary>
        public Queue<Action<IntegrationSettings>> ChangesJustBeforeASave { get; } = new();

        /// <summary>What was stored, in order.</summary>
        public List<(string SonarrTag, string SimklToken)> Saves { get; } = [];

        /// <summary>Holds every save until it is completed.</summary>
        public TaskCompletionSource? SaveGate { get; set; }

        /// <summary>Holds every read until it is completed.</summary>
        public TaskCompletionSource? ReadGate { get; set; }

        // Like the database-backed store, hand out independent copies so unsaved page edits are not "persisted".
        public async Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            if (ReadGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            if (FailRead) throw new IOException("Settings database is unavailable.");
            var settings = Clone(Settings);
            settings.Revision = _revision;
            return settings;
        }

        // Like the database-backed store, refuse settings that were read before the last save.
        public async Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
        {
            if (SaveGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (ChangesJustBeforeASave.TryDequeue(out var change))
            {
                change(Settings);
                _revision++;
            }

            if (settings.Revision != _revision)
            {
                throw new SettingsChangedException();
            }

            if (FailSave)
            {
                throw new IOException("Settings database is unavailable.");
            }

            var revision = ++_revision;
            if (RollBackNextSave)
            {
                RollBackNextSave = false;
                throw new IOException("The commit failed.");
            }

            Settings = Clone(settings);
            Saves.Add((settings.Sonarr.TagOnAdd, settings.Sources.Simkl.AccessToken));
            if (LoseNextAnswer)
            {
                LoseNextAnswer = false;
                throw new IOException("The connection was lost.");
            }

            settings.Revision = revision;
        }

        public async Task ChangeElsewhereAsync(Action<IntegrationSettings> change)
        {
            var settings = await GetAsync();
            change(settings);
            await SaveAsync(settings);
        }

        private static IntegrationSettings Clone(IntegrationSettings settings)
        {
            return JsonSerializer.Deserialize<IntegrationSettings>(JsonSerializer.Serialize(settings))!;
        }
    }

    private sealed class ThrowingIntegrationSettingsStore : IIntegrationSettingsStore
    {
        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            throw new IOException("Settings database is unavailable.");
        }

        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
        {
            throw new IOException("Settings database is unavailable.");
        }
    }

    private sealed class FakeArrIntegrationService : IArrIntegrationService
    {
        public Task<ArrAddResult> AddAsync(PremiereItem item, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ArrAddResult(true, false, ArrIntegrationTarget.Radarr, item.Title, "Added."));
        }

        public string? LastSonarrApiKey { get; private set; }

        /// <summary>Holds the answer of Sonarr until it is completed.</summary>
        public TaskCompletionSource? SonarrGate { get; set; }

        /// <summary>A connection that breaks when it is cancelled gives its own error instead of a cancellation.</summary>
        public bool BreakWhenCancelled { get; set; }
        public int SonarrCallCount { get; private set; }

        public async Task<ArrConnectionOptions> GetSonarrOptionsAsync(
            SonarrIntegrationSettings settings,
            CancellationToken cancellationToken = default)
        {
            LastSonarrApiKey = settings.ApiKey;
            SonarrCallCount++;
            if (SonarrGate is { } gate)
            {
                try
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (BreakWhenCancelled)
                {
                    throw new HttpRequestException("The connection was closed.");
                }
            }

            return new ArrConnectionOptions(
                [new ArrRootFolder(1, "/series", 1000)],
                [new ArrOption(4, "HD-1080p"), new ArrOption(7, "HD-720p")]);
        }

        public Task<ArrConnectionOptions> GetRadarrOptionsAsync(
            RadarrIntegrationSettings settings,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ArrConnectionOptions(
                [new ArrRootFolder(2, "/movies", 2000)],
                [new ArrOption(5, "Ultra-HD"), new ArrOption(6, "HD-1080p")]));
        }
    }

    private sealed class FakeSimklClient : ISimklClient
    {
        public SimklPinCodeResult PinCodeResult { get; set; } = new(
            Success: false,
            Error: "PIN exchange is not configured for this test.");

        public SimklPinStatusResult PinStatusResult { get; set; } = new(SimklPinStatus.Pending);
        public Queue<SimklPinStatusResult> PinStatusResults { get; } = new();
        public Queue<Exception> PinStatusFailures { get; } = new();

        public int RequestPinCodeCallCount { get; private set; }
        public int CheckPinCodeCallCount { get; private set; }
        public string? LastCheckedUserCode { get; private set; }

        public List<string> UsedClientIds { get; } = [];

        /// <summary>Holds the first request for a code, or the first check of it, until it is completed.</summary>
        public TaskCompletionSource<SimklPinCodeResult>? PinCodeGate { get; set; }
        public TaskCompletionSource<SimklPinStatusResult>? FirstCheck { get; set; }

        public Task<SimklPinCodeResult> RequestPinCodeAsync(string clientId, CancellationToken cancellationToken)
        {
            RequestPinCodeCallCount++;
            UsedClientIds.Add(clientId);
            return PinCodeGate?.Task ?? Task.FromResult(PinCodeResult);
        }

        public Task<SimklPinStatusResult> CheckPinCodeAsync(string userCode, string clientId, CancellationToken cancellationToken)
        {
            CheckPinCodeCallCount++;
            LastCheckedUserCode = userCode;
            UsedClientIds.Add(clientId);
            if (CheckPinCodeCallCount == 1 && FirstCheck is not null)
            {
                return FirstCheck.Task.WaitAsync(cancellationToken);
            }

            if (PinStatusFailures.Count > 0)
            {
                throw PinStatusFailures.Dequeue();
            }

            return Task.FromResult(PinStatusResults.Count > 0
                ? PinStatusResults.Dequeue()
                : PinStatusResult);
        }

        public Task<IReadOnlyList<SimklCalendarItem>> GetCalendarAsync(
            DateOnly start,
            DateOnly end,
            CancellationToken cancellationToken,
            bool forceRefresh = false)
        {
            return Task.FromResult<IReadOnlyList<SimklCalendarItem>>([]);
        }
    }

    private sealed class FakeViewSyncService : IViewSyncService
    {
        public event EventHandler<ViewSyncStateChangedEventArgs>? StateChanged
        {
            add { }
            remove { }
        }

        public ViewSyncOverview Overview { get; set; } = new(
            new ViewSyncDevice(
                "device-a",
                "This browser",
                SyncEnabled: false,
                GroupId: null,
                DateTimeOffset.Parse("2026-05-10T10:00:00Z")),
            [],
            [],
            null);

        public string? LastSavedDeviceId { get; private set; }
        public string? LastSavedName { get; private set; }
        public bool LastSavedEnabled { get; private set; }
        public string? LastSavedGroupId { get; private set; }
        public string? CreatedGroupName { get; private set; }
        public string? UngroupedDeviceId { get; private set; }
        public Exception? GetOverviewException { get; set; }
        public Exception? SaveDeviceException { get; set; }

        public Task<ViewSyncOverview> GetOverviewAsync(string deviceId, CancellationToken cancellationToken)
        {
            if (GetOverviewException is not null)
            {
                throw GetOverviewException;
            }

            return Task.FromResult(Overview);
        }

        public Task<ViewSyncOverview> SaveDeviceAsync(
            string deviceId,
            string displayName,
            bool syncEnabled,
            string? groupId,
            CancellationToken cancellationToken)
        {
            if (SaveDeviceException is not null)
            {
                throw SaveDeviceException;
            }

            LastSavedDeviceId = deviceId;
            LastSavedName = displayName;
            LastSavedEnabled = syncEnabled;
            LastSavedGroupId = groupId;
            Overview = Overview with
            {
                Device = new ViewSyncDevice(
                    deviceId,
                    displayName,
                    syncEnabled && !string.IsNullOrWhiteSpace(groupId),
                    groupId,
                    DateTimeOffset.Parse("2026-05-10T10:00:00Z"))
            };
            return Task.FromResult(Overview);
        }

        public Task<ViewSyncGroup> CreateGroupAsync(string name, CancellationToken cancellationToken)
        {
            CreatedGroupName = name;
            var group = new ViewSyncGroup("group-created", name, DateTimeOffset.Parse("2026-05-10T11:00:00Z"));
            Overview = Overview with { Groups = [.. Overview.Groups, group] };
            return Task.FromResult(group);
        }

        public Task<ViewSyncOverview> UngroupDeviceAsync(string deviceId, CancellationToken cancellationToken)
        {
            UngroupedDeviceId = deviceId;
            Overview = Overview with
            {
                Device = Overview.Device with { SyncEnabled = false, GroupId = null },
                GroupDevices = []
            };
            return Task.FromResult(Overview);
        }

        public Task<ViewSyncPublishResult> PublishUrlAsync(string deviceId, string relativeUrl, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ViewSyncPublishResult(false, Overview.GroupState));
        }

        public Task<ViewSyncGroupState?> GetLatestStateForDeviceAsync(string deviceId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Overview.GroupState);
        }

        public Task<ViewSyncGroupState?> GetLatestStateForDeviceAsync(
            string deviceId,
            string? routeKey,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(routeKey is null
                || string.Equals(Overview.GroupState?.RouteKey, routeKey, StringComparison.OrdinalIgnoreCase)
                    ? Overview.GroupState
                    : null);
        }
    }

    private sealed class InMemoryAppStateStore : IAppStateStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public bool FailGroups { get; set; }

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken)
        {
            _values.TryGetValue(key, out var value);
            return Task.FromResult(value);
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            if (FailGroups) throw new IOException("The calendar state is unavailable.");
            IReadOnlyDictionary<string, string> values = _values
                .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            return Task.FromResult(values);
        }
    }

    private sealed class FakeProviderCacheStateStore : IProviderCacheStateStore
    {
        public List<ProviderCacheState> States { get; } =
        [
            new ProviderCacheState(
                "calendar",
                ProviderCacheScope.Week,
                "20260525:default",
                DateTimeOffset.Parse("2026-05-31T10:00:00Z"),
                null,
                null,
                2,
                null)
        ];

        public Task<ProviderCacheState?> GetAsync(string provider, ProviderCacheScope scope, string key, CancellationToken cancellationToken)
        {
            return Task.FromResult(States.LastOrDefault(state =>
                string.Equals(state.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && state.Scope == scope
                && string.Equals(state.Key, key, StringComparison.Ordinal)));
        }

        public Task SaveAsync(ProviderCacheState state, CancellationToken cancellationToken)
        {
            States.Add(state);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ProviderCacheState>> GetRecentAsync(int take, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ProviderCacheState>>(States.Take(take).ToArray());
        }

        public Task<IReadOnlyList<ProviderCacheState>> GetByProviderAsync(string provider, int take, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ProviderCacheState>>(
                States
                    .Where(state => string.Equals(state.Provider, provider, StringComparison.OrdinalIgnoreCase))
                    .Take(take)
                    .ToArray());
        }
    }

    private sealed class FakeOmdbCacheStore : IOmdbCacheStore
    {
        public Task<OmdbCacheEntry?> GetAsync(string imdbId, CancellationToken cancellationToken)
        {
            return Task.FromResult<OmdbCacheEntry?>(null);
        }

        public Task SetAsync(string imdbId, OmdbItem item, DateTimeOffset cachedAtUtc, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<OmdbProviderCacheState> GetProviderStateAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new OmdbProviderCacheState(null, null, null));
        }

        public Task MarkRateLimitedAsync(DateTimeOffset untilUtc, string error, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task MarkFailureAsync(string error, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeImdbRatingsStore : IImdbRatingsStore
    {
        public ImdbDatasetState State { get; set; } = new(null, 0, null);
        public Exception? Failure { get; set; }

        public Task<ImdbRatingRecord?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken)
        {
            return Task.FromResult<ImdbRatingRecord?>(null);
        }

        public Task ReplaceAllAsync(IEnumerable<ImdbRatingRecord> ratings, DateTimeOffset importedAtUtc, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<ImdbDatasetState> GetStateAsync(CancellationToken cancellationToken)
        {
            return Failure is null ? Task.FromResult(State) : Task.FromException<ImdbDatasetState>(Failure);
        }

        public Task SaveStateAsync(ImdbDatasetState state, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOmdbClient : IOmdbClient
    {
        public Task<OmdbItem?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            return Task.FromResult<OmdbItem?>(null);
        }
    }

    private sealed class FakeRottenTomatoesClient : IRottenTomatoesClient
    {
        public Task<RottenTomatoesScores> GetScoresAsync(PremiereMediaType mediaType, string title, int? year, string? wikidataId, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            return Task.FromResult(RottenTomatoesScores.Empty);
        }
    }

    private sealed class FakeCalendarCache : ICalendarCache
    {
        private IReadOnlyList<PremiereItem> _items =
        [
            new PremiereItem
            {
                CanonicalId = "movie:1",
                Type = PremiereItemType.MovieFirstRelease,
                MediaType = PremiereMediaType.Movie,
                TmdbId = 1,
                Title = "Cached Movie",
                PremiereDate = new DateOnly(2026, 5, 25)
            }
        ];

        public Task<IReadOnlyList<PremiereItem>?> GetWeekAsync(DateOnly start, DateOnly end, string cacheKey, CancellationToken cancellationToken, bool allowExpired = false)
        {
            return Task.FromResult<IReadOnlyList<PremiereItem>?>(_items);
        }

        public Task SetWeekAsync(DateOnly start, DateOnly end, string cacheKey, IReadOnlyList<PremiereItem> items, CancellationToken cancellationToken)
        {
            _items = items;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTmdbClient : ITmdbClient
    {
        public Task<IReadOnlyList<TmdbTvDiscoverItem>> DiscoverTvAsync(DateOnly start, DateOnly end, TmdbDiscoverFilters filters, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbTvDiscoverItem>>([]);
        public async IAsyncEnumerable<TmdbDiscoverBatch<TmdbTvDiscoverItem>> StreamDiscoverTvAsync(DateOnly start, DateOnly end, TmdbDiscoverFilters filters, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken, bool forceRefresh = false)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<TmdbTvDiscoverItem>> DiscoverTvByNetworksAsync(DateOnly start, DateOnly end, IReadOnlyList<int> networkIds, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbTvDiscoverItem>>([]);
        public Task<IReadOnlyList<TmdbMovieDiscoverItem>> DiscoverMoviesAsync(DateOnly start, DateOnly end, TmdbDiscoverFilters filters, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbMovieDiscoverItem>>([]);
        public async IAsyncEnumerable<TmdbDiscoverBatch<TmdbMovieDiscoverItem>> StreamDiscoverMoviesAsync(DateOnly start, DateOnly end, TmdbDiscoverFilters filters, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken, bool forceRefresh = false)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<TmdbDetailsWithExtras?> GetTvDetailsAsync(int id, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<TmdbDetailsWithExtras?>(null);
        public Task<TmdbDetailsWithExtras?> GetMovieDetailsAsync(int id, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<TmdbDetailsWithExtras?>(null);
        public Task<int?> FindTmdbIdByExternalIdAsync(PremiereMediaType mediaType, string externalId, string externalSource, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<int?>(null);
        public Task<IReadOnlyList<TmdbTitleSearchResult>> SearchTitlesAsync(PremiereMediaType mediaType, string query, int? year, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbTitleSearchResult>>([]);
        public Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(PremiereMediaType mediaType, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbGenre>>([]);
        public Task<IReadOnlyList<TmdbConfigurationLanguage>> GetLanguagesAsync(CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbConfigurationLanguage>>([]);
        public Task<IReadOnlyList<TmdbConfigurationCountry>> GetCountriesAsync(CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbConfigurationCountry>>([]);
        public Task<IReadOnlyList<TmdbWatchProvider>> GetWatchProvidersAsync(PremiereMediaType mediaType, string region, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbWatchProvider>>([]);
        public Task<TmdbCertificationResponse?> GetCertificationsAsync(PremiereMediaType mediaType, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<TmdbCertificationResponse?>(null);
        public Task<IReadOnlyList<TmdbKeyword>> SearchKeywordsAsync(string query, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbKeyword>>([]);
        public Task<IReadOnlyList<TmdbChangedItem>> GetChangedMovieIdsAsync(DateOnly start, DateOnly end, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbChangedItem>>([]);
        public Task<IReadOnlyList<TmdbChangedItem>> GetChangedTvIdsAsync(DateOnly start, DateOnly end, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<IReadOnlyList<TmdbChangedItem>>([]);
    }

    private sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public FakeWebHostEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = root;
            ContentRootFileProvider = new PhysicalFileProvider(root);
            WebRootFileProvider = new PhysicalFileProvider(root);
        }

        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "PremiereCalendar.Tests";
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
        private string _contentRootPath = "";
        public Action? BeforeContentRoot { get; init; }
        public string ContentRootPath
        {
            get { BeforeContentRoot?.Invoke(); return _contentRootPath; }
            set => _contentRootPath = value;
        }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
