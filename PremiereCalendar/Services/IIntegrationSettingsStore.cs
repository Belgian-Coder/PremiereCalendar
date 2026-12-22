using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public interface IIntegrationSettingsStore
{
    Task<IntegrationSettings> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves settings that were read from this store and gives them the new <see cref="IntegrationSettings.Revision"/>.
    /// </summary>
    /// <exception cref="SettingsChangedException">Something else was saved after these settings were read. Nothing is saved.</exception>
    Task SaveAsync(IntegrationSettings settings, CancellationToken cancellationToken = default);
}

public sealed class SettingsChangedException() : InvalidOperationException(
    "The settings were changed on another page in the meantime. Nothing was saved. Try again.");
