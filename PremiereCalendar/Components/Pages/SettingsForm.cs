using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public enum SecretField
{
    SonarrApiKey,
    RadarrApiKey,
    TmdbBearerToken,
    TraktClientId,
    WatchmodeApiKey,
    SimklClientId,
    SimklClientSecret,
    SimklAccessToken,
    OmdbApiKey,
    FanartApiKey,
    TheTvdbApiKey
}

/// <summary>
/// What one open Settings page shows and what was changed on it. Only the person at that page changes a form. Values that were
/// saved elsewhere never enter it: reloading or importing makes a new form, and the old one, with its late input, is dropped.
/// </summary>
public sealed class SettingsForm
{
    // Compared by reference: the same action done again during a save is a new edit, so it stays after that save.
    private sealed class SecretEdit(string? draft, bool cleared)
    {
        public string? Draft { get; } = draft;
        public bool Cleared { get; } = cleared;
    }

    public sealed class PendingSave
    {
        internal PendingSave(IntegrationSettings values, IReadOnlyList<string> notices, object secrets, int edits) =>
            (Values, Notices, Secrets, Edits) = (values, notices, secrets, edits);

        /// <summary>The complete settings to store, with the revision they are based on.</summary>
        public IntegrationSettings Values { get; }
        public IReadOnlyList<string> Notices { get; }
        internal object Secrets { get; }
        internal int Edits { get; }
    }

    private readonly Dictionary<SecretField, SecretEdit> _secrets = [];
    private IntegrationSettings _stored;
    private long _revision;
    private int _edits;
    private int _savedEdits;

    public SettingsForm(IntegrationSettings stored)
    {
        TvmazeScheduleCountries = string.Join(", ", stored.Sources.Tvmaze.ScheduleCountries);
        WatchmodeRegions = string.Join(", ", stored.Sources.Watchmode.Regions);
        _revision = stored.Revision;
        // As a save writes them. Otherwise a default that another page only wrote down looks like a change.
        _stored = stored.Copy();
        Normalize(_stored);
        Values = _stored.Copy();
        (_sonarrChoicesUrl, _radarrChoicesUrl) = (_stored.Sonarr.BaseUrl, _stored.Radarr.BaseUrl);
        EditContext = new EditContext(Values);
        EditContext.OnFieldChanged += (_, _) => MarkChanged();
    }

    /// <summary>The ordinary fields as shown. Its secrets are not used: see <see cref="ShownSecret"/> and <see cref="Draft"/>.</summary>
    public IntegrationSettings Values { get; }
    public EditContext EditContext { get; }
    public string TvmazeScheduleCountries { get; set; }
    public string WatchmodeRegions { get; set; }

    public bool HasUnsavedChanges => _edits != _savedEdits;

    public void MarkChanged() => _edits++;

    // ---- Choices of Sonarr and Radarr. They only fit the server they came from. ----

    private static readonly ArrConnectionOptions NoOptions = new([], []);
    // The address the chosen folder and profile were picked for.
    private string _sonarrChoicesUrl;
    private string _radarrChoicesUrl;
    private (string Url, ArrConnectionOptions Options) _sonarrOptions = ("", NoOptions);
    private (string Url, ArrConnectionOptions Options) _radarrOptions = ("", NoOptions);

    /// <summary>True when an address changed and its server was not asked yet whether it offers the chosen folder and profile.</summary>
    public bool ChoicesNeedCheck => SonarrChoicesNeedCheck || RadarrChoicesNeedCheck;
    public bool SonarrChoicesNeedCheck => !SecretHostBinding.SameBaseUrl(Values.Sonarr.BaseUrl, _sonarrChoicesUrl);
    public bool RadarrChoicesNeedCheck => !SecretHostBinding.SameBaseUrl(Values.Radarr.BaseUrl, _radarrChoicesUrl);

    /// <summary>True when the saved address is replaced by another one. Ask before the save completes.</summary>
    public bool SonarrAddressChanged(IntegrationSettings saving) => Moved(_stored.Sonarr.BaseUrl, saving.Sonarr.BaseUrl,
        _stored.Sonarr.RootFolderPath, _stored.Sonarr.QualityProfileId);
    public bool RadarrAddressChanged(IntegrationSettings saving) => Moved(_stored.Radarr.BaseUrl, saving.Radarr.BaseUrl,
        _stored.Radarr.RootFolderPath, _stored.Radarr.QualityProfileId);
    // A first setup has neither an address nor a choice that another server could mean differently.
    private static bool Moved(string saved, string shown, string folder, int? profile) =>
        !SecretHostBinding.SameBaseUrl(saved, shown)
        && (!string.IsNullOrWhiteSpace(saved) || !string.IsNullOrWhiteSpace(folder) || profile is not null);

