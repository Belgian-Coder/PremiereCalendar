using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class ArrIntegrationServiceTests
{
    [Fact]
    public async Task GetTitlesAsync_ReadsEachLibraryOnceAndAgainAfterAnAddOrAFewMinutes()
    {
        var reads = new List<string>();
        var down = false;
        var handler = new FakeHttpMessageHandler(request =>
        {
            lock (reads) reads.Add(request.RequestUri!.Host + request.RequestUri.PathAndQuery);
            if (down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            return Task.FromResult(request.RequestUri.PathAndQuery switch
            {
                "/api/v3/movie" => Json("""[{"tmdbId":550,"imdbId":"tt0137523"}]"""),
                "/api/v3/series" => Json("""[{"tvdbId":81189,"tmdbId":0}]"""),
                _ => Json("[]")
            });
        });
        var clock = new SteppedClock();
        var cache = new ArrLibraryCache(clock);
        var store = new FakeIntegrationSettingsStore(new IntegrationSettings
        {
            Radarr = new RadarrIntegrationSettings { Enabled = true, BaseUrl = "http://radarr.test", ApiKey = "r" },
            Sonarr = new SonarrIntegrationSettings { Enabled = true, BaseUrl = "http://sonarr.test", ApiKey = "s" }
        });
        ArrIntegrationService Service() => new(new HttpClient(handler), store, NullLogger<ArrIntegrationService>.Instance, cache);
        static PremiereItem Item(PremiereMediaType type, int tmdb, int? tvdb = null, string? imdb = null) =>
            new() { CanonicalId = "x", MediaType = type, TmdbId = tmdb, TvdbId = tvdb, ImdbId = imdb, Title = "T", PremiereDate = new DateOnly(2026, 5, 1) };

        async Task<ArrLibrary> ReadAsync(bool fresh = false) => new(
            await Service().GetTitlesAsync(ArrIntegrationTarget.Radarr, fresh),
            await Service().GetTitlesAsync(ArrIntegrationTarget.Sonarr, fresh));

        var library = await ReadAsync();

        Assert.True(library.Contains(Item(PremiereMediaType.Movie, 550)));
        Assert.True(library.Contains(Item(PremiereMediaType.Movie, 0, imdb: "TT0137523")));
        Assert.True(library.Contains(Item(PremiereMediaType.Series, 1396, tvdb: 81189)));
        Assert.False(library.Contains(Item(PremiereMediaType.Series, 550)));
        Assert.False(library.Contains(Item(PremiereMediaType.Movie, 0)));
        Assert.Equal(library, await ReadAsync());
        Assert.Equal(2, reads.Count);

        // The Refresh of the page reads both again, so a title removed on the server can be added again.
        await ReadAsync(fresh: true);
        Assert.Equal(4, reads.Count);

        // An add changes the library of that server only.
        await Service().AddAsync(Item(PremiereMediaType.Movie, 550), TestContext.Current.CancellationToken);
        reads.Clear();
        await ReadAsync();
        Assert.Equal(["radarr.test/api/v3/movie"], reads);

        // An unreachable server keeps the last list, and is not asked again at once.
        down = true;
        clock.Now += TimeSpan.FromMinutes(6);
        reads.Clear();
        Assert.True((await ReadAsync()).Contains(Item(PremiereMediaType.Movie, 550)));
        await ReadAsync();
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task GetTitlesAsync_AsksNothingWhenTheIntegrationsAreOff()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new InvalidOperationException("No request expected."));
        var service = new ArrIntegrationService(new HttpClient(handler),
            new FakeIntegrationSettingsStore(new IntegrationSettings()), NullLogger<ArrIntegrationService>.Instance);

        Assert.Same(ArrTitles.Empty, await service.GetTitlesAsync(ArrIntegrationTarget.Radarr, fresh: true));
        Assert.Same(ArrTitles.Empty, await service.GetTitlesAsync(ArrIntegrationTarget.Sonarr, fresh: false));
    }

    private sealed class SteppedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task AddAsync_PostsRadarrMovieUsingTmdbIdAndStoredParameters()
    {
        JsonNode? postedPayload = null;
        JsonNode? postedTagPayload = null;
        var handler = new FakeHttpMessageHandler(async request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v3/movie"
                && request.Method == HttpMethod.Post)
            {
                postedPayload = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                return Json("""{"title":"Fight Club"}""");
            }

            if (request.RequestUri?.AbsolutePath == "/api/v3/tag"
                && request.Method == HttpMethod.Post)
            {
                postedTagPayload = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                return Json("""{"id":9,"label":"import"}""");
            }

            return request.RequestUri?.PathAndQuery switch
            {
                "/api/v3/movie?tmdbId=550" => Json("[]"),
                "/api/v3/movie/lookup/tmdb?tmdbId=550" => Json("""{"title":"Fight Club","tmdbId":550,"year":1999,"images":[]}"""),
                "/api/v3/tag" => Json("[]"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var service = new ArrIntegrationService(
            new HttpClient(handler),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Radarr = new RadarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://radarr.test/",
                    ApiKey = "radarr-key",
                    RootFolderPath = "/movies",
                    QualityProfileId = 4,
                    MinimumAvailability = "released",
                    Monitored = true,
                    SearchOnAdd = true,
                    TagOnAdd = "import"
                }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        var result = await service.AddAsync(new PremiereItem
        {
            CanonicalId = "movie:550",
            MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 550,
            Title = "Fight Club",
            PremiereDate = new DateOnly(1999, 10, 15)
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.False(result.AlreadyExists);
        Assert.NotNull(postedPayload);
        Assert.Equal(550, postedPayload!["tmdbId"]!.GetValue<int>());
        Assert.Equal("/movies", postedPayload["rootFolderPath"]!.GetValue<string>());
        Assert.Equal(4, postedPayload["qualityProfileId"]!.GetValue<int>());
        Assert.True(postedPayload["addOptions"]!["searchForMovie"]!.GetValue<bool>());
        Assert.Equal("import", postedTagPayload!["label"]!.GetValue<string>());
        Assert.Contains(9, postedPayload["tags"]!.AsArray().Select(tag => tag!.GetValue<int>()));
        Assert.All(handler.Requests, request => Assert.True(request.Headers.Contains("X-Api-Key")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]     // Sonarr adds the series, but its answer never arrives
    public async Task AddAsync_ReusesConfiguredSonarrTagWhenAddingSeries(bool answerLost)
    {
        JsonNode? postedPayload = null;
        var handler = new FakeHttpMessageHandler(async request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v3/series"
                && request.Method == HttpMethod.Post)
            {
                postedPayload = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                if (answerLost) throw new TaskCanceledException("The answer did not arrive.");
                return Json("""{"title":"Breaking Bad"}""");
            }

            if (request.RequestUri?.AbsolutePath == "/api/v3/tag"
                && request.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            return request.RequestUri?.PathAndQuery switch
            {
                "/api/v3/series?tvdbId=81189" => Json(postedPayload is null ? "[]" : """[{"id":7,"tvdbId":81189}]"""),
                "/api/v3/series/lookup?term=tvdb:81189" => Json("""[{"title":"Breaking Bad","tvdbId":81189,"year":2008,"images":[],"seasons":[]}]"""),
                "/api/v3/tag" => Json("""[{"id":12,"label":"premiere-import"}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var service = new ArrIntegrationService(
            new HttpClient(handler),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key",
                    RootFolderPath = "/series",
                    QualityProfileId = 4,
                    SeriesType = "standard",
                    Monitor = "all",
                    SeasonFolder = true,
                    SearchOnAdd = true,
                    TagOnAdd = "premiere-import"
                }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        var result = await service.AddAsync(new PremiereItem
        {
            CanonicalId = "tv:1396",
            MediaType = PremiereMediaType.Series,
            Type = PremiereItemType.SeriesPremiere,
            TmdbId = 1396,
            TvdbId = 81189,
            Title = "Breaking Bad",
            PremiereDate = new DateOnly(2008, 1, 20)
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.NotNull(postedPayload);
        Assert.Equal(81189, postedPayload!["tvdbId"]!.GetValue<int>());
        Assert.Equal("/series", postedPayload["rootFolderPath"]!.GetValue<string>());
        Assert.Equal(4, postedPayload["qualityProfileId"]!.GetValue<int>());
        Assert.Contains(12, postedPayload["tags"]!.AsArray().Select(tag => tag!.GetValue<int>()));
    }

    [Fact]
    public async Task AddAsync_AddsNoOtherSeriesThanTheOneAskedFor()
    {
        JsonNode? postedPayload = null;
        var handler = new FakeHttpMessageHandler(async request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v3/series"
                && request.Method == HttpMethod.Post)
            {
                postedPayload = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                return Json("""{"title":"Breaking Bad"}""");
            }

            if (request.RequestUri?.AbsolutePath == "/api/v3/tag"
                && request.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            return request.RequestUri?.PathAndQuery switch
            {
                "/api/v3/series?tvdbId=81189" => Json("[]"),
                "/api/v3/series/lookup?term=tvdb:81189" => Json("""[{"title":"Another Show","tvdbId":99999,"year":2008,"images":[],"seasons":[]}]"""),
                "/api/v3/tag" => Json("""[{"id":12,"label":"premiere-import"}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var service = new ArrIntegrationService(
            new HttpClient(handler),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key",
                    RootFolderPath = "/series",
                    QualityProfileId = 4,
                    SeriesType = "standard",
                    Monitor = "all",
                    SeasonFolder = true,
                    SearchOnAdd = true,
                    TagOnAdd = "premiere-import"
                }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        var result = await service.AddAsync(new PremiereItem
        {
            CanonicalId = "tv:1396",
            MediaType = PremiereMediaType.Series,
            Type = PremiereItemType.SeriesPremiere,
            TmdbId = 1396,
            TvdbId = 81189,
            Title = "Breaking Bad",
            PremiereDate = new DateOnly(2008, 1, 20)
        }, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Null(postedPayload);
    }

    [Fact]
    public async Task AddAsync_SkipsTagCallsWhenConfiguredTagIsBlank()
    {
        JsonNode? postedPayload = null;
        var handler = new FakeHttpMessageHandler(async request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v3/tag")
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            if (request.RequestUri?.AbsolutePath == "/api/v3/movie"
                && request.Method == HttpMethod.Post)
            {
                postedPayload = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                return Json("""{"title":"Fight Club"}""");
            }

            return request.RequestUri?.PathAndQuery switch
            {
                "/api/v3/movie?tmdbId=550" => Json("[]"),
                "/api/v3/movie/lookup/tmdb?tmdbId=550" => Json("""{"title":"Fight Club","tmdbId":550,"year":1999,"images":[]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var service = new ArrIntegrationService(
            new HttpClient(handler),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Radarr = new RadarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://radarr.test/",
                    ApiKey = "radarr-key",
                    RootFolderPath = "/movies",
                    QualityProfileId = 4,
                    MinimumAvailability = "released",
                    TagOnAdd = " "
                }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        var result = await service.AddAsync(new PremiereItem
        {
            CanonicalId = "movie:550",
            MediaType = PremiereMediaType.Movie,
            Type = PremiereItemType.MovieFirstRelease,
            TmdbId = 550,
            Title = "Fight Club",
            PremiereDate = new DateOnly(1999, 10, 15)
        }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.NotNull(postedPayload);
        Assert.Null(postedPayload!["tags"]);
        Assert.DoesNotContain(handler.Requests, request => request.RequestUri?.AbsolutePath == "/api/v3/tag");
    }

    [Fact]
    public async Task AddAsync_ReportsAnEnabledAppWithoutApiKeyAsAFailedAdd()
    {
        var service = new ArrIntegrationService(
            new HttpClient(new FakeHttpMessageHandler(_ => throw new InvalidOperationException("No request expected."))),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings { Enabled = true, BaseUrl = "http://sonarr.test/" },
                Radarr = new RadarrIntegrationSettings { Enabled = true, BaseUrl = "http://radarr.test/" }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        foreach (var (media, target) in new[] { (PremiereMediaType.Movie, ArrIntegrationTarget.Radarr), (PremiereMediaType.Series, ArrIntegrationTarget.Sonarr) })
        {
            var result = await service.AddAsync(new PremiereItem
            {
                CanonicalId = "item:1", MediaType = media, TmdbId = 1, TvdbId = 2, Title = "Title", PremiereDate = new DateOnly(2026, 5, 4)
            }, TestContext.Current.CancellationToken);
            Assert.False(result.Succeeded);
            Assert.Equal(target, result.Target);
            Assert.Contains(target.ToString(), result.Message);
        }
    }

    [Fact]
    public async Task AddAsync_ReturnsClearSonarrFailureWhenTvdbIdIsMissing()
    {
        var service = new ArrIntegrationService(
            new HttpClient(new FakeHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Sonarr = new SonarrIntegrationSettings
                {
                    Enabled = true,
                    BaseUrl = "http://sonarr.test/",
                    ApiKey = "sonarr-key",
                    RootFolderPath = "/series",
                    QualityProfileId = 4
                }
            }),
            NullLogger<ArrIntegrationService>.Instance);

        var result = await service.AddAsync(new PremiereItem
        {
            CanonicalId = "tv:1",
            MediaType = PremiereMediaType.Series,
            Type = PremiereItemType.SeriesPremiere,
            TmdbId = 1,
            Title = "Series Without TVDB",
            PremiereDate = new DateOnly(2026, 5, 7)
        }, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(ArrIntegrationTarget.Sonarr, result.Target);
        Assert.Contains("TVDB ID", result.Message);
    }

    [Theory]
    [InlineData(401, "secret page", "Radarr rejected the API key. Check it in Settings.")]
    [InlineData(403, "<html>no</html>", "Radarr rejected the API key. Check it in Settings.")]
    [InlineData(404, "<html>no</html>", "Radarr was not found at this address. Check the URL in Settings.")]
    [InlineData(400, """[{"errorMessage":"Root folder does not exist"},{"errorMessage":"Profile is missing."}]""", "Root folder does not exist. Profile is missing.")]
    [InlineData(400, """{"message":"bad"}""", "Radarr answered with an error (400).")]
    [InlineData(500, """{"message":"boom","description":"stack"}""", "Radarr answered with an error (500).")]
    [InlineData(200, "<html>login</html>", "Radarr was not found at this address. Check the URL in Settings.")]
    public async Task ArrErrors_AnswersArePlainForAddAndTestAndTheLogHidesTheKey(int status, string body, string expected)
    {
        var log = new ListLogger();
        var service = FailingService(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body.Replace("secret", "radarr-key"), Encoding.UTF8)
        }), log);

        await AssertBothPathsAsync(service, expected);

        Assert.Equal(2, log.Entries.Count);
        Assert.DoesNotContain(log.Entries, entry => entry.Contains("radarr-key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ArrErrors_NoConnectionAndTimeoutArePlain()
    {
        await AssertBothPathsAsync(
            FailingService(_ => throw new HttpRequestException("No route to host."), new ListLogger()),
            "Radarr could not be reached. Check that it runs and that the URL in Settings is right.");
        await AssertBothPathsAsync(
            FailingService(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."), new ListLogger()),
            "Radarr did not answer in time. Try again.");
    }

    [Fact]
    public async Task ArrErrors_ACancellationByTheUserStaysACancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var service = FailingService(_ =>
        {
            cancellation.Cancel();
            throw new TaskCanceledException();
        }, new ListLogger());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AddAsync(Movie(), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetRadarrOptionsAsync(Radarr(), cancellation.Token));
    }

    [Theory]
    [InlineData("timeout", true, "Fight Club was added to Radarr.")]
    [InlineData("timeout", false, "Radarr did not confirm the add. Look in Radarr before you add it again.")]
    [InlineData("unreadable", true, "Fight Club was added to Radarr.")]
    [InlineData("gateway", false, "Radarr did not confirm the add. Look in Radarr before you add it again.")]
    [InlineData("refused", false, "Radarr answered with an error (500).")]
    [InlineData("refused", true, "Fight Club was added to Radarr.")]     // saved, then failed to answer
    public async Task AnAddWithoutAClearAnswerLooksBeforeItSaysItFailed(string post, bool arrived, string expected)
    {
        var posted = false;
        var service = UntaggedRadarr(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = true;
                return post switch
                {
                    "timeout" => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."),
                    "unreadable" => Task.FromResult(Json("")),
                    "gateway" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout)),
                    _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                };
            }

            return Task.FromResult(request.RequestUri!.PathAndQuery switch
            {
                "/api/v3/movie?tmdbId=550" => Json(posted && arrived ? """[{"id":1,"tmdbId":550,"title":"Fight Club"}]""" : "[]"),
                "/api/v3/movie/lookup/tmdb?tmdbId=550" => Json("""{"title":"Fight Club","tmdbId":550}"""),
                "/api/v3/rootfolder" => Json("""[{"id":1,"path":"/movies"}]"""),
                "/api/v3/qualityprofile" => Json("""[{"id":4,"name":"HD"}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var result = await service.AddAsync(Movie(), TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Message);
        Assert.Equal(arrived, result.Succeeded);
    }

    [Fact]
    public async Task AMovieRadarrDoesNotKnowIsNotAWrongAddress()
    {
        var service = UntaggedRadarr(request => Task.FromResult(request.RequestUri!.PathAndQuery == "/api/v3/movie?tmdbId=550"
            ? Json("[]")
            : new HttpResponseMessage(HttpStatusCode.NotFound)));

        var result = await service.AddAsync(Movie(), TestContext.Current.CancellationToken);

        Assert.Equal("Radarr could not find this TMDb movie.", result.Message);
    }

    private static ArrIntegrationService UntaggedRadarr(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer)
    {
        var radarr = Radarr();
        radarr.TagOnAdd = "";
        return new(new HttpClient(new FakeHttpMessageHandler(answer)),
            new FakeIntegrationSettingsStore(new IntegrationSettings { Radarr = radarr }), new ListLogger());
    }

    private static async Task AssertBothPathsAsync(ArrIntegrationService service, string expected)
    {
        var added = await service.AddAsync(Movie(), TestContext.Current.CancellationToken);
        Assert.False(added.Succeeded);
        Assert.Equal(expected, added.Message);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.GetRadarrOptionsAsync(Radarr(), TestContext.Current.CancellationToken));
        Assert.Equal(expected, error.Message);
    }

    private static RadarrIntegrationSettings Radarr() =>
        new() { Enabled = true, BaseUrl = "http://radarr.test/", ApiKey = "radarr-key" };

    private static PremiereItem Movie() =>
        new() { CanonicalId = "movie:550", MediaType = PremiereMediaType.Movie, TmdbId = 550, Title = "Fight Club", PremiereDate = new DateOnly(1999, 10, 15) };

    private static ArrIntegrationService FailingService(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer, ListLogger log) =>
        new(new HttpClient(new FakeHttpMessageHandler(answer)),
            new FakeIntegrationSettingsStore(new IntegrationSettings { Radarr = Radarr() }),
            log);

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<ArrIntegrationService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{formatter(state, exception)} {exception}");
    }

    private static HttpResponseMessage Json(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    [Theory]
    [InlineData(PremiereMediaType.Movie, "Radarr")]
    [InlineData(PremiereMediaType.Series, "Sonarr")]
    public async Task AnAddThatGetsNoAnswerStopsAtItsTotalLimit(PremiereMediaType mediaType, string name)
    {
        var service = new ArrIntegrationService(
            new HttpClient(new SilentHandler()) { Timeout = Timeout.InfiniteTimeSpan },
            new FakeIntegrationSettingsStore(new IntegrationSettings
            {
                Radarr = new RadarrIntegrationSettings { Enabled = true, BaseUrl = "http://radarr.test/", ApiKey = "key" },
                Sonarr = new SonarrIntegrationSettings { Enabled = true, BaseUrl = "http://sonarr.test/", ApiKey = "key" }
            }),
            NullLogger<ArrIntegrationService>.Instance) { AddTimeLimit = TimeSpan.FromMilliseconds(100) };
        var item = new PremiereItem { MediaType = mediaType, TmdbId = 1, TvdbId = 2, Title = "Slow", PremiereDate = new DateOnly(2026, 12, 21) };

        var result = await service.AddAsync(item, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains($"{name} did not answer in time", result.Message, StringComparison.Ordinal);
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return await _handler(request);
        }
    }

    private sealed class FakeIntegrationSettingsStore : IIntegrationSettingsStore
    {
        private IntegrationSettings _settings;

        public FakeIntegrationSettingsStore(IntegrationSettings settings)
        {
            _settings = settings;
        }

        public Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_settings);
        }

        public Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings;
            return Task.CompletedTask;
        }
    }
}
