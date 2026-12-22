using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public interface IIntegrationSettingsStore
{
    Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves what <paramref name="change"/> makes of the settings that are stored at that moment. The real store lets no
    /// other save in between, so two open pages cannot undo each other. Returning the same object saves nothing.
    /// </summary>
    async Task<IntegrationSettings> UpdateAsync(
        Func<IntegrationSettings, IntegrationSettings> change,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(cancellationToken);
        var updated = change(current);
        if (!ReferenceEquals(updated, current)) await SaveAsync(updated, cancellationToken);
        return updated;
    }
}
