using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using PremiereCalendar.Hosting;

namespace PremiereCalendar.IntegrationTests;

public sealed class HostingHardeningTests
{
    [Fact]
    public async Task TheErrorPageKeepsTheSecurityHeaders()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseHostingHardening();
        app.UseExceptionHandler(error => error.Run(context => context.Response.WriteAsync("failed")));
        app.Run(_ => throw new InvalidOperationException("broken page"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }
}
