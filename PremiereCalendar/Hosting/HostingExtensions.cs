using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using PremiereCalendar.Options;

namespace PremiereCalendar.Hosting;

public static class HostingExtensions
{
    public static IServiceCollection AddHostingHardening(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // Only consume forwarded headers from explicitly configured proxies/networks.
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Add(System.Net.IPAddress.Loopback);
            options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
            foreach (var proxy in configuration.GetSection("Hosting:ForwardedProxies").Get<string[]>() ?? [])
            {
                if (System.Net.IPAddress.TryParse(proxy, out var address)) options.KnownProxies.Add(address);
            }
        });
        AddPersistentDataProtection(services, configuration);
        services.AddSingleton<IValidateOptions<AppDatabaseOptions>>(new AppDatabaseOptionsValidator(configuration));
        services.AddOptions<AppDatabaseOptions>().Bind(configuration.GetSection("AppDatabase"))
            // Relative password file paths (appsettings.Development.json) resolve against the content root.
            .PostConfigure<IServiceProvider>((options, serviceProvider) => options.PasswordFile =
                AppDatabasePaths.ResolvePasswordFile(options.PasswordFile, serviceProvider.GetService<IHostEnvironment>()?.ContentRootPath))
            .ValidateOnStart();
        services.AddOptions<ImageCacheOptions>().Bind(configuration.GetSection("ImageCache"))
            .Validate(o => !o.Enabled || (o.MaxBytes > 0 && o.MaxConcurrentDownloads > 0 && o.MaxConcurrentDecodes > 0 && o.AllowedHosts.Length > 0 && o.AllowedHosts.All(host => !string.IsNullOrWhiteSpace(host))),
                "Enabled image cache requires positive limits and at least one allowed host")
            .ValidateOnStart();
        return services;
    }

    // The keys behind the antiforgery tokens live in the data folder, so a page left open still works after the container
    // was replaced. Without this they stay inside the container and every release makes new ones.
    private static void AddPersistentDataProtection(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection().SetApplicationName("PremiereCalendar");
        services.AddOptions<KeyManagementOptions>().Configure<IHostEnvironment, ILoggerFactory>((options, host, loggers) =>
        {
            var path = Path.GetFullPath(
                configuration["DataProtection:KeyDirectory"] is { Length: > 0 } configured ? configured : "App_Data/keys",
                host.ContentRootPath);
            try
            {
                var directory = Directory.CreateDirectory(path);
                if (!OperatingSystem.IsWindows())
                    directory.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                options.XmlRepository = new FileSystemXmlRepository(directory, loggers);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The app still works; only pages left open then need a reload after an update.
                loggers.CreateLogger(typeof(HostingExtensions)).LogWarning(ex, "The key folder cannot be used, so keys are not kept.");
            }
        });
    }

    public static IApplicationBuilder UseHostingHardening(this IApplicationBuilder app)
    {
        app.UseForwardedHeaders();
        app.Use(async (context, next) =>
        {
            // Set as the response starts: the error handler clears headers set earlier. An endpoint's own policy stays.
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                headers.TryAdd("Content-Security-Policy",
                    "default-src 'self'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'; " +
                    "script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; " +
                    "img-src 'self' data: blob: https:; font-src 'self' data:; connect-src 'self' https: ws: wss:;");
                return Task.CompletedTask;
            });
            await next();
        });
        return app;
    }
}