    public ArrConnectionOptions SonarrOptions => OptionsFor(Values.Sonarr.BaseUrl, _sonarrOptions);
    public ArrConnectionOptions RadarrOptions => OptionsFor(Values.Radarr.BaseUrl, _radarrOptions);

    private static ArrConnectionOptions OptionsFor(string url, (string Url, ArrConnectionOptions Options) loaded) =>
        SecretHostBinding.SameBaseUrl(url, loaded.Url) ? loaded.Options : NoOptions;

    /// <summary>Offers these choices and takes the first one where nothing was chosen yet. That is a change to save.</summary>
    public void UseSonarrOptions(ArrConnectionOptions options)
    {
        _sonarrOptions = (Values.Sonarr.BaseUrl, options);
        var moved = !SecretHostBinding.SameBaseUrl(Values.Sonarr.BaseUrl, _sonarrChoicesUrl);
        var before = (Values.Sonarr.RootFolderPath, Values.Sonarr.QualityProfileId);
        Values.Sonarr.RootFolderPath = FolderOf(Values.Sonarr.RootFolderPath, options, moved);
        Values.Sonarr.QualityProfileId = ProfileOf(Values.Sonarr.QualityProfileId, options, moved);
        // The choices now belong to this address.
        _sonarrChoicesUrl = Values.Sonarr.BaseUrl;
        if (before != (Values.Sonarr.RootFolderPath, Values.Sonarr.QualityProfileId)) MarkChanged();
    }

    /// <inheritdoc cref="UseSonarrOptions"/>
    public void UseRadarrOptions(ArrConnectionOptions options)
    {
        _radarrOptions = (Values.Radarr.BaseUrl, options);
        var moved = !SecretHostBinding.SameBaseUrl(Values.Radarr.BaseUrl, _radarrChoicesUrl);
        var before = (Values.Radarr.RootFolderPath, Values.Radarr.QualityProfileId);
        Values.Radarr.RootFolderPath = FolderOf(Values.Radarr.RootFolderPath, options, moved);
        Values.Radarr.QualityProfileId = ProfileOf(Values.Radarr.QualityProfileId, options, moved);
        // The choices now belong to this address.
        _radarrChoicesUrl = Values.Radarr.BaseUrl;
        if (before != (Values.Radarr.RootFolderPath, Values.Radarr.QualityProfileId)) MarkChanged();
    }

    // A typed folder or an old profile stays, except after a change of address: what the new server does not offer is replaced.
    private static string FolderOf(string path, ArrConnectionOptions options, bool moved) =>
        !string.IsNullOrWhiteSpace(path) && (!moved || options.RootFolders.Count == 0
            || options.RootFolders.Any(folder => folder.Path.TrimEnd('/', '\\') == path.TrimEnd('/', '\\')))
            ? path
            : options.RootFolders.FirstOrDefault()?.Path ?? "";

    private static int? ProfileOf(int? id, ArrConnectionOptions options, bool moved) =>
        id is not null && (!moved || options.QualityProfiles.Count == 0 || options.QualityProfiles.Any(profile => profile.Id == id))
            ? id
            : options.QualityProfiles.FirstOrDefault()?.Id;

    // ---- Secrets. A stored one is never shown; a typed one stays here until it is saved. ----

    /// <summary>The typed value that waits to be saved, or null.</summary>
    public string? Draft(SecretField field) => _secrets.GetValueOrDefault(field)?.Draft;

    /// <summary>The stored value, or nothing when it was cleared on this page.</summary>
    public string ShownSecret(SecretField field) =>
        _secrets.GetValueOrDefault(field) is { Cleared: true } ? "" : GetSecret(_stored, field);

    public void TypeSecret(SecretField field, string? value)
    {
        var cleared = _secrets.GetValueOrDefault(field) is { Cleared: true };
        if (IntegrationSettingsStore.CleanCredential(value ?? "").Length > 0) _secrets[field] = new SecretEdit(value, cleared);
        else if (cleared) _secrets[field] = new SecretEdit(null, true);
        else if (!_secrets.Remove(field)) return;
        MarkChanged();
    }

