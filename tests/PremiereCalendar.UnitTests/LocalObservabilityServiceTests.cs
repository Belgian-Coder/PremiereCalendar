using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class LocalObservabilityServiceTests : IDisposable
{
    // Only the AppStateStore tests need a database; create it on first use.
    private readonly Lazy<PostgresTestDatabase> _database = new(() => PostgresTestDatabase.Create());
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"premiere-local-observability-{Guid.NewGuid():N}");

    [Fact]
    public async Task AppStateStore_RoundTripsNamespacedValues()
    {
        var firstStore = CreateAppStateStore();

        await firstStore.SetValueAsync("Calendar.Presets", """{"count":1}""", CancellationToken.None);
        await firstStore.SetValueAsync("Diagnostics.BackgroundJobs", """{"jobs":[]}""", CancellationToken.None);

        var secondStore = CreateAppStateStore();
        var calendarValue = await secondStore.GetValueAsync("Calendar.Presets", CancellationToken.None);
        var diagnostics = await secondStore.GetValuesByPrefixAsync("Diagnostics.", CancellationToken.None);

        Assert.Equal("""{"count":1}""", calendarValue);
        Assert.Single(diagnostics);
        Assert.Equal("""{"jobs":[]}""", diagnostics["Diagnostics.BackgroundJobs"]);
    }

    [Fact]
    public async Task BackgroundJobTimeline_TrimsOldEventsAndKeepsNewestFirst()
    {
        // Timeline trimming is an in-memory policy concern. PostgreSQL durability is
        // covered independently by the AppStateStore tests in this class.
        var store = new InMemoryAppStateStore();
        var timeline = new BackgroundJobTimelineService(store, TimeProvider.System);

        for (var index = 0; index < 105; index++)
        {
            await timeline.RecordAsync(
                "Warmup",
                BackgroundJobStatus.Succeeded,
                $"run {index}",
                new DateTimeOffset(2026, 5, 16, 8, 0, 0, TimeSpan.Zero).AddMinutes(index),
                TimeSpan.FromSeconds(index),
                CancellationToken.None);
        }

        var events = await timeline.GetRecentAsync(CancellationToken.None);

        Assert.Equal(100, events.Count);
        Assert.Equal("run 104", events[0].Message);
        Assert.Equal("run 5", events[^1].Message);
    }

    [Fact]
    public async Task BackgroundJobTimeline_PreservesConcurrentEvents()
    {
        var store = new YieldingAppStateStore();
        var timeline = new BackgroundJobTimelineService(store, TimeProvider.System);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            timeline.RecordAsync(
                "Prefetch",
                BackgroundJobStatus.Succeeded,
                $"run {index}",
                new DateTimeOffset(2026, 5, 16, 8, index, 0, TimeSpan.Zero),
                cancellationToken: CancellationToken.None)));

        var events = await timeline.GetRecentAsync(CancellationToken.None);

        Assert.Equal(20, events.Count);
        Assert.Equal(
            Enumerable.Range(0, 20).Select(index => $"run {index}").Order(StringComparer.Ordinal),
            events.Select(entry => entry.Message).Order(StringComparer.Ordinal));
    }

    [Fact]
    public Task CacheInspector_SummarizesCalendarAndImageCacheDirectories()
    {
        var calendarDirectory = Path.Combine(_root, "cache", "calendar");
        var imageDirectory = Path.Combine(_root, "cache", "images");
        Directory.CreateDirectory(calendarDirectory);
        Directory.CreateDirectory(imageDirectory);
        File.WriteAllText(Path.Combine(calendarDirectory, "20260511-20260517-default.json"), "{}");
        File.WriteAllBytes(Path.Combine(imageDirectory, "poster.jpg"), new byte[128]);

        var inspector = new CacheInspectorService(
            Microsoft.Extensions.Options.Options.Create(new CalendarCacheOptions { Directory = "cache/calendar" }),
            Microsoft.Extensions.Options.Options.Create(new ImageCacheOptions { Directory = "cache/images" }),
            new FakeWebHostEnvironment(_root));

        var summary = inspector.GetSummary();

        Assert.Equal(1, summary.Calendar.FileCount);
        Assert.Equal(1, summary.Image.FileCount);
        Assert.True(summary.Calendar.TotalBytes > 0);
        Assert.Equal(128, summary.Image.TotalBytes);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CalendarPresetService_SavesRouteScopedPresetWithoutPinnedWeek()
    {
        var service = new CalendarPresetService(CreateAppStateStore(), TimeProvider.System);
        var filters = new CalendarFilters
        {
            WeekStart = new DateOnly(2026, 5, 11),
            ShowSeries = false,
            ShowMovies = true,
            MovieFilters =
            {
                WatchRegion = "be",
                SelectedSources = ["provider:8"]
            }
        };

        var preset = await service.SaveAsync("Belgian movies", CalendarPageMode.Movies, filters, CancellationToken.None);
        var presets = await service.GetPresetsAsync(CalendarPageMode.Movies, CancellationToken.None);

        var loaded = Assert.Single(presets);
        Assert.Equal(preset.Id, loaded.Id);
        Assert.Equal("Belgian movies", loaded.Name);
        Assert.Equal(DateOnly.MinValue, loaded.Filters.WeekStart);
        Assert.False(loaded.Filters.ShowSeries);
        Assert.True(loaded.Filters.ShowMovies);
        Assert.Equal("BE", loaded.Filters.MovieFilters.WatchRegion);
    }

    [Fact]
    public async Task CalendarPresetService_BringsADeletedPresetBackButNeverOverANewerOne()
    {
        var token = TestContext.Current.CancellationToken;
        var service = new CalendarPresetService(CreateAppStateStore(), TimeProvider.System);
        var first = await service.SaveAsync("Weekend", CalendarPageMode.Movies, new CalendarFilters { MinScore = 7 }, token);

        // Another device replaced the preset in the meantime: the newer one is what gets deleted and brought back.
        await service.SaveAsync("Weekend", CalendarPageMode.Movies, new CalendarFilters { MinScore = 8 }, token);
        var deleted = await service.DeleteAsync(first.Id, token);
        Assert.Empty(await service.GetPresetsAsync(CalendarPageMode.Movies, token));
        Assert.True(await service.RestoreAsync(deleted!, token));
        Assert.Equal(8, Assert.Single(await service.GetPresetsAsync(CalendarPageMode.Movies, token)).Filters.MinScore);

        await service.DeleteAsync(first.Id, token);
        await service.SaveAsync("weekend", CalendarPageMode.Movies, new CalendarFilters { MinScore = 3 }, token);
        Assert.False(await service.RestoreAsync(first, token));
        Assert.Equal(3, Assert.Single(await service.GetPresetsAsync(CalendarPageMode.Movies, token)).Filters.MinScore);
    }

    [Fact]
    public async Task VisitChangeService_ReturnsSubtleDeltaAgainstPreviousVisit()
    {
        var service = new CalendarVisitChangeService(CreateAppStateStore(), TimeProvider.System);
        var scope = new CalendarVisitScope(
            CalendarPageMode.Series,
            new DateOnly(2026, 5, 11),
            "series-cache-key");

        var first = await service.RecordVisitAsync(scope, ["tv:1", "tv:2"], CancellationToken.None);
        var second = await service.RecordVisitAsync(scope, ["tv:2", "tv:3"], CancellationToken.None);

        Assert.False(first.HasPreviousVisit);
        Assert.True(second.HasPreviousVisit);
        Assert.Equal(1, second.NewCount);
        Assert.Equal(1, second.RemovedCount);
    }

    [Fact]
    public async Task SettingsBackupService_ExportsAndImportsSettingsAndLocalState()
    {
        var sourceSettingsStore = new InMemoryIntegrationSettingsStore();
        var sourceStateStore = new InMemoryAppStateStore();
        sourceSettingsStore.Settings.Sources.Tmdb.BearerToken = "tmdb-token";
        await sourceStateStore.SetValueAsync("Calendar.Presets", """[{"name":"Preset"}]""", CancellationToken.None);
        await sourceStateStore.SetValueAsync("Diagnostics.BackgroundJobs", """[{"job":"fresh"}]""", CancellationToken.None);
        var sourceBackup = new SettingsBackupService(sourceSettingsStore, sourceStateStore, TimeProvider.System);
        var backupJson = await sourceBackup.ExportAsync(includeSecrets: true, CancellationToken.None);

        var targetSettingsStore = new InMemoryIntegrationSettingsStore();
        var targetStateStore = new InMemoryAppStateStore();
        await targetStateStore.SetValueAsync("Calendar.Obsolete", """{"old":true}""", CancellationToken.None);
        await targetStateStore.SetValueAsync("Diagnostics.Obsolete", """{"old":true}""", CancellationToken.None);
        await targetStateStore.SetValueAsync("Other.State", """{"keep":true}""", CancellationToken.None);
        var targetBackup = new SettingsBackupService(targetSettingsStore, targetStateStore, TimeProvider.System);
        await targetBackup.ImportAsync(backupJson, CancellationToken.None);

        Assert.Equal("tmdb-token", targetSettingsStore.Settings.Sources.Tmdb.BearerToken);
        Assert.Equal(
            """[{"name":"Preset"}]""",
            await targetStateStore.GetValueAsync("Calendar.Presets", CancellationToken.None));
        Assert.Equal(
            """{"old":true}""",
            await targetStateStore.GetValueAsync("Diagnostics.Obsolete", CancellationToken.None));
        Assert.Null(await targetStateStore.GetValueAsync("Calendar.Obsolete", CancellationToken.None));
        Assert.Null(await targetStateStore.GetValueAsync("Diagnostics.BackgroundJobs", CancellationToken.None));
        Assert.Equal("""{"keep":true}""", await targetStateStore.GetValueAsync("Other.State", CancellationToken.None));
    }

    [Fact]
    public async Task SettingsBackupService_RedactsSecretsWhenRequested()
    {
        var settingsStore = new InMemoryIntegrationSettingsStore();
        settingsStore.Settings.Sonarr.ApiKey = "sonarr-secret";
        settingsStore.Settings.Sources.Tmdb.BearerToken = "tmdb-secret";
        settingsStore.Settings.Sources.Simkl.ClientSecret = "simkl-secret";
        var backup = new SettingsBackupService(settingsStore, new InMemoryAppStateStore(), TimeProvider.System);

        var backupJson = await backup.ExportAsync(includeSecrets: false, CancellationToken.None);

        Assert.DoesNotContain("sonarr-secret", backupJson, StringComparison.Ordinal);
        Assert.DoesNotContain("tmdb-secret", backupJson, StringComparison.Ordinal);
        Assert.DoesNotContain("simkl-secret", backupJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppStateStore_PrefixReadsAreCaseSensitive()
    {
        var store = CreateAppStateStore();

        await store.SetValueAsync("Calendar.Valid", "yes", CancellationToken.None);
        await store.SetValueAsync("calendar.Hidden", "no", CancellationToken.None);

        var values = await store.GetValuesByPrefixAsync("Calendar.", CancellationToken.None);

        Assert.Single(values);
        Assert.Equal("yes", values["Calendar.Valid"]);
    }

    [Fact]
    public async Task CalendarPresetService_PreservesConcurrentSaves()
    {
        var store = new YieldingAppStateStore();
        var service = new CalendarPresetService(store, TimeProvider.System);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            service.SaveAsync(
                $"Preset {index:00}",
                CalendarPageMode.Series,
                new CalendarFilters { WeekStart = new DateOnly(2026, 5, 11) },
                CancellationToken.None)));

        var presets = await service.GetPresetsAsync(CalendarPageMode.Series, CancellationToken.None);

        Assert.Equal(20, presets.Count);
        Assert.Equal(
            Enumerable.Range(0, 20).Select(index => $"Preset {index:00}"),
            presets.Select(preset => preset.Name));
    }

    public void Dispose()
    {
        if (_database.IsValueCreated)
        {
            _database.Value.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AppStateStore CreateAppStateStore() => new(_database.Value.Options);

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
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }

    private sealed class InMemoryIntegrationSettingsStore : IIntegrationSettingsStore
    {
        public IntegrationSettings Settings { get; private set; } = new();

        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Settings);
        }

        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
        {
            Settings = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryAppStateStore : IAppStateStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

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
            IReadOnlyDictionary<string, string> values = _values
                .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            return Task.FromResult(values);
        }
    }

    private sealed class YieldingAppStateStore : IAppStateStore
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public async Task<string?> GetValueAsync(string key, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _values.TryGetValue(key, out var value);
                return value;
            }
        }

        public async Task SetValueAsync(string key, string value, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _values[key] = value;
            }
        }

        public async Task DeleteValueAsync(string key, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _values.Remove(key);
            }
        }

        public async Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                return _values
                    .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            }
        }
    }
}
