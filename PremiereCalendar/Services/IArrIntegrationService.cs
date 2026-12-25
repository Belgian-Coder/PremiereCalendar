using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public interface IArrIntegrationService
{
    Task<ArrAddResult> AddAsync(PremiereItem item, CancellationToken cancellationToken = default);

    /// <summary>
    /// The titles that Sonarr or Radarr already has, kept for a few minutes unless <paramref name="fresh"/>.
    /// Never throws for a server that cannot be read: the last list stays.
    /// </summary>
    Task<ArrTitles> GetTitlesAsync(ArrIntegrationTarget target, bool fresh) => Task.FromResult(ArrTitles.Empty);

    Task<ArrConnectionOptions> GetSonarrOptionsAsync(
        SonarrIntegrationSettings settings,
        CancellationToken cancellationToken = default);

    Task<ArrConnectionOptions> GetRadarrOptionsAsync(
        RadarrIntegrationSettings settings,
        CancellationToken cancellationToken = default);
}
