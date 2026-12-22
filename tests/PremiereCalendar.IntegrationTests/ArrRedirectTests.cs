using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PremiereCalendar.Hosting;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

/// <summary>Uses the HTTP client of the app and real sockets, because the default handler follows redirects by itself.</summary>
public sealed class ArrRedirectTests
{
    [Fact]
    public async Task ARedirectToAnotherServerDoesNotTakeTheApiKeyAlong()
    {
        using var other = new Server(_ => Json("[]"));
        using var sonarr = new Server(path => $"HTTP/1.1 302 Found\r\nLocation: {other.Url}{path.TrimStart('/')}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => LoadAsync(sonarr.Url));

        Assert.Contains(other.Url.TrimEnd('/'), error.Message, StringComparison.Ordinal);
        Assert.Empty(other.Requests);
        Assert.Contains("X-Api-Key: test-key", Assert.Single(sonarr.Requests.Take(1)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARedirectOnTheSameServerIsFollowed()
    {
        using var sonarr = new Server(path => path.StartsWith("/sonarr/", StringComparison.Ordinal)
            ? Json(path.EndsWith("rootfolder", StringComparison.Ordinal) ? """[{"id":1,"path":"/series"}]""" : "[]")
            : $"HTTP/1.1 307 Temporary Redirect\r\nLocation: /sonarr{path}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        var options = await LoadAsync(sonarr.Url);

        Assert.Equal("/series", Assert.Single(options.RootFolders).Path);
    }

    private static async Task<ArrConnectionOptions> LoadAsync(string url)
    {
        await using var services = new ServiceCollection().AddLogging().AddPremiereProviderClients().BuildServiceProvider();
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IArrIntegrationService));
        return await new ArrIntegrationService(client, null!, NullLogger<ArrIntegrationService>.Instance).GetSonarrOptionsAsync(
            new SonarrIntegrationSettings { Enabled = true, BaseUrl = url, ApiKey = "test-key" }, TestContext.Current.CancellationToken);
    }

    private static string Json(string body) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _requests = new();

        public Server(Func<string, string> answer)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _ = ServeAsync(answer);
        }

        public string Url { get; }
        public IReadOnlyCollection<string> Requests => _requests;

        private async Task ServeAsync(Func<string, string> answer)
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var text = "";
                    while (!text.Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) break;
                        text += Encoding.ASCII.GetString(buffer, 0, read);
                    }

                    if (text.Length == 0) continue;
                    _requests.Enqueue(text);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer(text.Split(' ')[1])));
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException or IOException or InvalidOperationException)
            {
                // The test is over.
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
