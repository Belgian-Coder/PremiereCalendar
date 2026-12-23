using System.Net;

namespace PremiereCalendar.Hosting;

/// <summary>Follows redirects, and drops the key headers once a redirect leaves the provider's own address.</summary>
internal sealed class KeyedRedirectHandler : DelegatingHandler
{
    private static readonly string[] KeyHeaders = ["Authorization", "trakt-api-key", "simkl-api-key", "X-API-Key"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var origin = request.RequestUri!;
        for (var hop = 0; hop < 5 && request.Method == HttpMethod.Get
            && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location; hop++)
        {
            var target = new Uri(request.RequestUri!, location);
            // Never from https to plain http, as .NET itself.
            if (origin.Scheme == Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttps) break;
            var next = new HttpRequestMessage(HttpMethod.Get, target) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            var sameOrigin = Uri.Compare(origin, target, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase) == 0;
            foreach (var header in request.Headers)
            {
                if (sameOrigin || !KeyHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
                    next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            foreach (var option in request.Options) ((IDictionary<string, object?>)next.Options)[option.Key] = option.Value;
            response.Dispose();
            request = next;
            response = await base.SendAsync(request, cancellationToken);
        }

        return response;
    }
}