    public void ClearSecret(SecretField field)
    {
        _secrets[field] = new SecretEdit(null, true);
        MarkChanged();
    }

    /// <summary>
    /// True when the address or client ID that a stored secret was made for was changed on this page. That secret is then
    /// neither sent nor kept.
    /// </summary>
    public bool OwnerChanged(SecretField field) => field switch
    {
        SecretField.SonarrApiKey => !SecretHostBinding.SameBaseUrl(Values.Sonarr.BaseUrl, _stored.Sonarr.BaseUrl),
        SecretField.RadarrApiKey => !SecretHostBinding.SameBaseUrl(Values.Radarr.BaseUrl, _stored.Radarr.BaseUrl),
        SecretField.SimklAccessToken => EffectiveSecret(SecretField.SimklClientId) != _stored.Sources.Simkl.ClientId.Trim(),
        _ => false
    };

    /// <summary>The value a save or a connection test uses: the typed one, otherwise the stored one.</summary>
    public string EffectiveSecret(SecretField field) =>
        IntegrationSettingsStore.CleanCredential(Draft(field) ?? (OwnerChanged(field) ? "" : ShownSecret(field)));

    // ---- Saving ----

    /// <param name="overwriteRevision">The stored version to replace, when it is not the one this page was loaded from.</param>
    public PendingSave BeginSave(long? overwriteRevision = null)
    {
        var values = Values.Copy();
        values.Revision = overwriteRevision ?? _revision;
        Normalize(values);
        var notices = new List<string>();
        foreach (var field in Enum.GetValues<SecretField>())
        {
            SetSecret(values, field, EffectiveSecret(field));
            if (Draft(field) is null && OwnerChanged(field) && !string.IsNullOrWhiteSpace(ShownSecret(field)))
            {
                notices.Add(field switch
                {
                    SecretField.SonarrApiKey => "The Sonarr URL changed, so its saved API key was removed. Enter the API key again.",
                    SecretField.RadarrApiKey => "The Radarr URL changed, so its saved API key was removed. Enter the API key again.",
                    _ => "The SIMKL client ID changed, so its saved access token was removed. Connect SIMKL again."
                });
            }
        }

        return new PendingSave(values, notices, new Dictionary<SecretField, SecretEdit>(_secrets), _edits);
    }

    /// <summary>Everything in the save is stored now. What was changed after <see cref="BeginSave"/> stays an unsaved change.</summary>
    public void CompleteSave(PendingSave save)
    {
        _stored = save.Values.Copy();
        _revision = save.Values.Revision;
        foreach (var (field, edit) in (Dictionary<SecretField, SecretEdit>)save.Secrets)
        {
            if (ReferenceEquals(_secrets.GetValueOrDefault(field), edit)) _secrets.Remove(field);
        }

        _savedEdits = save.Edits;
    }

    /// <summary>
    /// The parts that hold other values in the store than when this page read or saved them last, and other values than
    /// <paramref name="save"/> would store. A part that already holds what this page saves needs no choice: another page made
    /// the same change, or an earlier save of this page was stored although its answer got lost.
    /// </summary>
    public IReadOnlyList<string> ChangedElsewhere(IntegrationSettings current, PendingSave save)
    {
        return Parts(new SettingsForm(current)._stored).Zip(Parts(_stored), Parts(save.Values))
            .Where(part => !Same(part.First.Value, part.Second.Value) && !Same(part.First.Value, part.Third.Value))
            .Select(part => part.First.Name)
            .ToArray();

        static bool Same(object left, object right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);

        static (string Name, object Value)[] Parts(IntegrationSettings settings) =>
        [
            ("Sonarr", settings.Sonarr), ("Radarr", settings.Radarr), ("TMDb", settings.Sources.Tmdb),
            ("TVmaze", settings.Sources.Tvmaze), ("Trakt", settings.Sources.Trakt), ("Watchmode", settings.Sources.Watchmode),
            ("SIMKL", settings.Sources.Simkl), ("OMDb", settings.Sources.Omdb), ("Fanart.tv", settings.Sources.Fanart),
            ("TheTVDB", settings.Sources.TheTvdb), ("Wikimedia", settings.Sources.Wikimedia)
        ];
    }

    // ---- The token that SIMKL returns for a code of this page ----

    /// <summary>The token edit at this moment, to tell later whether another one was made since.</summary>
    public object? SimklTokenEdit => _secrets.GetValueOrDefault(SecretField.SimklAccessToken);

