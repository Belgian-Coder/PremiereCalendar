using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PremiereCalendar.Models;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class SimklLibraryServiceTests
{
    private const string Shows = """{"shows":[{"status":"completed","show":{"ids":{"simkl":1,"tmdb":"100","imdb":"tt1"}}}]}""";
    private const string Movies = """{"movies":[{"status":"plantowatch","movie":{"ids":{"simkl":2,"tmdb":100}}}]}""";
    private const string Anime = """{"anime":[{"status":"watching","anime_type":"tv","show":{"ids":{"simkl":3,"tmdb":"100"}}}]}""";

    private static string Activities(string all, string removed = "2026-01-01T00:00:00Z")
        => "{\"all\":\"" + all + "\",\"movies\":{\"removed_from_list\":\"" + removed + "\"},\"tv_shows\":{},\"anime\":{}}";

    [Fact]
    public async Task TheFirstSyncReadsTheThreeListsAndMarksByKindAndId()
    {
        var test = new Setup();
        var marks = await test.Service.RefreshAsync();

        Assert.Equal(["/sync/activities", "/sync/all-items/shows", "/sync/all-items/movies", "/sync/all-items/anime"], test.Paths);
        Assert.All(test.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("app-name=", request.RequestUri!.Query);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        });
        // Watching on the anime list counts over Completed on the show list.
        Assert.Equal("Watching", marks.For(Item(PremiereMediaType.Series, 100)));
        Assert.Equal("Plan to watch", marks.For(Item(PremiereMediaType.Movie, 100)));
        Assert.Equal("Completed", marks.For(Item(PremiereMediaType.Series, 0, "TT1")));
        Assert.Null(marks.For(Item(PremiereMediaType.Movie, 7, "tt1")));
        Assert.Null(marks.For(Item(PremiereMediaType.Series, 0)));
        Assert.Same(marks, await test.Service.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnUnchangedListIsNotReadAgainAndKeepsTheSameMarks()
    {
        var test = new Setup();
        var first = await test.Service.RefreshAsync();
        test.Paths.Clear();

        Assert.Same(first, await test.Service.RefreshAsync());
        Assert.Empty(test.Paths);

        test.Clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Same(first, await test.Service.RefreshAsync());
        Assert.Equal(["/sync/activities"], test.Paths);
    }

    [Fact]
    public async Task AChangeIsMergedAndARemovalIsDropped()
    {
        var test = new Setup();
        await test.Service.RefreshAsync();
        test.Clock.Advance(TimeSpan.FromHours(1));
        test.Paths.Clear();
        test.Answers["/sync/activities"] = Activities("2026-02-01T00:00:00Z", removed: "2026-02-01T00:00:00Z");
        test.Answers["/sync/all-items/"] = """{"shows":[{"status":"hold","show":{"ids":{"simkl":1,"tmdb":"100"}}}]}""";
        // The movie is gone from the list.
        test.Answers["/sync/all-items"] = """{"shows":[{"show":{"ids":{"simkl":1}}}],"anime":[{"show":{"ids":{"simkl":3}}}]}""";

        var marks = await test.Service.RefreshAsync();

        Assert.Equal(["/sync/activities", "/sync/all-items/", "/sync/all-items"], test.Paths);
        Assert.Contains("date_from=2026-01-01", test.Requests[^2].RequestUri!.Query);
        Assert.Null(marks.For(Item(PremiereMediaType.Movie, 100)));
        Assert.Equal("Watching", marks.For(Item(PremiereMediaType.Series, 100)));
    }

    [Fact]
    public async Task AStateSavedBeforeTheSyncTimeExistedStillShowsTheLastGoodSync()
    {
        var test = new Setup();
        await test.Service.RefreshAsync();
        var good = test.Clock.GetUtcNow();
        test.Store.Value = System.Text.RegularExpressions.Regex.Replace(test.Store.Value, ",\"SyncedUtc\":\"[^\"]*\"", "");
        Assert.DoesNotContain("SyncedUtc", test.Store.Value);
        var restarted = test.Restart();

        Assert.Equal(new(false, good), await restarted.ReadStatusAsync(TestContext.Current.CancellationToken));
        test.Clock.Advance(TimeSpan.FromHours(1));
        test.Answers["/sync/activities"] = null;
        await restarted.RefreshAsync();
        Assert.Equal(new(true, good), await restarted.ReadStatusAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"items":[{"id":1}]}""")]
    [InlineData("""{"movies":[{"movie":{"identifiers":{}}}]}""")]
    [InlineData("<html>")]
    public async Task AFailedOrUnknownAnswerKeepsTheStoredListAndWaitsLonger(string? answer)
    {
        var test = new Setup();
        Assert.Null(await test.Service.ReadStatusAsync(TestContext.Current.CancellationToken));
        await test.Service.RefreshAsync();
        var good = test.Clock.GetUtcNow();
        Assert.Equal(new(false, good), await test.Service.ReadStatusAsync(TestContext.Current.CancellationToken));
        test.Clock.Advance(TimeSpan.FromHours(1));
        test.Answers["/sync/activities"] = Activities("2026-02-01T00:00:00Z");
        test.Answers["/sync/all-items/"] = answer;

        var marks = await test.Service.RefreshAsync();
        Assert.Equal("Plan to watch", marks.For(Item(PremiereMediaType.Movie, 100)));
        Assert.Contains("2026-01-01", test.Store.Value);
        Assert.Equal(new(true, good), await test.Service.ReadStatusAsync(TestContext.Current.CancellationToken));

        test.Paths.Clear();
        test.Clock.Advance(TimeSpan.FromMinutes(29));
        await test.Service.RefreshAsync();
        Assert.Empty(test.Paths);
        test.Clock.Advance(TimeSpan.FromMinutes(2));
        await test.Service.RefreshAsync();
        Assert.NotEmpty(test.Paths);
        test.Paths.Clear();
        test.Clock.Advance(TimeSpan.FromMinutes(31));
        await test.Service.RefreshAsync();
        Assert.Empty(test.Paths);
    }

    [Fact]
    public async Task AnotherAccountStartsFromNothingAtOnceAndADisconnectedOneShowsNothing()
    {
        var test = new Setup();
        await test.Service.RefreshAsync();
        test.Paths.Clear();
        test.Settings.Sources.Simkl.AccessToken = "other-token";
        Assert.Same(SimklMarks.Empty, await test.Service.ReadAsync(TestContext.Current.CancellationToken));
        test.Answers["/sync/all-items/movies"] = "{}";

        var marks = await test.Service.RefreshAsync();
        Assert.Equal(4, test.Paths.Count);
        Assert.Null(marks.For(Item(PremiereMediaType.Movie, 100)));

        test.Settings.Sources.Simkl.AccessToken = "";
        Assert.Same(SimklMarks.Empty, await test.Service.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Same(SimklMarks.Empty, await test.Service.RefreshAsync());
    }

    [Fact]
    public async Task AnAnimeOfAnUnclearKindIsMatchedByImdbIdOnly()
    {
        var test = new Setup();
        test.Answers["/sync/all-items/anime"] =
            """{"anime":[{"status":"watching","anime_type":"ova","show":{"ids":{"simkl":9,"tmdb":"555","imdb":"tt9"}}}]}""";

        var marks = await test.Service.RefreshAsync();

        Assert.Null(marks.For(Item(PremiereMediaType.Series, 555)));
        Assert.Null(marks.For(Item(PremiereMediaType.Movie, 555)));
        Assert.Equal("Watching", marks.For(Item(PremiereMediaType.Series, 0, "tt9")));
    }

    [Fact]
    public async Task AnEntryListedTwiceDoesNotStopLaterSyncs()
    {
        var test = new Setup();
        const string twice = """{"status":"completed","show":{"ids":{"simkl":1,"tmdb":"100"}}}""";
        test.Answers["/sync/all-items/shows"] = "{\"shows\":[" + twice + "," + twice + "]}";
        await test.Service.RefreshAsync();
        test.Clock.Advance(TimeSpan.FromHours(1));
        test.Answers["/sync/activities"] = Activities("2026-02-01T00:00:00Z");
        test.Answers["/sync/all-items/"] = """{"shows":[{"status":"hold","show":{"ids":{"simkl":7,"tmdb":"700"}}}]}""";

        var marks = await test.Service.RefreshAsync();

        Assert.Equal("On hold", marks.For(Item(PremiereMediaType.Series, 700)));
    }

    private static PremiereItem Item(PremiereMediaType type, int tmdbId, string? imdbId = null) => new()
    {
        Title = "Title", MediaType = type, TmdbId = tmdbId, ImdbId = imdbId, PremiereDate = new(2026, 5, 1)
    };

    private sealed class Setup : IHttpClientFactory, IIntegrationSettingsStore
    {
        public SimklLibraryService Restart() => new(this, this, Store, Microsoft.Extensions.Options.Options.Create(new SimklOptions()), Clock,
            NullLogger<SimklLibraryService>.Instance);

        public readonly Dictionary<string, string?> Answers = new()
        {
            ["/sync/activities"] = Activities("2026-01-01T00:00:00Z"),
            ["/sync/all-items/shows"] = Shows,
            ["/sync/all-items/movies"] = Movies,
            ["/sync/all-items/anime"] = Anime
        };
        public readonly List<string> Paths = [];
        public readonly List<HttpRequestMessage> Requests = [];
        public readonly IntegrationSettings Settings = new();
        public readonly MemoryState Store = new();
        public readonly ManualClock Clock = new();
        public readonly SimklLibraryService Service;

        public Setup()
        {
            Settings.Sources.Simkl.ClientId = "client";
            Settings.Sources.Simkl.AccessToken = "token";
            Settings.Sources.Simkl.MinimumActivityCheckMinutes = 30;
            Service = new(this, this, Store, Microsoft.Extensions.Options.Options.Create(new SimklOptions()), Clock,
                NullLogger<SimklLibraryService>.Instance);
        }

        public HttpClient CreateClient(string name)
            => new(new Handler(this)) { BaseAddress = new Uri("https://api.simkl.com/") };

        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Settings);
        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class Handler(Setup setup) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                setup.Requests.Add(request);
                setup.Paths.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(setup.Answers.GetValueOrDefault(request.RequestUri.AbsolutePath) is { } body
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-05-01T00:00:00Z", global::System.Globalization.CultureInfo.InvariantCulture);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class MemoryState : IAppStateStore
    {
        public string Value = "";
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken)
            => Task.FromResult<string?>(Value);
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken)
        {
            Value = value;
            return Task.CompletedTask;
        }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetValuesByPrefixAsync(string prefix, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
