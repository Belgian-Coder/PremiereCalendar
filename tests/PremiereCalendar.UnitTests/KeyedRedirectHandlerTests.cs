using System.Net;
using PremiereCalendar.Hosting;

namespace PremiereCalendar.UnitTests;

public sealed class KeyedRedirectHandlerTests
{
    [Theory]
    [InlineData("https://api.example/next", true)]
    [InlineData("https://other.example/next", false)]
    [InlineData("https://api.example:8443/next", false)]
    public async Task TheKeyGoesOnlyToTheProvidersOwnAddress(string location, bool keyFollows)
    {
        var network = new RedirectingNetwork(location);
        using var client = new HttpClient(new KeyedRedirectHandler { InnerHandler = network });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example/calendar");
        request.Headers.Add("X-API-Key", "secret");
        request.Headers.Add("Accept-Language", "en");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Uri(location), network.Seen[1].Uri);
        Assert.Equal(keyFollows, network.Seen[1].HasKey);
        Assert.True(network.Seen[1].HasLanguage);
    }

    [Fact]
    public async Task ARedirectFromHttpsToHttpIsNotFollowed()
    {
        var network = new RedirectingNetwork("http://api.example/next");
        using var client = new HttpClient(new KeyedRedirectHandler { InnerHandler = network });

        using var response = await client.GetAsync("https://api.example/calendar", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Single(network.Seen);
    }

    private sealed class RedirectingNetwork(string location) : HttpMessageHandler
    {
        public List<(Uri Uri, bool HasKey, bool HasLanguage)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.RequestUri!, request.Headers.Contains("X-API-Key"), request.Headers.Contains("Accept-Language")));
            var response = new HttpResponseMessage(Seen.Count == 1 ? HttpStatusCode.Found : HttpStatusCode.OK);
            if (Seen.Count == 1) response.Headers.Location = new Uri(location);
            return Task.FromResult(response);
        }
    }
}
