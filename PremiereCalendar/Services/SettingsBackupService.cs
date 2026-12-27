using System.Text.Json;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public sealed class SettingsBackupService
{
    private static readonly string[] StatePrefixes = ["Calendar."];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IIntegrationSettingsStore _settingsStore;
    private readonly IAppStateStore _stateStore;
    private readonly TimeProvider _timeProvider;
    private readonly CalendarPresetService _presets;
    private readonly HiddenTitleService _hiddenTitles;

    public SettingsBackupService(
        IIntegrationSettingsStore settingsStore,
        IAppStateStore stateStore,
        TimeProvider timeProvider,
        CalendarPresetService? presets = null,
        HiddenTitleService? hiddenTitles = null)
    {
        _settingsStore = settingsStore;
        _stateStore = stateStore;
        _timeProvider = timeProvider;
        _presets = presets ?? new CalendarPresetService(stateStore, timeProvider);
        _hiddenTitles = hiddenTitles ?? new HiddenTitleService(stateStore);
    }

    private static bool IsVisitState(string key) => key.StartsWith(CalendarVisitChangeService.KeyPrefix, StringComparison.Ordinal);

    public async Task<string> ExportAsync(bool includeSecrets, CancellationToken cancellationToken)
    {
        var settings = await _settingsStore.GetAsync(cancellationToken);
        if (!includeSecrets)
        {
            settings = RedactSecrets(settings);
        }

        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prefix in StatePrefixes)
        {
            foreach (var entry in await _stateStore.GetValuesByPrefixAsync(prefix, cancellationToken))
            {
                // The record of what was seen would make the text too large to paste back.
                if (!IsVisitState(entry.Key)) state[entry.Key] = entry.Value;
            }
        }

        var backup = new SettingsBackupEnvelope(
            SchemaVersion: 1,
            ExportedUtc: _timeProvider.GetUtcNow(),
            IncludeSecrets: includeSecrets,
            Settings: settings,
            AppState: state.ToDictionary(entry => entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal));
        return JsonSerializer.Serialize(backup, JsonOptions);
    }

    /// <returns>User-facing notices, for example an Arr API key that was removed because its URL changed.</returns>
    public async Task<IReadOnlyList<string>> ImportAsync(string backupJson, CancellationToken cancellationToken)
    {
        SettingsBackupEnvelope backup;
        try
        {
            backup = JsonSerializer.Deserialize<SettingsBackupEnvelope>(backupJson, JsonOptions)
                ?? throw new InvalidOperationException("Backup file is invalid.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Backup file is invalid.", ex);
        }

        if (backup.SchemaVersion != 1)
        {
            throw new InvalidOperationException("Backup schema is not supported.");
        }

        if (backup.Settings is null)
        {
            throw new InvalidOperationException("Backup settings are missing.");
        }

        // An empty or partial settings object would otherwise deserialize into defaults and silently reset everything.
        EnsureSettingsSectionsPresent(backupJson);
        EnsureNoNullValues(backup.Settings);
        var importedState = ValidateImportedState(backup.AppState);
        // Checked before anything is saved: a damaged list would replace the presets with nothing.
        List<CalendarFilterPreset>? importedPresets = null;
        if (importedState.TryGetValue(CalendarPresetService.StorageKey, out var presetText)
            && (importedPresets = CalendarPresetService.TryRead(presetText)) is null)
        {
            throw new InvalidOperationException("The filter presets in the backup cannot be read. Nothing was imported.");
        }

        // A file made before names were unique can hold one twice.
        if (importedPresets is not null)
        {
            var named = new List<CalendarFilterPreset>();
            foreach (var preset in importedPresets)
                named.Add(preset with { Name = CalendarPresetService.FreeName(preset, named) });
            importedPresets = named;
            importedState[CalendarPresetService.StorageKey] = CalendarPresetService.Write(named);
        }

        if (importedState.TryGetValue(HiddenTitleService.StorageKey, out var hiddenText) && HiddenTitleService.Read(hiddenText) is null)
        {
            throw new InvalidOperationException("The hidden titles in the backup cannot be read. Nothing was imported.");
        }

        // A redacted backup carries blank secrets, and a full one may still leave some blank. Neither may erase
        // the secrets that are stored today; only a non-blank secret from an envelope that includes secrets replaces one.
        var notices = new List<string>();
        var current = await _settingsStore.GetAsync(cancellationToken);
        var settings = MergeSecrets(backup.Settings, current, useImportedSecrets: backup.IncludeSecrets, notices);
        settings.Revision = current.Revision;
        await _settingsStore.SaveAsync(settings, cancellationToken);
        try
        {
            // A file without this part says nothing about the saved filters, so they stay.
            if (backup.AppState is null) notices.Add("The file has no saved calendar filters; the ones saved here were kept.");
            else
            {
                await _presets.RunExclusiveAsync(() => _hiddenTitles.RunExclusiveAsync(async () =>
                {
                    // A file from before the first preset has no list of them; that is no wish to delete the ones saved since.
                    if (!importedState.ContainsKey(CalendarPresetService.StorageKey)
                        && await _stateStore.GetValueAsync(CalendarPresetService.StorageKey, cancellationToken) is { } presets)
                    {
                        importedState[CalendarPresetService.StorageKey] = presets;
                        notices.Add("The file has no filter presets; the ones saved here were kept.");
                    }
                    else if (importedPresets is not null
                        && await _stateStore.GetValueAsync(CalendarPresetService.StorageKey, cancellationToken) is { } savedText
                        && CalendarPresetService.TryRead(savedText) is { } saved)
                    {
                        // Presets saved since the export are not in the file; importing must not delete them.
                        var newer = saved.Where(preset => importedPresets.All(imported => imported.Id != preset.Id)).ToList();
                        // Two presets with one name cannot be told apart, so a kept one with a taken name gets a number.
                        for (var i = 0; i < newer.Count; i++)
                            newer[i] = newer[i] with { Name = CalendarPresetService.FreeName(newer[i], importedPresets.Concat(newer.Take(i))) };
                        if (newer.Count > 0)
                        {
                            importedState[CalendarPresetService.StorageKey] = CalendarPresetService.Write(importedPresets.Concat(newer));
                            notices.Add($"Filter presets saved here and not in the file were kept: {string.Join(", ", newer.Select(preset => preset.Name))}.");
                        }
                    }

                    // A saved list that cannot be read is about to be replaced; keep its text, as saving a preset does.
                    if (await _stateStore.GetValueAsync(CalendarPresetService.StorageKey, cancellationToken) is { } stored
                        && !string.IsNullOrWhiteSpace(stored) && CalendarPresetService.TryRead(stored) is null)
                    {
                        await _stateStore.SetValueAsync("Unreadable." + CalendarPresetService.StorageKey, stored, cancellationToken);
                        notices.Add("The filter presets saved here could not be read. A copy of them was kept in the database.");
                    }

                    // A list of hidden titles that cannot be read is kept aside before the import replaces it.
                    if (await _stateStore.GetValueAsync(HiddenTitleService.StorageKey, cancellationToken) is { } unread
                        && HiddenTitleService.Read(unread) is null)
                    {
                        await _stateStore.SetValueAsync("Unreadable." + HiddenTitleService.StorageKey, unread, cancellationToken);
                        notices.Add("The hidden titles saved here could not be read. A copy of them was kept in the database.");
                        // A file without a list is no wish to delete the one stored here.
                        importedState.TryAdd(HiddenTitleService.StorageKey, unread);
                    }

                    // A title hidden here stays hidden, also when the file is older than that.
                    if (await _stateStore.GetValueAsync(HiddenTitleService.StorageKey, cancellationToken) is { } savedHidden
                        && HiddenTitleService.Read(savedHidden) is { } hiddenHere)
                    {
                        var fromFile = HiddenTitleService.Read(importedState.GetValueOrDefault(HiddenTitleService.StorageKey)) ?? [];
                        importedState[HiddenTitleService.StorageKey] = HiddenTitleService.Write(
                            fromFile.Concat(hiddenHere)
                                .GroupBy(title => title.Key, StringComparer.Ordinal)
                                .Select(group => group.First() with { CandidateKey = group.Select(title => title.CandidateKey).FirstOrDefault(key => !string.IsNullOrEmpty(key)) }));
                    }

                    // Older files carry the record of what was seen. The one kept here stays as it is.
                    foreach (var key in importedState.Keys.Where(IsVisitState).ToArray()) importedState.Remove(key);
                    foreach (var entry in await _stateStore.GetValuesByPrefixAsync(CalendarVisitChangeService.KeyPrefix, cancellationToken))
                    {
                        importedState[entry.Key] = entry.Value;
                    }

                    await _stateStore.ReplaceValuesByPrefixAsync(StatePrefixes, importedState, cancellationToken);
                }, cancellationToken), cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The settings are stored already, so this import did not fail as a whole.
            notices.Add($"The settings were restored, but the saved calendar filters were not: {ex.Message} Import the backup again.");
        }

        return notices;
    }

    private static readonly string[] SourceSectionNames =
        ["tmdb", "tvmaze", "trakt", "omdb", "fanart", "theTvdb", "wikimedia", "watchmode", "simkl"];

    private static void EnsureSettingsSectionsPresent(string backupJson)
    {
        try
        {
            using var document = JsonDocument.Parse(backupJson);
            var settings = FindObject(document.RootElement, "settings")
                ?? throw new InvalidOperationException("Backup settings are missing.");
            if (FindObject(settings, "sonarr") is null
                || FindObject(settings, "radarr") is null
                || FindObject(settings, "sources") is not { } sources)
            {
                throw new InvalidOperationException("Backup settings are incomplete: sonarr, radarr and sources sections are required.");
            }

            // Every release that could write backups exported all nine source sections, so a missing or null one
            // means a hand-edited or truncated file that would silently reset that provider to defaults.
            var missing = SourceSectionNames.Where(name => FindObject(sources, name) is null).ToArray();
            if (missing.Length > 0)
            {
                throw new InvalidOperationException(
                    $"Backup settings are incomplete: missing source section(s) {string.Join(", ", missing)}.");
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Backup file is invalid.", ex);
        }
    }

    private static void EnsureNoNullValues(object section)
    {
        foreach (var property in section.GetType().GetProperties())
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var value = property.GetValue(section);
            var type = property.PropertyType;
            if (value is null)
            {
                if (type == typeof(string) || type.IsArray || (type.IsClass && type.Namespace == typeof(IntegrationSettings).Namespace))
                {
                    throw new InvalidOperationException($"Backup settings are invalid: '{property.Name}' must not be null.");
                }

                continue;
            }

            if (type.IsClass && type.Namespace == typeof(IntegrationSettings).Namespace)
            {
                EnsureNoNullValues(value);
            }
            else if (value is string[] items && items.Any(item => item is null))
            {
                throw new InvalidOperationException($"Backup settings are invalid: '{property.Name}' contains null entries.");
            }
        }
    }

    private static JsonElement? FindObject(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in parent.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.Object ? property.Value : null;
            }
        }

        return null;
    }

    private static string KeepOrReplace(string? imported, string? current, bool useImportedSecrets)
    {
        return useImportedSecrets && !string.IsNullOrWhiteSpace(imported)
            ? imported
            : current ?? "";
    }

    private static string KeepOrClearForUrl(
        string name,
        string? importedKey,
        string? importedBaseUrl,
        object? currentSettings,
        bool useImportedSecrets,
        List<string> notices)
    {
        var (currentKey, currentBaseUrl) = currentSettings switch
        {
            SonarrIntegrationSettings sonarr => (sonarr.ApiKey, sonarr.BaseUrl),
            RadarrIntegrationSettings radarr => (radarr.ApiKey, radarr.BaseUrl),
            _ => ("", "")
        };
        if (useImportedSecrets && !string.IsNullOrWhiteSpace(importedKey))
        {
            return importedKey;
        }

        // A stored key must never follow an imported URL to a different host.
        if (!string.IsNullOrWhiteSpace(currentKey) && !SecretHostBinding.SameBaseUrl(importedBaseUrl, currentBaseUrl))
        {
            notices.Add($"The imported {name} URL differs from the saved one, so the saved {name} API key was removed. Enter the API key again.");
            return "";
        }

        return currentKey ?? "";
    }

    private static IntegrationSettings MergeSecrets(
        IntegrationSettings imported,
        IntegrationSettings current,
        bool useImportedSecrets,
        List<string> notices)
    {
        var sources = imported.Sources ?? new SourceIntegrationSettings();
        var currentSources = current.Sources ?? new SourceIntegrationSettings();
        var currentTmdb = currentSources.Tmdb ?? new TmdbSourceSettings();
        var currentTrakt = currentSources.Trakt ?? new TraktSourceSettings();
        var currentOmdb = currentSources.Omdb ?? new OmdbSourceSettings();
        var currentFanart = currentSources.Fanart ?? new FanartSourceSettings();
        var currentTvdb = currentSources.TheTvdb ?? new TheTvdbSourceSettings();
        var currentWatchmode = currentSources.Watchmode ?? new WatchmodeSourceSettings();
        var currentSimkl = currentSources.Simkl ?? new SimklSourceSettings();
        var importedSonarr = imported.Sonarr ?? new SonarrIntegrationSettings();
        var importedRadarr = imported.Radarr ?? new RadarrIntegrationSettings();
        if (!useImportedSecrets)
        {
            // A redacted export leaves the login out of an address; that is the same server, not another one.
            importedSonarr = importedSonarr with { BaseUrl = KeepSavedLogin(importedSonarr.BaseUrl, current.Sonarr?.BaseUrl) };
            importedRadarr = importedRadarr with { BaseUrl = KeepSavedLogin(importedRadarr.BaseUrl, current.Radarr?.BaseUrl) };
        }

        // A SIMKL token only works with the client ID it was made for, so neither the saved nor the imported token is ever
        // stored with another client ID.
        var savedSimklId = (currentSimkl.ClientId ?? "").Trim();
        var simklClientId = KeepOrReplace(sources.Simkl?.ClientId, savedSimklId, useImportedSecrets).Trim();
        var savedSimklToken = simklClientId == savedSimklId ? currentSimkl.AccessToken : "";
        var importedSimklToken = simklClientId == (sources.Simkl?.ClientId ?? "").Trim() ? sources.Simkl?.AccessToken : "";
        var simklToken = KeepOrReplace(importedSimklToken, savedSimklToken, useImportedSecrets);
        if (string.IsNullOrWhiteSpace(simklToken)
            && !(string.IsNullOrWhiteSpace(currentSimkl.AccessToken) && (!useImportedSecrets || string.IsNullOrWhiteSpace(sources.Simkl?.AccessToken))))
        {
            notices.Add("The SIMKL client ID of the backup and the access token do not belong together, so no access token was kept. Connect SIMKL again.");
        }

        return imported with
        {
            Sonarr = importedSonarr with
            {
                ApiKey = KeepOrClearForUrl(
                    "Sonarr", importedSonarr.ApiKey, importedSonarr.BaseUrl, current.Sonarr, useImportedSecrets, notices)
            },
            Radarr = importedRadarr with
            {
                ApiKey = KeepOrClearForUrl(
                    "Radarr", importedRadarr.ApiKey, importedRadarr.BaseUrl, current.Radarr, useImportedSecrets, notices)
            },
            Sources = sources with
            {
                Tmdb = (sources.Tmdb ?? new TmdbSourceSettings()) with
                {
                    BearerToken = KeepOrReplace(sources.Tmdb?.BearerToken, currentTmdb.BearerToken, useImportedSecrets)
                },
                Trakt = (sources.Trakt ?? new TraktSourceSettings()) with
                {
                    ClientId = KeepOrReplace(sources.Trakt?.ClientId, currentTrakt.ClientId, useImportedSecrets)
                },
                Omdb = (sources.Omdb ?? new OmdbSourceSettings()) with
                {
                    ApiKey = KeepOrReplace(sources.Omdb?.ApiKey, currentOmdb.ApiKey, useImportedSecrets)
                },
                Fanart = (sources.Fanart ?? new FanartSourceSettings()) with
                {
                    ApiKey = KeepOrReplace(sources.Fanart?.ApiKey, currentFanart.ApiKey, useImportedSecrets)
                },
                TheTvdb = (sources.TheTvdb ?? new TheTvdbSourceSettings()) with
                {
                    ApiKey = KeepOrReplace(sources.TheTvdb?.ApiKey, currentTvdb.ApiKey, useImportedSecrets)
                },
                Watchmode = (sources.Watchmode ?? new WatchmodeSourceSettings()) with
                {
                    ApiKey = KeepOrReplace(sources.Watchmode?.ApiKey, currentWatchmode.ApiKey, useImportedSecrets)
                },
                Simkl = (sources.Simkl ?? new SimklSourceSettings()) with
                {
                    ClientId = simklClientId,
                    ClientSecret = KeepOrReplace(sources.Simkl?.ClientSecret, currentSimkl.ClientSecret, useImportedSecrets),
                    AccessToken = simklToken
                }
            }
        };
    }

    private static Dictionary<string, string> ValidateImportedState(IReadOnlyDictionary<string, string?>? appState)
    {
        var importedState = new Dictionary<string, string>(StringComparer.Ordinal);
        if (appState is null)
        {
            return importedState;
        }

        foreach (var entry in appState)
        {
            if (!StatePrefixes.Any(prefix => entry.Key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                continue;
            }

            if (entry.Value is null)
            {
                throw new InvalidOperationException("Backup state contains empty values.");
            }

            importedState[entry.Key] = entry.Value;
        }

        return importedState;
    }

    private static IntegrationSettings RedactSecrets(IntegrationSettings settings)
    {
        return settings with
        {
            Sonarr = settings.Sonarr with { ApiKey = "", BaseUrl = WithoutUserInfo(settings.Sonarr.BaseUrl) },
            Radarr = settings.Radarr with { ApiKey = "", BaseUrl = WithoutUserInfo(settings.Radarr.BaseUrl) },
            Sources = settings.Sources with
            {
                Tmdb = settings.Sources.Tmdb with { BearerToken = "" },
                Trakt = settings.Sources.Trakt with { ClientId = "" },
                Omdb = settings.Sources.Omdb with { ApiKey = "" },
                Fanart = settings.Sources.Fanart with { ApiKey = "" },
                TheTvdb = settings.Sources.TheTvdb with { ApiKey = "" },
                Watchmode = settings.Sources.Watchmode with { ApiKey = "" },
                Simkl = settings.Sources.Simkl with
                {
                    ClientId = "",
                    ClientSecret = "",
                    AccessToken = ""
                }
            }
        };
    }

    private static string KeepSavedLogin(string imported, string? saved)
        => saved is not null && WithoutUserInfo(saved) is var redacted && redacted != saved
            && SecretHostBinding.SameBaseUrl(imported, redacted) ? saved : imported;

    // A name and password typed into the address are secrets too.
    private static string WithoutUserInfo(string url)
    {
        // Read by hand: a password with # or ? in it, or an address without http://, does not parse as an address.
        var start = url.IndexOf("//", StringComparison.Ordinal);
        var prefix = start == 0 || start > 0 && url[start - 1] == ':' ? url[..(start + 2)] : "";
        var rest = url[prefix.Length..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        var at = authority.LastIndexOf('@');
        // Without one before the first / ? or #, an @ is part of a path, unless what stands there is no host and port.
        // With a colon outside the brackets of an IPv6 address it may be name:password, also when a number follows it.
        if (at < 0 && (rest.IndexOfAny(['?', '#']) >= 0 || authority.LastIndexOf(':') > authority.LastIndexOf(']'))) at = rest.LastIndexOf('@');
        return at < 0 ? url : prefix + rest[(at + 1)..];
    }
    private sealed record SettingsBackupEnvelope(
        int SchemaVersion,
        DateTimeOffset ExportedUtc,
        bool IncludeSecrets,
        IntegrationSettings? Settings,
        IReadOnlyDictionary<string, string?>? AppState);
}

/// <summary>Decides whether a saved Arr API key may be sent to a (possibly edited) base URL.</summary>
internal static class SecretHostBinding
{
    /// <summary>
    /// True when both URLs address the same endpoint. Compares parsed parts (scheme, IDNA host, effective port, user info,
    /// path, query) so look-alike Unicode hosts and explicit default ports are handled; unparseable URLs are never "the same"
    /// unless they are textually identical.
    /// </summary>
    public static bool SameBaseUrl(string? left, string? right)
    {
        var first = (left ?? "").Trim();
        var second = (right ?? "").Trim();
        if (first.Length == 0 && second.Length == 0)
        {
            return true;
        }

        if (first.Length == 0 || second.Length == 0)
        {
            return false;
        }

        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            return true;
        }

        if (!TryParse(first, out var a) || !TryParse(second, out var b))
        {
            return false;
        }

        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port
            && string.Equals(a.UserInfo, b.UserInfo, StringComparison.Ordinal)
            && string.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal)
            && string.Equals(a.Query, b.Query, StringComparison.Ordinal);
    }

    private static bool TryParse(string value, out Uri uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri!)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
