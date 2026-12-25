using Microsoft.Extensions.Configuration;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class IntegrationSettingsStoreTests : IDisposable
{
    private readonly PostgresTestDatabase _database = PostgresTestDatabase.Create();

    [Fact]
    public async Task SaveAsync_RefusesSettingsThatWereReadBeforeTheLastSave()
    {
        var store = new IntegrationSettingsStore(_database.Options);
        var token = TestContext.Current.CancellationToken;
        var first = await store.GetAsync(token);
        var second = await store.GetAsync(token);
        first.Sonarr.TagOnAdd = "first";
        await store.SaveAsync(first, token);

        second.Sonarr.TagOnAdd = "second";
        await Assert.ThrowsAsync<SettingsChangedException>(() => store.SaveAsync(second, token));
        Assert.Equal("first", (await store.GetAsync(token)).Sonarr.TagOnAdd);
        Assert.Equal("first", (await new IntegrationSettingsStore(_database.Options).GetAsync(token)).Sonarr.TagOnAdd);

        // A saved copy can be saved again, and a fresh read can always be saved.
        first.Sonarr.TagOnAdd = "again";
        await store.SaveAsync(first, token);
        await store.SaveAsync(await store.GetAsync(token), token);
        Assert.Equal("again", (await store.GetAsync(token)).Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task SaveAsync_LetsOneOfManySimultaneousSavesThrough()
    {
        var store = new IntegrationSettingsStore(_database.Options);
        var token = TestContext.Current.CancellationToken;
        var copies = await Task.WhenAll(Enumerable.Range(0, 10).Select(async number =>
        {
            var settings = await store.GetAsync(token);
            settings.Sonarr.TagOnAdd = $"tag-{number}";
            return settings;
        }));

        var saved = await Task.WhenAll(copies.Select(async settings =>
        {
            try { await store.SaveAsync(settings, token); return settings.Sonarr.TagOnAdd; }
            catch (SettingsChangedException) { return null; }
        }));

        Assert.Equal((await store.GetAsync(token)).Sonarr.TagOnAdd, Assert.Single(saved, tag => tag is not null));
    }

    [Fact]
    public async Task APastedKeyWithALineBreakIsStoredAndReadWithoutIt()
    {
        var store = new IntegrationSettingsStore(_database.Options);
        var token = TestContext.Current.CancellationToken;
        var settings = await store.GetAsync(token);
        settings.Sources.Tmdb.BearerToken = "abc\r\ndef";
        settings.Sources.Trakt.ClientId = "tra\nkt";
        settings.Sources.Simkl.AccessToken = "sim\r\n  kl";
        settings.Sources.TheTvdb.ApiKey = "tv\ndb";
        settings.Sonarr.ApiKey = "son\narr";
        await store.SaveAsync(settings, token);

        var read = await new IntegrationSettingsStore(_database.Options).GetAsync(token);

        Assert.Equal(["abcdef", "trakt", "simkl", "tvdb", "sonarr"], new[] { read.Sources.Tmdb.BearerToken,
            read.Sources.Trakt.ClientId, read.Sources.Simkl.AccessToken, read.Sources.TheTvdb.ApiKey, read.Sonarr.ApiKey });
        // A value that an older version stored with its line break.
        await using var connection = DatabaseConnectionFactory.Create(_database.Options.Value);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE AppParameters SET Value = 'old' || chr(10) || 'row' WHERE Key = 'Sources.Omdb.ApiKey'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        Assert.Equal("oldrow", (await new IntegrationSettingsStore(_database.Options).GetAsync(token)).Sources.Omdb.ApiKey);
    }

    [Fact]
    public async Task APastedKeyWithInvisibleCharactersIsStoredWithoutThem()
    {
        var store = new IntegrationSettingsStore(_database.Options);
        var token = TestContext.Current.CancellationToken;
        var settings = await store.GetAsync(token);
        settings.Sources.Tmdb.BearerToken = "\uFEFFabc\u200Bdef";
        settings.Radarr.ApiKey = "rad\u2060arr\u200D";
        await store.SaveAsync(settings, token);

        var read = await new IntegrationSettingsStore(_database.Options).GetAsync(token);

        Assert.Equal(["abcdef", "radarr"], new[] { read.Sources.Tmdb.BearerToken, read.Radarr.ApiKey });
    }

    [Fact]
    public async Task ASavedFormMatchesWhatTheStoreReturns()
    {
        // Otherwise the Settings page would name parts as changed that nobody changed.
        var store = new IntegrationSettingsStore(_database.Options);
        var token = TestContext.Current.CancellationToken;
        var form = new PremiereCalendar.Components.Pages.SettingsForm(await store.GetAsync(token));
        form.Values.Sonarr.BaseUrl = " http://sonarr.test ";
        form.Values.Radarr.TagOnAdd = "";
        form.TvmazeScheduleCountries = "us, be, us";
        form.WatchmodeRegions = "";
        form.TypeSecret(PremiereCalendar.Components.Pages.SecretField.OmdbApiKey, " key ");
        var save = form.BeginSave();
        await store.SaveAsync(save.Values, token);
        form.CompleteSave(save);

        Assert.False(form.HasUnsavedChanges);
        var next = SaveWithAChangeInEveryPart(form);
        Assert.Empty(form.ChangedElsewhere(await store.GetAsync(token), next));
        Assert.Empty(form.ChangedElsewhere(await new IntegrationSettingsStore(_database.Options).GetAsync(token), next));
    }

    // A part that already holds what the page saves is never named, so only a changed part shows whether the comparison is right.
    private static PremiereCalendar.Components.Pages.SettingsForm.PendingSave SaveWithAChangeInEveryPart(PremiereCalendar.Components.Pages.SettingsForm form)
    {
        var sources = form.Values.Sources;
        form.Values.Sonarr.TagOnAdd += "changed";
        form.Values.Radarr.TagOnAdd += "changed";
        sources.Tvmaze.Enabled = !sources.Tvmaze.Enabled;
        sources.Watchmode.Enabled = !sources.Watchmode.Enabled;
        sources.Simkl.Enabled = !sources.Simkl.Enabled;
        form.TypeSecret(PremiereCalendar.Components.Pages.SecretField.OmdbApiKey, "changed");
        return form.BeginSave();
    }

    [Fact]
    public void ASaveWithoutChangesIsNotAChangeForAnotherPage()
    {
        // Saving writes down defaults and the usual spelling. The other page must not ask what to keep for that.
        var stored = new IntegrationSettings();
        stored.Sonarr.TagOnAdd = " import ";
        stored.Sources.Tvmaze.ScheduleCountries = ["us", "US", " be"];
        stored.Sources.Watchmode.EnableReleaseDiscovery = true;
        stored.Sources.Simkl.MinimumActivityCheckMinutes = null;
        var other = new PremiereCalendar.Components.Pages.SettingsForm(stored);

        var saved = new PremiereCalendar.Components.Pages.SettingsForm(stored).BeginSave().Values;
        Assert.Empty(other.ChangedElsewhere(saved, SaveWithAChangeInEveryPart(other)));
    }

    [Fact]
    public async Task IntegrationSettingsStore_RoundTripsIntegrationParameters()
    {
        var store = new IntegrationSettingsStore(_database.Options);

        var settings = new IntegrationSettings
        {
            Sonarr = new SonarrIntegrationSettings
            {
                Enabled = true,
                BaseUrl = "http://sonarr.local:8989/",
                ApiKey = "sonarr-key",
                RootFolderPath = "/series",
                QualityProfileId = 4,
                SeriesType = "standard",
                Monitor = "future",
                SeasonFolder = true,
                SearchOnAdd = false,
                TagOnAdd = "series-import"
            },
            Radarr = new RadarrIntegrationSettings
            {
                Enabled = true,
                BaseUrl = "http://radarr.local:7878/",
                ApiKey = "radarr-key",
                RootFolderPath = "/movies",
                QualityProfileId = 5,
                MinimumAvailability = "released",
                Monitored = true,
                SearchOnAdd = true,
                TagOnAdd = "movie-import"
            },
            Sources = new SourceIntegrationSettings
            {
                Tmdb = new TmdbSourceSettings { BearerToken = "tmdb-token" },
                Tvmaze = new TvmazeSourceSettings
                {
                    Enabled = true,
                    EnableScheduleDiscovery = true,
                    ScheduleCountries = ["be", "US", "be"]
                },
                Trakt = new TraktSourceSettings
                {
                    Enabled = true,
                    ClientId = "trakt-client"
                },
                Omdb = new OmdbSourceSettings
                {
                    Enabled = true,
                    ApiKey = "omdb-key"
                },
                Fanart = new FanartSourceSettings
                {
                    Enabled = true,
                    ApiKey = "fanart-key"
                },
                TheTvdb = new TheTvdbSourceSettings
                {
                    Enabled = true,
                    ApiKey = "tvdb-key"
                },
                Wikimedia = new WikimediaSourceSettings { Enabled = false },
                Watchmode = new WatchmodeSourceSettings
                {
                    Enabled = true,
                    ApiKey = "watchmode-key",
                    Regions = ["be", "NL", "be"],
                    EnableReleaseDiscovery = true,
                    EnableAvailabilityEnrichment = false,
                    CacheHours = 8
                },
                Simkl = new SimklSourceSettings
                {
                    Enabled = true,
                    ClientId = "simkl-client",
                    ClientSecret = "simkl-secret",
                    AccessToken = "simkl-token",
                    MinimumActivityCheckMinutes = 30
                }
            }
        };

        await store.SaveAsync(settings, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(TestContext.Current.CancellationToken);

        Assert.True(loaded.Sonarr.Enabled);
        Assert.Equal("http://sonarr.local:8989/", loaded.Sonarr.BaseUrl);
        Assert.Equal("sonarr-key", loaded.Sonarr.ApiKey);
        Assert.Equal("/series", loaded.Sonarr.RootFolderPath);
        Assert.Equal(4, loaded.Sonarr.QualityProfileId);
        Assert.Equal("future", loaded.Sonarr.Monitor);
        Assert.False(loaded.Sonarr.SearchOnAdd);
        Assert.Equal("series-import", loaded.Sonarr.TagOnAdd);

        Assert.True(loaded.Radarr.Enabled);
        Assert.Equal("http://radarr.local:7878/", loaded.Radarr.BaseUrl);
        Assert.Equal("radarr-key", loaded.Radarr.ApiKey);
        Assert.Equal("/movies", loaded.Radarr.RootFolderPath);
        Assert.Equal(5, loaded.Radarr.QualityProfileId);
        Assert.Equal("movie-import", loaded.Radarr.TagOnAdd);
        Assert.Equal("tmdb-token", loaded.Sources.Tmdb.BearerToken);
        Assert.Equal(["BE", "US"], loaded.Sources.Tvmaze.ScheduleCountries);
        Assert.True(loaded.Sources.Trakt.Enabled);
        Assert.Equal("trakt-client", loaded.Sources.Trakt.ClientId);
        Assert.True(loaded.Sources.Omdb.Enabled);
        Assert.Equal("omdb-key", loaded.Sources.Omdb.ApiKey);
        Assert.True(loaded.Sources.Fanart.Enabled);
        Assert.Equal("fanart-key", loaded.Sources.Fanart.ApiKey);
        Assert.True(loaded.Sources.TheTvdb.Enabled);
        Assert.Equal("tvdb-key", loaded.Sources.TheTvdb.ApiKey);
        Assert.False(loaded.Sources.Wikimedia.Enabled);
        Assert.True(loaded.Sources.Watchmode.Enabled);
        Assert.Equal("watchmode-key", loaded.Sources.Watchmode.ApiKey);
        Assert.Equal(["BE", "NL"], loaded.Sources.Watchmode.Regions);
        Assert.True(loaded.Sources.Watchmode.EnableReleaseDiscovery);
        Assert.False(loaded.Sources.Watchmode.EnableAvailabilityEnrichment);
        Assert.Equal(8, loaded.Sources.Watchmode.CacheHours);
        Assert.True(loaded.Sources.Simkl.Enabled);
        Assert.Equal("simkl-client", loaded.Sources.Simkl.ClientId);
        Assert.Equal("simkl-secret", loaded.Sources.Simkl.ClientSecret);
        Assert.Equal("simkl-token", loaded.Sources.Simkl.AccessToken);
        Assert.Equal(30, loaded.Sources.Simkl.MinimumActivityCheckMinutes);

        await using var connection = await _database.OpenAsync(TestContext.Current.CancellationToken);
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM AppParameters";
        Assert.True(Convert.ToInt64(await count.ExecuteScalarAsync(TestContext.Current.CancellationToken)) > 0);
    }

    [Fact]
    public async Task IntegrationSettingsStore_DoesNotReadCredentialsFromConfigurationFallbacks()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tmdb:BearerToken"] = "config-tmdb-token",
                ["Trakt:ClientId"] = "config-trakt-client",
                ["Omdb:ApiKey"] = "config-omdb-key",
                ["Fanart:ApiKey"] = "config-fanart-key",
                ["TheTvdb:ApiKey"] = "config-tvdb-key",
                ["Watchmode:ApiKey"] = "config-watchmode-key",
                ["Simkl:ClientId"] = "config-simkl-client",
                ["Simkl:ClientSecret"] = "config-simkl-secret",
                ["Simkl:AccessToken"] = "config-simkl-token"
            })
            .Build();
        var store = new IntegrationSettingsStore(_database.Options, configuration);

        var loaded = await store.GetAsync(TestContext.Current.CancellationToken);

        Assert.Empty(loaded.Sources.Tmdb.BearerToken);
        Assert.Empty(loaded.Sources.Trakt.ClientId);
        Assert.Empty(loaded.Sources.Omdb.ApiKey);
        Assert.Empty(loaded.Sources.Fanart.ApiKey);
        Assert.Empty(loaded.Sources.TheTvdb.ApiKey);
        Assert.Empty(loaded.Sources.Watchmode.ApiKey);
        Assert.Empty(loaded.Sources.Simkl.ClientId);
        Assert.Empty(loaded.Sources.Simkl.ClientSecret);
        Assert.Empty(loaded.Sources.Simkl.AccessToken);
    }

    public void Dispose() => _database.Dispose();
}
