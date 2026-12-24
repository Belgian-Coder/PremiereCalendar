using System.Net;
using System.Net.Http.Headers;
using PremiereCalendar.IntegrationTests.Support;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

public sealed class SimklClientIntegrationTests
{
    [Fact]
    public async Task RequestPinCodeAsync_GetsPinCodeWithClientId()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("/oauth/pin", request.RequestUri!.AbsolutePath);
            Assert.Equal("test-client-id", QueryString.Parse(request.RequestUri)["client_id"]);

            return StubHttpMessageHandler.Json(
                """
                {
                  "result": "OK",
                  "device_code": "device-code",
                  "user_code": "ABCD-EFGH",
                  "verification_url": "https://simkl.com/pin/",
                  "expires_in": 600,
                  "interval": 5
                }
                """);
        });
        var client = CreateClient(handler);

        var result = await client.RequestPinCodeAsync("test-client-id", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("ABCD-EFGH", result.UserCode);
        Assert.Equal("https://simkl.com/pin/", result.VerificationUrl);
        Assert.Equal(600, result.ExpiresInSeconds);
        Assert.Equal(5, result.IntervalSeconds);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://simkl.com.example.org/pin/")]
    [InlineData("http://simkl.com/pin/")]
    public async Task RequestPinCodeAsync_OpensOnlySimklItself(string address)
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            $$"""{"result":"OK","device_code":"d","user_code":"ABCD","verification_url":"{{address}}","expires_in":600,"interval":5}"""));

        var result = await CreateClient(handler).RequestPinCodeAsync("test-client-id", CancellationToken.None);

        Assert.Equal("https://simkl.com/pin/", result.VerificationUrl);
    }

    [Fact]
    public async Task CheckPinCodeAsync_ReturnsAccessTokenWhenAuthorized()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("/oauth/pin/ABCD-EFGH", request.RequestUri!.AbsolutePath);
            Assert.Equal("test-client-id", QueryString.Parse(request.RequestUri)["client_id"]);

            return StubHttpMessageHandler.Json(
                """
                {
                  "result": "OK",
                  "access_token": "simkl-access-token"
                }
                """);
        });
        var client = CreateClient(handler);

        var result = await client.CheckPinCodeAsync("ABCD-EFGH", "test-client-id", CancellationToken.None);

        Assert.Equal(SimklPinStatus.Authorized, result.Status);
        Assert.Equal("simkl-access-token", result.AccessToken);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, SimklPinStatus.Pending)]
    [InlineData(HttpStatusCode.TooManyRequests, SimklPinStatus.Pending)]
    [InlineData(HttpStatusCode.Unauthorized, SimklPinStatus.Failed)]
    public async Task CheckPinCodeAsync_KeepsTheCodeOnlyWhenSimklIsTemporarilyUnavailable(HttpStatusCode answer, SimklPinStatus expected)
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(answer));
        var client = CreateClient(handler);

        var result = await client.CheckPinCodeAsync("ABCD-EFGH", "test-client-id", CancellationToken.None);

        Assert.Equal(expected, result.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, SimklPinStatus.Failed)]
    [InlineData(null, SimklPinStatus.Pending)]
    public async Task CheckPinCodeAsync_KnowsWhetherAThrownErrorIsTemporary(HttpStatusCode? status, SimklPinStatus expected)
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("blocked", null, status));

        var result = await CreateClient(handler).CheckPinCodeAsync("ABCD-EFGH", "test-client-id", CancellationToken.None);

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public async Task CheckPinCodeAsync_ReturnsPendingWhenAuthorizationIsNotComplete()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/oauth/pin/ABCD-EFGH", request.RequestUri!.AbsolutePath);

            return StubHttpMessageHandler.Json(
                """
                {
                  "result": "KO",
                  "message": "Authorization pending"
                }
                """);
        });
        var client = CreateClient(handler);

        var result = await client.CheckPinCodeAsync("ABCD-EFGH", "test-client-id", CancellationToken.None);

        Assert.Equal(SimklPinStatus.Pending, result.Status);
        Assert.Equal("Authorization pending", result.Message);
    }

    [Fact]
    public async Task GetCalendarAsync_ReadsPublicCalendarFilesWithRequiredQuery()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("data.simkl.in", request.RequestUri!.Host);
            Assert.Equal("test-client-id", QueryString.Parse(request.RequestUri)["client_id"]);
            Assert.Equal("premiere-calendar", QueryString.Parse(request.RequestUri)["app-name"]);
            Assert.Equal("1.0", QueryString.Parse(request.RequestUri)["app-version"]);

            return request.RequestUri.AbsolutePath switch
            {
                "/calendar/tv.json" => StubHttpMessageHandler.Json(
                    """
                    [
                      {
                        "title": "Simkl Show",
                        "date": "2026-05-04T00:00:00-05:00",
                        "release_date": "2026-05-04",
                        "url": "https://simkl.com/tv/100/simkl-show",
                        "ratings": { "imdb": { "rating": 8.1, "votes": 1200 } },
                        "ids": { "simkl_id": 100, "tmdb": "110", "imdb": "tt0000110", "tvdb": "1110" },
                        "episode": { "season": 1, "episode": 1, "url": "https://simkl.com/tv/100/simkl-show/season-1/episode-1" }
                      }
                    ]
                    """),
                "/calendar/movie_release.json" => StubHttpMessageHandler.Json(
                    """
                    [
                      {
                        "title": "Simkl Movie",
                        "date": "2026-05-05T00:00:00+00:00",
                        "release_date": "2026-05-05",
                        "url": "/movies/200/simkl-movie",
                        "ratings": { "imdb": { "rating": 7.2, "votes": 340 } },
                        "ids": { "simkl_id": 200, "tmdb": "220", "imdb": "tt0000220" }
                      }
                    ]
                    """),
                _ => StubHttpMessageHandler.Json("[]")
            };
        });
        var client = CreateClient(handler);

        var items = await client.GetCalendarAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.Type == SimklCalendarItemType.Tv && item.Title == "Simkl Show");
        Assert.Contains(items, item => item.Type == SimklCalendarItemType.MovieRelease && item.Title == "Simkl Movie");
        Assert.Contains(handler.Requests, request => request.Uri.AbsolutePath == "/calendar/tv.json");
        Assert.Contains(handler.Requests, request => request.Uri.AbsolutePath == "/calendar/movie_release.json");
    }

    [Fact]
    public async Task GetCalendarAsync_SkipsRequestsWhenClientIdIsMissing()
    {
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Simkl calendar should not be called without a client ID."));
        var client = CreateClient(handler, clientId: "");

        var items = await client.GetCalendarAsync(
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 10),
            CancellationToken.None);

        Assert.Empty(items);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetCalendarAsync_AMonthWithoutAFileIsEmpty()
    {
        var currentExists = true;
        var handler = new StubHttpMessageHandler(request => currentExists && !request.RequestUri!.AbsolutePath.Contains("/2023/", StringComparison.Ordinal)
            ? StubHttpMessageHandler.Json("[]")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient(handler);

        Assert.Empty(await client.GetCalendarAsync(new(2023, 1, 2), new(2023, 1, 8), TestContext.Current.CancellationToken));

        Assert.Contains(handler.Requests, request => request.Uri.AbsolutePath == "/calendar/2023/1/tv.json");
        // Without the file of the coming weeks something is really wrong.
        currentExists = false;
        await Assert.ThrowsAnyAsync<Exception>(() => CreateClient(handler)
            .GetCalendarAsync(new(2023, 1, 2), new(2023, 1, 8), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetCalendarAsync_BoundsFeedScopedCalendarCache()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("[]"));
        var client = CreateClient(handler);

        for (var offset = 0; offset < 5; offset++)
        {
            var day = new DateOnly(2020, 1, 1).AddMonths(offset);
            await client.GetCalendarAsync(day, day, CancellationToken.None);
        }

        Assert.Equal(12, handler.Requests.Count);

        await client.GetCalendarAsync(new(2020, 1, 1), new(2020, 1, 1), CancellationToken.None);

        Assert.Equal(14, handler.Requests.Count);
    }

    private static SimklClient CreateClient(
        StubHttpMessageHandler handler,
        string accessToken = "test-access-token",
        string clientId = "test-client-id")
    {
        return new SimklClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.simkl.com/") },
            Microsoft.Extensions.Options.Options.Create(new SimklOptions
            {
                Enabled = true,
                ClientId = clientId,
                ClientSecret = "test-client-secret",
                AccessToken = accessToken,
                MinimumActivityCheckMinutes = 0
            }));
    }

}
