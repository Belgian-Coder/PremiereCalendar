using Microsoft.Extensions.Caching.Memory;
using System.Net;
using PremiereCalendar.IntegrationTests.Support;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

public sealed class WikimediaClientIntegrationTests
{
    [Fact]
    public async Task GetReusableImageUrlAsync_ReadsWikidataImageAndRequiresCommonsMetadata()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == "www.wikidata.org")
            {
                return StubHttpMessageHandler.Json(
                    """
                    {
                      "entities": {
                        "Q123": {
                          "claims": {
                            "P18": [
                              {
                                "mainsnak": {
                                  "datavalue": { "value": "Reusable poster.jpg" }
                                }
                              }
                            ]
                          }
                        }
                      }
                    }
                    """);
            }

            return StubHttpMessageHandler.Json(
                """
                {
                  "query": {
                    "pages": {
                      "1": {
                        "imageinfo": [
                          {
                            "url": "https://upload.wikimedia.org/wikipedia/commons/reusable-poster.jpg",
                            "extmetadata": {
                              "LicenseShortName": { "value": "CC BY-SA 4.0" },
                              "UsageTerms": { "value": "Creative Commons Attribution-Share Alike 4.0" }
                            }
                          }
                        ]
                      }
                    }
                  }
                }
                """);
        });
        var client = new WikimediaClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new WikimediaOptions
            {
                Enabled = true,
                CommonsApiUrl = "https://commons.wikimedia.org/w/api.php"
            }));

        var imageUrl = await client.GetReusableImageUrlAsync("Q123", CancellationToken.None);

        Assert.Equal("https://upload.wikimedia.org/wikipedia/commons/reusable-poster.jpg", imageUrl);
        Assert.Contains(handler.Requests, request => request.Uri.Host == "www.wikidata.org");
        Assert.Contains(handler.Requests, request => request.Uri.Host == "commons.wikimedia.org");
    }

    [Fact]
    public async Task GetReusableImageUrlAsync_PrefersTheThumbnailOverALargeOriginal()
    {
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(request.RequestUri!.Host == "www.wikidata.org"
            ? """{"entities":{"Q123":{"claims":{"P18":[{"mainsnak":{"datavalue":{"value":"Large.jpg"}}}]}}}}"""
            : request.RequestUri.Query.Contains("iiurlwidth=1280", StringComparison.Ordinal)
                ? """{"query":{"pages":{"1":{"imageinfo":[{"url":"https://upload.wikimedia.org/large.jpg","thumburl":"https://upload.wikimedia.org/thumb/1280px-large.jpg","extmetadata":{"LicenseShortName":{"value":"CC0"}}}]}}}}"""
                : """{"query":{"pages":{"1":{"imageinfo":[{"url":"https://upload.wikimedia.org/large.jpg","extmetadata":{"LicenseShortName":{"value":"CC0"}}}]}}}}"""));
        var client = new WikimediaClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new WikimediaOptions
            {
                Enabled = true,
                CommonsApiUrl = "https://commons.wikimedia.org/w/api.php"
            }));

        var imageUrl = await client.GetReusableImageUrlAsync("Q123", CancellationToken.None);

        Assert.Equal("https://upload.wikimedia.org/thumb/1280px-large.jpg", imageUrl);
    }

    [Fact]
    public async Task GetReusableImageUrlAsync_ReturnsNullWhenHttpClientTimesOutWithoutCallerCancellation()
    {
        var handler = new StubHttpMessageHandler(_ => throw new TaskCanceledException("Simulated HTTP timeout."));
        var client = new WikimediaClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new WikimediaOptions
            {
                Enabled = true,
                CommonsApiUrl = "https://commons.wikimedia.org/w/api.php"
            }));

        var imageUrl = await client.GetReusableImageUrlAsync("Q123", CancellationToken.None);

        Assert.Null(imageUrl);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetRottenTomatoesIdAsync_ReadsP1258Identifier()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            """
            {
              "entities": {
                "Q123": {
                  "claims": {
                    "P1258": [
                      {
                        "mainsnak": {
                          "datavalue": { "value": "m/corporate_retreat" }
                        }
                      }
                    ]
                  }
                }
              }
            }
            """));
        var client = new WikimediaClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new WikimediaOptions
            {
                Enabled = true,
                CommonsApiUrl = "https://commons.wikimedia.org/w/api.php"
            }));

        var rottenTomatoesId = await client.GetRottenTomatoesIdAsync("Q123", CancellationToken.None);

        Assert.Equal("m/corporate_retreat", rottenTomatoesId);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("deprecated=wrong normal=right", "right")]
    [InlineData("normal=older preferred=current", "current")]
    [InlineData("deprecated=wrong", null)]
    [InlineData("normal=older preferred=", null)]
    [InlineData("preferred= normal=older", null)]
    [InlineData("normal= normal=known", "known")]
    public async Task GetRottenTomatoesIdAsync_FollowsTheWikidataRank(string statements, string? expected)
    {
        var claims = statements.Split(' ').Select(statement => statement.Split('=')).Select(parts =>
            new { rank = parts[0], mainsnak = parts[1].Length == 0 ? (object)new { snaktype = "novalue" }
                : new { snaktype = "value", datavalue = new { value = parts[1] } } });
        var entities = new { entities = new { Q123 = new { claims = new { P1258 = claims } } } };
        var client = CreateClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(System.Text.Json.JsonSerializer.Serialize(entities))));

        var result = await client.GetRottenTomatoesIdResultAsync("Q123", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public async Task GetRottenTomatoesIdResultAsync_KeepsTheProviderFailure()
    {
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(10);
        var client = CreateClient(new StubHttpMessageHandler(_ => throw new ProviderRetryAfterException("wikimedia", retryAt)));

        var result = await client.GetRottenTomatoesIdResultAsync("Q123", TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(retryAt, result.Failure?.RetryAtUtc);
    }

    private static WikimediaClient CreateClient(StubHttpMessageHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
        new MemoryCache(new MemoryCacheOptions()),
        Microsoft.Extensions.Options.Options.Create(new WikimediaOptions { Enabled = true, CommonsApiUrl = "https://commons.wikimedia.org/w/api.php" }));

    [Fact]
    public async Task GetReusableImageUrlAsync_DoesNotCacheTransientWikidataFailureAsMissingImage()
    {
        var wikidataAttempts = 0;
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == "www.wikidata.org")
            {
                wikidataAttempts++;
                if (wikidataAttempts == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                return StubHttpMessageHandler.Json(
                    """
                    {
                      "entities": {
                        "Q123": {
                          "claims": {
                            "P18": [
                              {
                                "mainsnak": {
                                  "datavalue": { "value": "Recovered poster.jpg" }
                                }
                              }
                            ]
                          }
                        }
                      }
                    }
                    """);
            }

            return StubHttpMessageHandler.Json(
                """
                {
                  "query": {
                    "pages": {
                      "1": {
                        "imageinfo": [
                          {
                            "url": "https://upload.wikimedia.org/wikipedia/commons/recovered-poster.jpg",
                            "extmetadata": {
                              "LicenseShortName": { "value": "CC BY-SA 4.0" }
                            }
                          }
                        ]
                      }
                    }
                  }
                }
                """);
        });
        var client = new WikimediaClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new WikimediaOptions
            {
                Enabled = true,
                CommonsApiUrl = "https://commons.wikimedia.org/w/api.php"
            }));

        var failedImageUrl = await client.GetReusableImageUrlAsync("Q123", CancellationToken.None);
        var recoveredImageUrl = await client.GetReusableImageUrlAsync("Q123", CancellationToken.None);

        Assert.Null(failedImageUrl);
        Assert.Equal("https://upload.wikimedia.org/wikipedia/commons/recovered-poster.jpg", recoveredImageUrl);
        Assert.Equal(3, handler.Requests.Count);
    }    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "authentication_denied")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "http_failure")]
    public async Task ArtworkAdapterPreservesFailedWikidataOutcome(HttpStatusCode status, string reason)
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(status));
        var client = new WikimediaClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()), Microsoft.Extensions.Options.Options.Create(new WikimediaOptions { Enabled = true }));
        var provider = new WikimediaArtworkProvider(client);
        var result = await provider.GetArtworkWithStatusAsync(new(PremiereCalendar.Models.PremiereMediaType.Movie, 42, null, null, "Q123", "Example"), CancellationToken.None);
        Assert.False(result.Successful);
        Assert.Null(result.Value);
        Assert.Equal(reason, result.Failure?.Reason);
        Assert.Equal((int)status, result.Failure?.StatusCode);
    }

    [Fact]
    public async Task AnEntryThatWasMergedIntoAnotherOneIsFound()
    {
        const string claims = "\"claims\":{\"P1258\":[{\"mainsnak\":{\"datavalue\":{\"value\":\"m/found\"}}}]}";
        var handler = new StubHttpMessageHandler(request => StubHttpMessageHandler.Json(request.RequestUri!.AbsolutePath.Contains("EntityData", StringComparison.Ordinal)
            ? "{\"entities\":{\"Q9\":{\"id\":\"Q9\"," + claims + "}}}"
            : "{\"entities\":{\"Q1\":{\"id\":\"Q9\",\"redirects\":{\"from\":\"Q1\",\"to\":\"Q9\"}," + claims + "},\"Q2\":{\"id\":\"Q2\",\"claims\":{}}}}"));

        Assert.Equal("m/found", await CreateClient(handler).GetRottenTomatoesIdAsync("Q1", TestContext.Current.CancellationToken));

        var together = CreateClient(handler);
        var both = await Task.WhenAll(together.GetRottenTomatoesIdAsync("Q1", TestContext.Current.CancellationToken),
            together.GetRottenTomatoesIdAsync("Q2", TestContext.Current.CancellationToken));
        Assert.Equal(["m/found", null], both);
    }

    [Fact]
    public async Task VerifiedMissingImageClaimIsSuccessfulEmptyWhileMalformedEntityIsFailure()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{\"entities\":{\"Q123\":{\"claims\":{}}}}"));
        var client = new WikimediaClient(new HttpClient(handler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()), Microsoft.Extensions.Options.Options.Create(new WikimediaOptions { Enabled = true }));
        var absent = await client.GetReusableImageWithStatusAsync("Q123", CancellationToken.None);
        Assert.True(absent.Successful);
        Assert.Null(absent.Value);
        var malformedHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{}"));
        var malformed = new WikimediaClient(new HttpClient(malformedHandler) { BaseAddress = new Uri("https://www.wikidata.org/") },
            new MemoryCache(new MemoryCacheOptions()), Microsoft.Extensions.Options.Options.Create(new WikimediaOptions { Enabled = true }));
        Assert.False((await malformed.GetReusableImageWithStatusAsync("Q123", CancellationToken.None)).Successful);
    }

}
