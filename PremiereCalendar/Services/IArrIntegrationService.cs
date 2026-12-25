using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public interface IArrIntegrationService
{
    Task<ArrAddResult> AddAsync(PremiereItem item, CancellationToken cancellationToken = default);

    /// <summary>The titles that Sonarr and Radarr already have, kept for a few minutes. An unreachable server adds none.</summary>
    Task<ArrLibrary> GetLibraryAsync() => Task.FromResult(ArrLibrary.Empty);

    Task<ArrConnectionOptions> GetSonarrOptionsAsync(
        SonarrIntegrationSettings settings,
        CancellationToken cancellationToken = default);

    Task<ArrConnectionOptions> GetRadarrOptionsAsync(
        RadarrIntegrationSettings settings,
        CancellationToken cancellationToken = default);
}