    /// <summary>
    /// The returned token was stored. It replaces the token on this page, but not one that was typed or cleared after
    /// <paramref name="editBefore"/>.
    /// </summary>
    public void AcceptSimklToken(IntegrationSettings saved, object? editBefore)
    {
        var simkl = saved.Sources.Simkl;
        if (_stored.Sources.Simkl.ClientId.Trim() != simkl.ClientId.Trim()) return;

        _stored.Sources.Simkl.AccessToken = simkl.AccessToken;
        if (editBefore is not null && ReferenceEquals(SimklTokenEdit, editBefore)) _secrets.Remove(SecretField.SimklAccessToken);
    }

    private void Normalize(IntegrationSettings values)
    {
        values.Sonarr.BaseUrl = values.Sonarr.BaseUrl.Trim();
        values.Sonarr.RootFolderPath = values.Sonarr.RootFolderPath.Trim();
        values.Sonarr.SeriesType = TrimOr(values.Sonarr.SeriesType, "standard");
        values.Sonarr.Monitor = TrimOr(values.Sonarr.Monitor, "all");
        values.Sonarr.TagOnAdd = values.Sonarr.TagOnAdd.Trim();
        values.Radarr.BaseUrl = values.Radarr.BaseUrl.Trim();
        values.Radarr.RootFolderPath = values.Radarr.RootFolderPath.Trim();
        values.Radarr.MinimumAvailability = TrimOr(values.Radarr.MinimumAvailability, "released");
        values.Radarr.TagOnAdd = values.Radarr.TagOnAdd.Trim();
        values.Sources.Tvmaze.ScheduleCountries = CountryCodes(TvmazeScheduleCountries);
        values.Sources.Watchmode.Regions = CountryCodes(WatchmodeRegions);
        values.Sources.Watchmode.EnableReleaseDiscovery = false;
        if (values.Sources.Simkl.MinimumActivityCheckMinutes is null or <= 0) values.Sources.Simkl.MinimumActivityCheckMinutes = 30;

        static string TrimOr(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        static string[] CountryCodes(string value) =>
        [
            .. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => code.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
        ];
    }

    private static string GetSecret(IntegrationSettings settings, SecretField field) => field switch
    {
        SecretField.SonarrApiKey => settings.Sonarr.ApiKey,
        SecretField.RadarrApiKey => settings.Radarr.ApiKey,
        SecretField.TmdbBearerToken => settings.Sources.Tmdb.BearerToken,
        SecretField.TraktClientId => settings.Sources.Trakt.ClientId,
        SecretField.WatchmodeApiKey => settings.Sources.Watchmode.ApiKey,
        SecretField.SimklClientId => settings.Sources.Simkl.ClientId,
        SecretField.SimklClientSecret => settings.Sources.Simkl.ClientSecret,
        SecretField.SimklAccessToken => settings.Sources.Simkl.AccessToken,
        SecretField.OmdbApiKey => settings.Sources.Omdb.ApiKey,
        SecretField.FanartApiKey => settings.Sources.Fanart.ApiKey,
        SecretField.TheTvdbApiKey => settings.Sources.TheTvdb.ApiKey,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    private static void SetSecret(IntegrationSettings settings, SecretField field, string value)
    {
        switch (field)
        {
            case SecretField.SonarrApiKey: settings.Sonarr.ApiKey = value; break;
            case SecretField.RadarrApiKey: settings.Radarr.ApiKey = value; break;
            case SecretField.TmdbBearerToken: settings.Sources.Tmdb.BearerToken = value; break;
            case SecretField.TraktClientId: settings.Sources.Trakt.ClientId = value; break;
            case SecretField.WatchmodeApiKey: settings.Sources.Watchmode.ApiKey = value; break;
            case SecretField.SimklClientId: settings.Sources.Simkl.ClientId = value; break;
            case SecretField.SimklClientSecret: settings.Sources.Simkl.ClientSecret = value; break;
            case SecretField.SimklAccessToken: settings.Sources.Simkl.AccessToken = value; break;
            case SecretField.OmdbApiKey: settings.Sources.Omdb.ApiKey = value; break;
            case SecretField.FanartApiKey: settings.Sources.Fanart.ApiKey = value; break;
            case SecretField.TheTvdbApiKey: settings.Sources.TheTvdb.ApiKey = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }
}
