using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.JSInterop;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public partial class Settings
{
    private IntegrationSettings _settings = new();
    private ArrConnectionOptions _sonarrOptions = new([], []);
    private ArrConnectionOptions _radarrOptions = new([], []);
    private readonly List<ToastMessage> _toasts = [];
    private string _tvmazeScheduleCountries = "";
    private string _watchmodeRegions = "";
    private bool _isLoading = true;
    private bool _isSaving;
    private bool _isLoadingSonarr;
    private bool _isLoadingRadarr;
    private bool _isRequestingSimklPin;
    private bool _isCheckingSimklPin;
    private SimklConnection? _simklConnection;
    private string? _simklAuthorizationStatus;
    private string? _loadError;
    private string? _tmdbReturnUrl;
    private CancellationTokenSource? _simklPinPollingCancellation;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private EditContext? _editContext;
    private bool _isDirty;
    private bool _viewSyncLoaded;
    private bool _viewSyncEnabled;
    private bool _isSavingViewSync;
    private bool _isCreatingViewSyncGroup;
    private bool _isUngroupingViewSync;
    private bool _showTmdbRequiredNotice;
    private string _viewSyncDeviceId = "";
    private string _viewSyncDeviceName = "This browser";
    private string? _selectedViewSyncGroupId;
    private string _newViewSyncGroupName = "";
    private ViewSyncOverview? _viewSyncOverview;
    private IReadOnlyList<ViewSyncGroup> _viewSyncGroups = [];
    private IReadOnlyList<ViewSyncDevice> _viewSyncGroupDevices = [];
    private IReadOnlyList<ViewSyncGroupState> _viewSyncGroupStates = [];
    private IReadOnlyList<ViewSyncGroupOverview> _viewSyncGroupOverviews = [];
    private CacheInspectorSummary? _cacheSummary;
    private IReadOnlyList<BackgroundJobEvent> _jobEvents = [];
    private SourceHealthOverview? _sourceHealth;
    private SystemStatusSnapshot? _systemStatus;
    private bool _isBackfillingScores;
    private bool _isRepairingExternalIds;
    private string? _maintenanceResult;
    private string _backupJson = "";
    private bool _includeBackupSecrets;

    // Stored secrets are never rendered. Values typed into the write-only secret inputs live here
    // until Save replaces the stored value; a blank input keeps whatever is already stored.
    private readonly Dictionary<SecretField, string> _secretDrafts = [];
    private readonly SemaphoreSlim _simklCheckGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    // Cleared secrets that are not saved yet. Every other untouched secret keeps the value that is stored when this page saves.
    private readonly HashSet<SecretField> _clearedSecrets = [];
    // The client ID of a token that SIMKL returned but that could not be saved; it waits as a draft and is never rendered.
    private string? _unsavedSimklTokenClientId;
    private int _simklKeyEdits;

    private enum SecretField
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

    private string StoredSecret(SecretField field) => StoredSecret(_settings, field);

    private static string StoredSecret(IntegrationSettings settings, SecretField field) => field switch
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
        _ => ""
    };

    private static void StoreSecret(IntegrationSettings settings, SecretField field, string value)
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
        }
    }

    // The settings as this page last loaded or saved them. Only what differs from these is an edit of this page.
    private IntegrationSettings _loaded = new();

    // Persistent (until dismissed) notices: a removed Arr key must not vanish with the 3 second toast.
    private readonly List<string> _keyNotices = [];

    private void AddKeyNotice(string notice)
    {
        if (!_keyNotices.Contains(notice))
        {
            _keyNotices.Add(notice);
        }
    }

    // Values that only make sense together: a server with its key and choices, and the SIMKL keys. They are saved as a whole or
    // not at all, and a save never replaces what this page shows for them.
    private static readonly SecretField[] Sections = [SecretField.SonarrApiKey, SecretField.RadarrApiKey, SecretField.SimklAccessToken];

    // Sections that another page changed, with what was stored then. Only the buttons of the notice settle which version stays.
    private readonly Dictionary<SecretField, IntegrationSettings> _changedElsewhere = [];

    // How often a section was replaced by what is stored. Input and answers belong to the version they were made for: a new
    // number rebuilds the section, and everything that still arrives for an older number is ignored.
    private readonly Dictionary<SecretField, int> _versions = [];

    private static SecretField SectionOf(SecretField field) => SimklKeys.Contains(field) ? SecretField.SimklAccessToken : field;

    private int Version(SecretField field) => _versions.GetValueOrDefault(SectionOf(field));

    private string SectionKey(SecretField field) => $"{field}-{Version(field)}";

    private void StartNewVersion(SecretField field) => _versions[SectionOf(field)] = Version(field) + 1;

    private static string SectionName(SecretField field) => field switch
    {
        SecretField.SonarrApiKey => "Sonarr",
        SecretField.RadarrApiKey => "Radarr",
        _ => "SIMKL"
    };

    private string ChangedElsewhereText(SecretField field)
    {
        var stored = _changedElsewhere[field];
        var now = field switch
        {
            SecretField.SonarrApiKey => $" and is now {UrlText(stored.Sonarr.BaseUrl)}",
            SecretField.RadarrApiKey => $" and is now {UrlText(stored.Radarr.BaseUrl)}",
            _ => ""
        };
        return $"{SectionName(field)} was changed on another page{now}. " + (HasSectionEdits(field)
            ? $"Your {SectionName(field)} changes on this page are not saved."
            : "This page still shows the previous settings.");

        static string UrlText(string url) => string.IsNullOrWhiteSpace(url) ? "not set" : url;
    }

    private static bool SameSection(SecretField field, IntegrationSettings left, IntegrationSettings right) => field switch
    {
        SecretField.SonarrApiKey => IntegrationSettingsMerge.Same(left.Sonarr, right.Sonarr),
        SecretField.RadarrApiKey => IntegrationSettingsMerge.Same(left.Radarr, right.Radarr),
        _ => SameSimklKeys(left.Sources.Simkl, right.Sources.Simkl)
    };

    private static void CopySection(SecretField field, IntegrationSettings from, IntegrationSettings to)
    {
        if (field == SecretField.SonarrApiKey) to.Sonarr = from.Sonarr with { };
        else if (field == SecretField.RadarrApiKey) to.Radarr = from.Radarr with { };
        else foreach (var key in SimklKeys) StoreSecret(to, key, StoredSecret(from, key));
    }

    private bool HasSectionEdits(SecretField field) =>
        Enum.GetValues<SecretField>().Any(key => SectionOf(key) == field && (HasSecretDraft(key) || _clearedSecrets.Contains(key)))
        || field switch
        {
            SecretField.SonarrApiKey => !IntegrationSettingsMerge.Same(_settings.Sonarr, _loaded.Sonarr) && !IntegrationSettingsMerge.Same(_settings.Sonarr, _autoFilledSonarr),
            SecretField.RadarrApiKey => !IntegrationSettingsMerge.Same(_settings.Radarr, _loaded.Radarr) && !IntegrationSettingsMerge.Same(_settings.Radarr, _autoFilledRadarr),
            _ => false
        };

    /// <summary>
    /// Starts an action that replaces settings, but only when no other one is running. Waiting would let the click decide about
    /// something that was not on the page when it was made.
    /// </summary>
    private async Task<bool> TryStartReplacingAsync()
    {
        if (await _saveGate.WaitAsync(0)) return true;
        ShowToast(ToastKind.Info, "Settings are being saved", "Nothing was changed by this button. Choose it again in a moment.");
        return false;
    }

    // The second click of a double click can land on a notice that has just moved or changed.
    private static bool IsRepeatedClick(MouseEventArgs click) => click.Detail > 1;

    private async Task SaveMySectionAsync(SecretField field, IntegrationSettings shown, MouseEventArgs click)
    {
        if (_isSaving || IsRepeatedClick(click) || !await TryStartReplacingAsync()) return;
        await SaveAsync(field, shown);
    }

    /// <summary>Drops the edits of this page for one section and shows what is stored now.</summary>
    private async Task ShowSavedSectionAsync(SecretField field, MouseEventArgs click)
    {
        if (IsRepeatedClick(click) || !await TryStartReplacingAsync()) return;
        try
        {
            var edits = TakePendingEdits();
            var stored = await SettingsStore.GetAsync(_disposeCancellation.Token);

            // Input that is newer than the click stays; the notice then offers the choice again.
            if (!SameSectionEdits(field, edits, TakePendingEdits()) || !_changedElsewhere.Remove(field)) return;
            NormalizeSettings(stored);
            NormalizeSettings();
            foreach (var key in Enum.GetValues<SecretField>().Where(key => SectionOf(key) == field))
            {
                _secretDrafts.Remove(key);
                _clearedSecrets.Remove(key);
            }

            CopySection(field, stored, _loaded);
            CopySection(field, stored, _settings);
            StartNewVersion(field);
            if (field == SecretField.SonarrApiKey)
            {
                _sonarrOptions = new([], []);
                _autoFilledSonarr = null;
            }
            else if (field == SecretField.RadarrApiKey)
            {
                _radarrOptions = new([], []);
                _autoFilledRadarr = null;
            }
            else
            {
                _simklKeyEdits++;
                _unsavedSimklTokenClientId = null;
                StopSimklConnection(null);
            }

            _isDirty = HasUnsavedEdits;
            DismissIncompleteToast();
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Settings not loaded", ex.Message);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private bool HasUnsavedEdits =>
        _secretDrafts.Count > 0 || _clearedSecrets.Count > 0 || !IntegrationSettingsMerge.Same(_settings, _loaded);

    // The servers as they were after this page chose the first folder and profile itself; that is not an edit of the user.
    private SonarrIntegrationSettings? _autoFilledSonarr;
    private RadarrIntegrationSettings? _autoFilledRadarr;

    private void DismissKeyNotice(string notice) => _keyNotices.Remove(notice);

    private bool HasSecretDraft(SecretField field)
    {
        return _secretDrafts.TryGetValue(field, out var draft) && !string.IsNullOrWhiteSpace(draft);
    }

    /// <summary>True when an Arr base URL was edited away from the saved one, so the saved key must not follow it.</summary>
    private bool ArrUrlChanged(SecretField field) => field switch
    {
        SecretField.SonarrApiKey => !SecretHostBinding.SameBaseUrl(_settings.Sonarr.BaseUrl, _loaded.Sonarr.BaseUrl),
        SecretField.RadarrApiKey => !SecretHostBinding.SameBaseUrl(_settings.Radarr.BaseUrl, _loaded.Radarr.BaseUrl),
        _ => false
    };

    /// <summary>Shows freshly loaded settings; what this page changes from here on is an edit.</summary>
    private void ShowLoadedSettings(IntegrationSettings settings)
    {
        _settings = settings;
        HydrateDerivedSettingsFields();
        NormalizeSettings();
        HydrateDerivedSettingsFields();
        _loaded = IntegrationSettingsStore.CloneSettings(_settings);
        CreateEditContext();
    }

    /// <summary>The value a connection test should use: a newly typed secret, otherwise the stored one (never for a changed Arr URL).</summary>
    private string EffectiveSecret(SecretField field)
    {
        if (HasSecretDraft(field))
        {
            return _secretDrafts[field].Trim();
        }

        return ArrUrlChanged(field) ? "" : StoredSecret(field);
    }

    /// <summary>Everything that waits on this page at one moment, so that a save never mixes older and newer input.</summary>
    private sealed record PendingEdits(
        IntegrationSettings Page,
        Dictionary<SecretField, string> Drafts,
        HashSet<SecretField> Cleared,
        string? ReturnedTokenClientId)
    {
        public bool Has(SecretField field) => Drafts.ContainsKey(field) || Cleared.Contains(field);

        public string Resolve(SecretField field, string stored) =>
            Drafts.TryGetValue(field, out var draft) ? draft.Trim() : Cleared.Contains(field) ? "" : stored;
    }

    private PendingEdits TakePendingEdits() => new(
        IntegrationSettingsStore.CloneSettings(_settings),
        _secretDrafts.Where(entry => HasSecretDraft(entry.Key)).ToDictionary(),
        [.. _clearedSecrets],
        _unsavedSimklTokenClientId);

    private static bool SameSectionEdits(SecretField section, PendingEdits left, PendingEdits right) =>
        SameSection(section, left.Page, right.Page) && Enum.GetValues<SecretField>().Where(field => SectionOf(field) == section).All(field => SameSecretEdit(field, left, right));

    private static bool SameSecretEdit(SecretField field, PendingEdits left, PendingEdits right) =>
        left.Drafts.GetValueOrDefault(field) == right.Drafts.GetValueOrDefault(field) && left.Cleared.Contains(field) == right.Cleared.Contains(field);

    private static readonly SecretField[] SimklKeys =
        [SecretField.SimklClientId, SecretField.SimklClientSecret, SecretField.SimklAccessToken];

    private const string SimklStoppedHere = "Connecting stopped, because you changed a SIMKL key. Save and connect SIMKL again.";

    private const string SimklStoppedElsewhere = "Connecting stopped, because the SIMKL keys were changed on another page. Connect SIMKL again.";

    private const string IncompleteToastTitle = "Not everything was saved";

    /// <summary>A shown SIMKL code, with the saved keys it was made for and the key edits when Connect was chosen.</summary>
    private sealed record SimklConnection(SimklPinCodeResult Pin, SimklSourceSettings Keys, int KeyEdits);

    private void StopSimklConnection(string? status)
    {
        _simklConnection = null;
        StopSimklAuthorizationPolling();
        _simklAuthorizationStatus = status;
    }

    private void DismissIncompleteToast()
    {
        if (_changedElsewhere.Count == 0) _toasts.RemoveAll(toast => toast.Title == IncompleteToastTitle);
    }

    /// <summary>
    /// The stored settings with the edits of this page. What this page did not edit stays as it is stored now, because
    /// another open page or the SIMKL check can have changed it. A section that another page changed stays as stored too, unless
    /// the user chose this page's version (<paramref name="settle"/>) and it still is what the notice showed.
    /// </summary>
    private IntegrationSettings MergeWithStored(PendingEdits edits, IntegrationSettings stored, SecretField? settle, IntegrationSettings? shown, Dictionary<SecretField, IntegrationSettings> changedElsewhere, List<string> notices)
    {
        NormalizeSettings(stored);
        var next = IntegrationSettingsMerge.Apply(edits.Page, _loaded, stored);
        foreach (var field in Enum.GetValues<SecretField>()) StoreSecret(next, field, edits.Resolve(field, StoredSecret(stored, field)));
        foreach (var section in Sections)
        {
            var notice = StoreOwnSection(section);
            if (!SameSection(section, stored, _loaded) && !SameSection(section, stored, next)
                && !(settle == section && shown is not null && SameSection(section, stored, shown)))
            {
                CopySection(section, stored, next);
                changedElsewhere.Add(section, IntegrationSettingsStore.CloneSettings(stored));
            }
            else if (notice is not null)
            {
                notices.Add(notice);
            }
        }

        NormalizeSettings(next);
        return next;

        // The section as this page shows it: what it loaded, with its own edits.
        string? StoreOwnSection(SecretField section)
        {
            switch (section)
            {
                case SecretField.SonarrApiKey:
                    next.Sonarr = edits.Page.Sonarr with { ApiKey = ServerKey(section, edits.Page.Sonarr.BaseUrl, _loaded.Sonarr.BaseUrl, out var sonarrNotice) };
                    return sonarrNotice;
                case SecretField.RadarrApiKey:
                    next.Radarr = edits.Page.Radarr with { ApiKey = ServerKey(section, edits.Page.Radarr.BaseUrl, _loaded.Radarr.BaseUrl, out var radarrNotice) };
                    return radarrNotice;
                default:
                    foreach (var field in SimklKeys) StoreSecret(next, field, edits.Resolve(field, StoredSecret(_loaded, field)));
                    return DropSimklTokenOfOtherClient(edits, next.Sources.Simkl, _loaded.Sources.Simkl);
            }
        }

        // A saved key never follows a changed URL.
        string ServerKey(SecretField field, string pageUrl, string loadedUrl, out string? notice)
        {
            var key = StoredSecret(_loaded, field);
            notice = null;
            if (edits.Has(field) || SecretHostBinding.SameBaseUrl(pageUrl, loadedUrl)) return edits.Resolve(field, key);
            if (key.Length > 0) notice = $"The {SectionName(field)} URL changed, so its saved API key was removed. Enter the API key again.";
            return "";
        }
    }

    private static bool SameSimklKeys(SimklSourceSettings left, SimklSourceSettings right) =>
        (left.ClientId, left.ClientSecret, left.AccessToken) == (right.ClientId, right.ClientSecret, right.AccessToken);

    /// <summary>An access token only works with the client ID it was made for.</summary>
    private static string? DropSimklTokenOfOtherClient(PendingEdits edits, SimklSourceSettings next, SimklSourceSettings loaded)
    {
        var typed = edits.Drafts.ContainsKey(SecretField.SimklAccessToken);
        var clientId = typed ? edits.ReturnedTokenClientId ?? next.ClientId : loaded.ClientId;
        if (clientId == next.ClientId || next.AccessToken.Length == 0) return null;
        next.AccessToken = "";
        return "The SIMKL client ID changed, so its access token was removed. Connect SIMKL again.";
    }

    /// <summary>
    /// Saves the edits of this page; they only leave the pending state once the save succeeded. <paramref name="settle"/> is
    /// the section for which the user chose to replace what another page saved, as <paramref name="shown"/> in the notice; its
    /// button already holds the save gate.
    /// </summary>
    private async Task<SaveOutcome> PersistSettingsAsync(SecretField? settle = null, IntegrationSettings? shown = null)
    {
        // A SIMKL token can arrive while the page is saving; taking turns keeps the pending changes of both apart.
        if (settle is null) await _saveGate.WaitAsync();
        try
        {
            var notices = new List<string>();
            var changedElsewhere = new Dictionary<SecretField, IntegrationSettings>();
            NormalizeSettings();
            var edits = TakePendingEdits();
            var saved = await SettingsStore.UpdateAsync(stored => MergeWithStored(edits, stored, settle, shown, changedElsewhere, notices));

            NormalizeSettings();
            _changedElsewhere.Clear();
            foreach (var (section, stored) in changedElsewhere) _changedElsewhere.Add(section, stored);

            // Something changed on the page while the save ran is newer than what was saved, so it stays pending. So does
            // everything of a section that was not saved.
            foreach (var field in Enum.GetValues<SecretField>().Where(field => !changedElsewhere.ContainsKey(SectionOf(field))))
            {
                var draft = _secretDrafts.GetValueOrDefault(field);
                if (draft != edits.Drafts.GetValueOrDefault(field)) continue;
                _secretDrafts.Remove(field);
                if (edits.Cleared.Contains(field)) _clearedSecrets.Remove(field);
            }

            // The page keeps comparing with the version it shows, so a later save still sees what another page changed.
            var loaded = IntegrationSettingsStore.CloneSettings(saved);
            foreach (var section in changedElsewhere.Keys) CopySection(section, _loaded, loaded);
            var merged = IntegrationSettingsMerge.Apply(_settings, edits.Page, loaded);
            _loaded = loaded;

            // The form keeps its model object, so the page does not rebuild and lose the focus.
            if (!changedElsewhere.ContainsKey(SecretField.SonarrApiKey))
            {
                _settings.Sonarr = merged.Sonarr;
                _autoFilledSonarr = null;
            }
            else if (_autoFilledSonarr is not null && !HasSectionEdits(SecretField.SonarrApiKey))
            {
                // Another page chose, so the automatic choice of this page is not an unsaved change.
                _settings.Sonarr = _loaded.Sonarr with { };
                _autoFilledSonarr = null;
            }

            if (!changedElsewhere.ContainsKey(SecretField.RadarrApiKey))
            {
                _settings.Radarr = merged.Radarr;
                _autoFilledRadarr = null;
            }
            else if (_autoFilledRadarr is not null && !HasSectionEdits(SecretField.RadarrApiKey))
            {
                _settings.Radarr = _loaded.Radarr with { };
                _autoFilledRadarr = null;
            }

            _settings.Sources = merged.Sources;
            foreach (var field in Enum.GetValues<SecretField>())
            {
                StoreSecret(_settings, field, _clearedSecrets.Contains(field) ? "" : StoredSecret(_loaded, field));
            }

            if (_simklAuthorizationStatus is SimklStoppedHere or SimklStoppedElsewhere && !HasSectionEdits(SecretField.SimklAccessToken)) _simklAuthorizationStatus = null;
            if (_simklConnection is { } connection && !SameSimklKeys(saved.Sources.Simkl, connection.Keys)) StopSimklConnection(SimklStoppedElsewhere);
            HydrateDerivedSettingsFields();
            if (!_secretDrafts.ContainsKey(SecretField.SimklAccessToken)) ForgetUnsavedSimklToken();
            _isDirty = HasUnsavedEdits;
            foreach (var notice in notices) AddKeyNotice(notice);
            DismissIncompleteToast();
            return changedElsewhere.Keys.Any(HasSectionEdits) ? SaveOutcome.Incomplete
                : notices.Count + changedElsewhere.Count > 0 ? SaveOutcome.SavedWithNotice : SaveOutcome.Saved;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private enum SaveOutcome
    {
        Saved,
        SavedWithNotice,
        Incomplete
    }

    private void OnSecretChanged(SecretField field, string? value)
    {
        RememberSecretEdit(field);
        if (string.IsNullOrWhiteSpace(value))
        {
            _secretDrafts.Remove(field);
            return;
        }

        // A Clear stays remembered below the typed value, so emptying the field again does not bring the saved secret back.
        _secretDrafts[field] = value;
        _isDirty = true;
    }

    private void ClearSecret(SecretField field)
    {
        RememberSecretEdit(field);
        _secretDrafts.Remove(field);
        _clearedSecrets.Add(field);
        StoreSecret(_settings, field, "");
        _isDirty = true;
    }

    /// <summary>A typed or cleared token replaces a returned one that could not be saved.</summary>
    private void RememberSecretEdit(SecretField field)
    {
        if (!SimklKeys.Contains(field)) return;
        _simklKeyEdits++;
        if (field == SecretField.SimklAccessToken) ForgetUnsavedSimklToken();
        if (_simklConnection is not null) StopSimklConnection(SimklStoppedHere);
    }

    private void ForgetUnsavedSimklToken()
    {
        if (_unsavedSimklTokenClientId is not null) _simklAuthorizationStatus = null;
        _unsavedSimklTokenClientId = null;
    }

    private RenderFragment SecretInput(SecretField field, string label, string? id = null) => builder =>
    {
        var hasStored = !string.IsNullOrWhiteSpace(StoredSecret(field));
        var hasDraft = _secretDrafts.ContainsKey(field);
        var version = Version(field);

        builder.OpenElement(0, "input");
        if (id is not null)
        {
            builder.AddAttribute(1, "id", id);
        }

        builder.AddAttribute(2, "type", "password");
        builder.AddAttribute(3, "class", "settings-input");
        builder.AddAttribute(4, "aria-label", label);
        builder.AddAttribute(5, "autocomplete", "new-password");
        builder.AddAttribute(6, "placeholder", hasStored ? "Saved - type to replace" : "Not set");
        builder.AddAttribute(7, "value",
            field == SecretField.SimklAccessToken && _unsavedSimklTokenClientId is not null ? "" : _secretDrafts.GetValueOrDefault(field, ""));
        builder.AddAttribute(8, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(
            this,
            args =>
            {
                // The browser can still send input for the server or client this page showed before.
                if (version == Version(field)) OnSecretChanged(field, args.Value?.ToString());
            }));
        builder.CloseElement();

        var isServer = field is SecretField.SonarrApiKey or SecretField.RadarrApiKey;
        if ((hasStored || hasDraft) && ArrUrlChanged(field) || isServer && hasDraft && ServerUrl(field).Length == 0)
        {
            builder.OpenElement(19, "small");
            builder.AddAttribute(20, "class", "settings-help");
            builder.AddAttribute(21, "role", "status");
            builder.AddAttribute(22, "data-testid", $"secret-url-hint-{field}");
            builder.AddContent(23, hasDraft
                ? ServerUrl(field) is { Length: > 0 } url ? $"This API key goes to {url}." : "Enter the URL for this API key."
                : "URL changed \u2013 enter the API key again.");
            builder.CloseElement();
        }

        builder.OpenElement(9, "small");
        builder.AddAttribute(10, "class", "settings-help");
        builder.AddAttribute(11, "data-testid", $"secret-status-{field}");
        builder.AddContent(12, hasDraft
            ? "New value will replace the saved one when you save."
            : hasStored
                ? "Saved. Leave blank to keep it."
                : "Not set.");
        builder.CloseElement();

        if (hasStored || hasDraft)
        {
            builder.OpenElement(13, "button");
            builder.AddAttribute(14, "type", "button");
            builder.AddAttribute(15, "class", "tool-button compact-command");
            builder.AddAttribute(16, "aria-label", $"Clear {label}");
            builder.AddAttribute(17, "onclick", EventCallback.Factory.Create(this, () =>
            {
                if (version == Version(field)) ClearSecret(field);
            }));
            builder.AddContent(18, "Clear");
            builder.CloseElement();
        }
    };

    private string ServerUrl(SecretField field) =>
        (field == SecretField.SonarrApiKey ? _settings.Sonarr.BaseUrl : _settings.Radarr.BaseUrl).Trim();

    private bool HasSimklAccessToken => !string.IsNullOrWhiteSpace(_settings.Sources.Simkl.AccessToken);

    private string SimklConnectButtonText => HasSimklAccessToken ? "Reconnect SIMKL" : "Connect SIMKL";

    private string SettingsDirtyText => _isDirty ? "Unsaved changes" : "All changes saved";

    private string SettingsDirtyClass => _isDirty ? "settings-dirty dirty" : "settings-dirty clean";

    private string ViewSyncSaveButtonText
    {
        get
        {
            if (_isSavingViewSync)
            {
                return "Saving...";
            }

            return !_viewSyncEnabled && !string.IsNullOrWhiteSpace(_selectedViewSyncGroupId)
                ? "Add this browser"
                : "Save view sync";
        }
    }

    // The accessible name starts with the visible text, so voice control finds the button by what it shows.
    private string ViewSyncSaveButtonLabel => ViewSyncSaveButtonText + (_isSavingViewSync ? "" : ViewSyncSaveButtonText == "Add this browser" ? " to view sync" : " settings");

    private string SimklConnectionSummary
    {
        get
        {
            if (_simklConnection is not null)
            {
                return "Open SIMKL, enter the code, and leave this page open while it saves the token.";
            }

            return HasSimklAccessToken
                ? "Access token saved locally. Reconnect only if SIMKL access stops working."
                : "Connect once to let SIMKL sync state use an OAuth access token.";
        }
    }

    private string SimklStatusText
    {
        get
        {
            if (_simklConnection is not null)
            {
                return _simklAuthorizationStatus ?? "Waiting for authorization";
            }

            if (!string.IsNullOrWhiteSpace(_simklAuthorizationStatus))
            {
                return _simklAuthorizationStatus;
            }

            return HasSimklAccessToken ? "Connected" : "Not connected";
        }
    }

    private string SimklStatusClass
    {
        get
        {
            if (_simklConnection is not null)
            {
                return "pending";
            }

            if (!string.IsNullOrWhiteSpace(_simklAuthorizationStatus))
            {
                return "idle";
            }

            return HasSimklAccessToken ? "connected" : "idle";
        }
    }

    private RenderFragment StatusBadge(string name, ProviderAvailability status) => builder =>
    {
        builder.OpenElement(0, "span");
        builder.AddAttribute(1, "class", $"integration-status {status.CssClass}");
        builder.AddContent(2, $"{name}: {status.Text}");
        builder.CloseElement();
    };

    private ProviderAvailability ViewSyncProviderStatus()
    {
        if (!_viewSyncLoaded)
        {
            return new ProviderAvailability("Checking", "configured");
        }

        if (!_viewSyncEnabled)
        {
            return ProviderAvailability.Disabled;
        }

        return string.IsNullOrWhiteSpace(_selectedViewSyncGroupId)
            ? ProviderAvailability.NeedsSetup
            : ProviderAvailability.Online;
    }

    private ProviderAvailability SonarrProviderStatus()
    {
        if (!_settings.Sonarr.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        if (!CanLoadSonarrOptions())
        {
            return ProviderAvailability.NeedsSetup;
        }

        return HasLoadedOptions(_sonarrOptions) ? ProviderAvailability.Online : ProviderAvailability.Available;
    }

    private ProviderAvailability RadarrProviderStatus()
    {
        if (!_settings.Radarr.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        if (!CanLoadRadarrOptions())
        {
            return ProviderAvailability.NeedsSetup;
        }

        return HasLoadedOptions(_radarrOptions) ? ProviderAvailability.Online : ProviderAvailability.Available;
    }

    private ProviderAvailability TmdbProviderStatus()
    {
        return string.IsNullOrWhiteSpace(_settings.Sources.Tmdb.BearerToken)
            ? ProviderAvailability.NeedsSetup
            : ProviderAvailability.Available;
    }

    private ProviderAvailability TvmazeProviderStatus()
    {
        return _settings.Sources.Tvmaze.Enabled
            ? ProviderAvailability.Available
            : ProviderAvailability.Disabled;
    }

    private ProviderAvailability TraktProviderStatus()
    {
        return EnabledWithRequiredValue(_settings.Sources.Trakt.Enabled, _settings.Sources.Trakt.ClientId);
    }

    private ProviderAvailability WatchmodeAvailabilityProviderStatus()
    {
        return EnabledWithRequiredValue(
            _settings.Sources.Watchmode.Enabled && _settings.Sources.Watchmode.EnableAvailabilityEnrichment,
            _settings.Sources.Watchmode.ApiKey);
    }

    private ProviderAvailability SimklProviderStatus()
    {
        if (!_settings.Sources.Simkl.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        if (string.IsNullOrWhiteSpace(_settings.Sources.Simkl.ClientId)
            || string.IsNullOrWhiteSpace(_settings.Sources.Simkl.ClientSecret))
        {
            return ProviderAvailability.NeedsSetup;
        }

        return HasSimklAccessToken ? ProviderAvailability.Online : new ProviderAvailability("Needs auth", "needs-setup");
    }

    private ProviderAvailability OmdbProviderStatus()
    {
        return EnabledWithRequiredValue(_settings.Sources.Omdb.Enabled, _settings.Sources.Omdb.ApiKey);
    }

    private ProviderAvailability FanartProviderStatus()
    {
        return EnabledWithRequiredValue(_settings.Sources.Fanart.Enabled, _settings.Sources.Fanart.ApiKey);
    }

    private ProviderAvailability TheTvdbProviderStatus()
    {
        return EnabledWithRequiredValue(_settings.Sources.TheTvdb.Enabled, _settings.Sources.TheTvdb.ApiKey);
    }

    private ProviderAvailability WikimediaProviderStatus()
    {
        return _settings.Sources.Wikimedia.Enabled
            ? ProviderAvailability.Available
            : ProviderAvailability.Disabled;
    }

    private static ProviderAvailability EnabledWithRequiredValue(bool enabled, string value)
    {
        if (!enabled)
        {
            return ProviderAvailability.Disabled;
        }

        return string.IsNullOrWhiteSpace(value)
            ? ProviderAvailability.NeedsSetup
            : ProviderAvailability.Available;
    }

    private static bool HasLoadedOptions(ArrConnectionOptions options)
    {
        return options.RootFolders.Count > 0 || options.QualityProfiles.Count > 0;
    }

    private RenderFragment CacheSummaryRow(string label, CacheBucketSummary summary) => builder =>
    {
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "cache-inspector-row");
        builder.OpenElement(2, "strong");
        builder.AddContent(3, label);
        builder.CloseElement();
        builder.OpenElement(4, "span");
        builder.AddContent(5, summary.Exists
            ? $"{summary.FileCount.ToString("N0", CultureInfo.InvariantCulture)} files · {FormatBytes(summary.TotalBytes)}"
            : "folder missing");
        builder.CloseElement();
        builder.OpenElement(6, "small");
        builder.AddContent(7, summary.LastWriteUtc is { } lastWrite
            ? $"Updated {FormatLocalTimestamp(lastWrite)}"
            : summary.Directory);
        builder.CloseElement();
        builder.CloseElement();
    };

    private async Task RefreshLocalStatusAsync()
    {
        try
        {
            _cacheSummary = CacheInspector.GetSummary();
            _jobEvents = await BackgroundJobTimeline.GetRecentAsync(_disposeCancellation.Token);
            _sourceHealth = await SourceHealthService.GetOverviewAsync(_disposeCancellation.Token);
            _systemStatus = ServiceProvider.GetService<SystemStatusService>() is { } systemStatusService
                ? await systemStatusService.GetAsync(_disposeCancellation.Token)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Status failed", ex.Message);
        }
    }

    private async Task BackfillScoresAsync()
    {
        _isBackfillingScores = true;
        try
        {
            var result = await DataMaintenanceService.BackfillRecentScoresAsync(_disposeCancellation.Token);
            _maintenanceResult = $"Score backfill scanned {result.ScannedCount.ToString("N0", CultureInfo.InvariantCulture)} cached cards and updated {result.ChangedCount.ToString("N0", CultureInfo.InvariantCulture)}.";
            ShowToast(ToastKind.Success, "Score backfill complete", _maintenanceResult);
            await RefreshLocalStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Score backfill failed", ex.Message);
        }
        finally
        {
            _isBackfillingScores = false;
        }
    }

    private async Task RepairExternalIdsAsync()
    {
        _isRepairingExternalIds = true;
        try
        {
            var result = await DataMaintenanceService.RepairRecentExternalIdsAsync(_disposeCancellation.Token);
            _maintenanceResult = $"External ID repair scanned {result.ScannedCount.ToString("N0", CultureInfo.InvariantCulture)} cached cards and updated {result.ChangedCount.ToString("N0", CultureInfo.InvariantCulture)}.";
            ShowToast(ToastKind.Success, "External ID repair complete", _maintenanceResult);
            await RefreshLocalStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "External ID repair failed", ex.Message);
        }
        finally
        {
            _isRepairingExternalIds = false;
        }
    }

    private async Task ExportBackupAsync()
    {
        try
        {
            _backupJson = await SettingsBackupService.ExportAsync(_includeBackupSecrets, _disposeCancellation.Token);
            var message = _includeBackupSecrets
                ? "Settings backup JSON is ready with API secrets included."
                : "Settings backup JSON is ready with API secrets redacted.";
            ShowToast(ToastKind.Success, "Backup exported", message);
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Backup failed", ex.Message);
        }
    }

    private async Task ImportBackupAsync()
    {
        if (!await TryStartReplacingAsync()) return;
        try
        {
            NormalizeSettings();
            var edits = TakePendingEdits();
            var importNotices = await SettingsBackupService.ImportAsync(_backupJson, _disposeCancellation.Token);
            var imported = await SettingsStore.GetAsync(_disposeCancellation.Token);
            NormalizeSettings();
            var newer = TakePendingEdits();
            var changedMeanwhile = !IntegrationSettingsMerge.Same(edits.Page, newer.Page) || Enum.GetValues<SecretField>().Any(field => !SameSecretEdit(field, edits, newer));
            _secretDrafts.Clear();
            _clearedSecrets.Clear();
            _changedElsewhere.Clear();
            DismissIncompleteToast();
            _simklKeyEdits++;
            ForgetUnsavedSimklToken();
            StopSimklConnection(null);
            foreach (var section in Sections) StartNewVersion(section);
            (_sonarrOptions, _radarrOptions) = (new([], []), new([], []));
            (_autoFilledSonarr, _autoFilledRadarr) = (null, null);
            ShowLoadedSettings(imported);
            _isDirty = false;
            await RefreshLocalStatusAsync();
            ShowToast(ToastKind.Success, "Backup imported", "Settings were restored from the backup JSON.");
            foreach (var notice in importNotices)
            {
                AddKeyNotice(notice);
            }

            if (changedMeanwhile) AddKeyNotice("The backup replaced what you changed on this page while it was imported. Enter it again if you still need it.");
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Import failed", ex.Message);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static string JobStatusClass(BackgroundJobStatus status)
    {
        return status switch
        {
            BackgroundJobStatus.Succeeded => "job-status succeeded",
            BackgroundJobStatus.Failed => "job-status failed",
            BackgroundJobStatus.Skipped => "job-status skipped",
            _ => "job-status started"
        };
    }

    private IEnumerable<BackgroundJobEvent> VisibleJobEvents()
    {
        return _jobEvents
            .OrderBy(entry => entry.Status == BackgroundJobStatus.Failed ? 0 : 1)
            .ThenByDescending(entry => entry.OccurredUtc)
            .ThenBy(entry => entry.JobName, StringComparer.Ordinal)
            .Take(6);
    }

    private static string FormatLocalTimestamp(DateTimeOffset value)
    {
        return value.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.CurrentCulture);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{value.ToString("0", CultureInfo.InvariantCulture)} {units[unit]}"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    protected override async Task OnInitializedAsync()
    {
        var showTmdbRequiredNotice = HasTmdbRequiredReason();
        _tmdbReturnUrl = showTmdbRequiredNotice ? TmdbReturnUrl() : null;
        try
        {
            ShowLoadedSettings(await SettingsStore.GetAsync());
            _showTmdbRequiredNotice = showTmdbRequiredNotice && HasMissingTmdbToken();

            var optionLoadTasks = new List<Task>();
            if (CanLoadSonarrOptions())
            {
                optionLoadTasks.Add(LoadSonarrOptionsCoreAsync(showToast: false, timeout: TimeSpan.FromSeconds(3)));
            }

            if (CanLoadRadarrOptions())
            {
                optionLoadTasks.Add(LoadRadarrOptionsCoreAsync(showToast: false, timeout: TimeSpan.FromSeconds(3)));
            }

            if (optionLoadTasks.Count > 0)
            {
                await Task.WhenAll(optionLoadTasks);
            }

            await RefreshLocalStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _loadError = "Settings could not be loaded.";
            _showTmdbRequiredNotice = false;
        }
        finally
        {
            _isLoading = false;
        }
    }

    private bool HasMissingTmdbToken()
    {
        return string.IsNullOrWhiteSpace(_settings.Sources.Tmdb.BearerToken);
    }

    private bool HasTmdbRequiredReason()
    {
        try
        {
            var query = QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(Navigation.Uri).Query);
            return query.TryGetValue("reason", out var reason)
                && string.Equals(reason.ToString(), "tmdb", StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private string? TmdbReturnUrl()
    {
        try
        {
            var query = QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(Navigation.Uri).Query);
            if (!query.TryGetValue("returnUrl", out var returnUrl))
            {
                return null;
            }

            var value = returnUrl.ToString();
            return LocalReturnUrl.IsSafe(value) ? value : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        await LoadViewSyncOverviewAsync();
    }

    private async Task LoadViewSyncOverviewAsync()
    {
        try
        {
            _viewSyncDeviceId = await JS.InvokeAsync<string?>("premiereViewSync.getOrCreateDeviceId")
                ?? Guid.NewGuid().ToString("N");
            _viewSyncOverview = await ViewSyncService.GetOverviewAsync(_viewSyncDeviceId, _disposeCancellation.Token);
            ApplyViewSyncOverview(_viewSyncOverview);
            _viewSyncLoaded = true;
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException)
        {
            _viewSyncLoaded = true;
            _viewSyncEnabled = false;
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "View sync overview load failed.");
            _viewSyncLoaded = true;
            _viewSyncEnabled = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private void ApplyViewSyncOverview(ViewSyncOverview overview)
    {
        _viewSyncOverview = overview;
        _viewSyncDeviceName = overview.Device.DisplayName;
        _viewSyncEnabled = overview.Device.SyncEnabled;
        _selectedViewSyncGroupId = overview.Device.GroupId;
        _viewSyncGroups = overview.Groups;
        _viewSyncGroupDevices = overview.GroupDevices;
        _viewSyncGroupStates = overview.GroupStates is { Count: > 0 }
            ? overview.GroupStates
            : overview.GroupState is null
                ? []
                : [overview.GroupState];
        _viewSyncGroupOverviews = overview.GroupOverviews is { Count: > 0 }
            ? overview.GroupOverviews
            : BuildFallbackViewSyncGroupOverviews(overview);
    }

    private IReadOnlyList<ViewSyncGroupOverview> BuildFallbackViewSyncGroupOverviews(ViewSyncOverview overview)
    {
        if (overview.Groups.Count == 0)
        {
            return [];
        }

        return overview.Groups
            .Select(group => new ViewSyncGroupOverview(
                group,
                IsSelectedViewSyncGroup(group) ? _viewSyncGroupDevices : [],
                IsSelectedViewSyncGroup(group) ? _viewSyncGroupStates : []))
            .ToArray();
    }

    private IEnumerable<ViewSyncRouteSummary> ViewSyncRouteSummaries(IReadOnlyList<ViewSyncGroupState> states)
    {
        yield return ViewSyncRouteSummaryFor("All", "all", states);
        yield return ViewSyncRouteSummaryFor("Movies", "movies", states);
        yield return ViewSyncRouteSummaryFor("Series", "series", states);
    }

    private ViewSyncRouteSummary ViewSyncRouteSummaryFor(
        string label,
        string routeKey,
        IReadOnlyList<ViewSyncGroupState> states)
    {
        return new ViewSyncRouteSummary(
            label,
            states.FirstOrDefault(state =>
                string.Equals(state.RouteKey, routeKey, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed record ViewSyncRouteSummary(string Label, ViewSyncGroupState? State);

    private bool IsCurrentViewSyncDevice(ViewSyncDevice device)
    {
        return string.Equals(device.DeviceId, _viewSyncDeviceId, StringComparison.Ordinal);
    }

    private bool IsSelectedViewSyncGroup(ViewSyncGroup group)
    {
        return string.Equals(group.GroupId, _selectedViewSyncGroupId, StringComparison.Ordinal);
    }

    private string ViewSyncGroupBlockClass(ViewSyncGroup group)
    {
        return IsSelectedViewSyncGroup(group)
            ? "view-sync-group-block selected"
            : "view-sync-group-block";
    }

    private void SelectViewSyncGroup(string groupId)
    {
        _selectedViewSyncGroupId = groupId;
        _viewSyncEnabled = true;
    }

    private async Task SaveViewSyncSettingsAsync()
    {
        if (string.IsNullOrWhiteSpace(_viewSyncDeviceId))
        {
            return;
        }

        _isSavingViewSync = true;
        try
        {
            var overview = await ViewSyncService.SaveDeviceAsync(
                _viewSyncDeviceId,
                _viewSyncDeviceName,
                _viewSyncEnabled || !string.IsNullOrWhiteSpace(_selectedViewSyncGroupId),
                _selectedViewSyncGroupId,
                _disposeCancellation.Token);
            ApplyViewSyncOverview(overview);
            ShowToast(ToastKind.Success, "View sync saved", "This browser's sync settings were saved.");
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "View sync failed", ex.Message);
        }
        finally
        {
            _isSavingViewSync = false;
        }
    }

    private async Task CreateViewSyncGroupAsync()
    {
        if (string.IsNullOrWhiteSpace(_viewSyncDeviceId))
        {
            return;
        }

        _isCreatingViewSyncGroup = true;
        try
        {
            var group = await ViewSyncService.CreateGroupAsync(_newViewSyncGroupName, _disposeCancellation.Token);
            _selectedViewSyncGroupId = group.GroupId;
            _newViewSyncGroupName = "";
            var overview = await ViewSyncService.SaveDeviceAsync(
                _viewSyncDeviceId,
                _viewSyncDeviceName,
                syncEnabled: true,
                _selectedViewSyncGroupId,
                _disposeCancellation.Token);
            ApplyViewSyncOverview(overview);
            ShowToast(ToastKind.Success, "View sync group created", $"Created {group.Name}.");
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "View sync failed", ex.Message);
        }
        finally
        {
            _isCreatingViewSyncGroup = false;
        }
    }

    private async Task UngroupViewSyncDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(_viewSyncDeviceId))
        {
            return;
        }

        _isUngroupingViewSync = true;
        try
        {
            var overview = await ViewSyncService.UngroupDeviceAsync(_viewSyncDeviceId, _disposeCancellation.Token);
            ApplyViewSyncOverview(overview);
            ShowToast(ToastKind.Success, "View sync disabled", "This browser was removed from its sync group.");
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "View sync failed", ex.Message);
        }
        finally
        {
            _isUngroupingViewSync = false;
        }
    }

    private static string FormatViewSyncLastSeen(DateTimeOffset value)
    {
        return value.ToLocalTime().ToString("dd MMM HH:mm", CultureInfo.CurrentCulture);
    }

    private async Task ConnectSimklAsync()
    {
        _isRequestingSimklPin = true;
        var edits = _simklKeyEdits;
        try
        {
            StopSimklConnection(null);
            await PersistSettingsAsync();
            if (_changedElsewhere.ContainsKey(SecretField.SimklAccessToken))
            {
                ShowSimklChangedElsewhere();
                return;
            }

            if (KeysChanged()) return;
            var result = await SimklClient.RequestPinCodeAsync(_disposeCancellation.Token);
            if (!result.Success)
            {
                ShowToast(ToastKind.Error, "SIMKL PIN failed", result.Error ?? "SIMKL did not return a PIN.");
                return;
            }

            // An earlier check can have saved its token meanwhile, and another page its own keys. A code only counts for the keys
            // that are stored now.
            var stored = await SettingsStore.GetAsync(_disposeCancellation.Token);
            NormalizeSettings(stored);
            if (KeysChanged()) return;
            var keys = _loaded.Sources.Simkl with { };
            if (!SameSimklKeys(stored.Sources.Simkl, keys))
            {
                _changedElsewhere[SecretField.SimklAccessToken] = stored;
                ShowSimklChangedElsewhere();
                return;
            }

            _simklConnection = new(result, keys, edits);
            _simklAuthorizationStatus = "Waiting for authorization";
            StartSimklAuthorizationPolling(result);
            ShowToast(ToastKind.Info, "SIMKL authorization started", "Open SIMKL, enter the displayed code, and leave this page open.");
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "SIMKL PIN failed", ex.Message);
        }
        finally
        {
            _isRequestingSimklPin = false;
        }

        void ShowSimklChangedElsewhere() => ShowToast(ToastKind.Error, "SIMKL not connected",
            "SIMKL was changed on another page. Choose at the top of the page which settings to keep, then connect again.");

        bool KeysChanged()
        {
            if (edits == _simklKeyEdits) return false;
            ShowToast(ToastKind.Error, "SIMKL not connected", "The SIMKL keys were changed in the meantime. Connect SIMKL again.");
            return true;
        }
    }

    private async Task SaveSimklTokenAfterAuthorizationAsync()
    {
        if (_simklConnection?.Pin.UserCode is not { Length: > 0 } userCode)
        {
            ShowToast(ToastKind.Error, "SIMKL authorization failed", "Connect SIMKL first.");
            return;
        }

        _isCheckingSimklPin = true;
        try
        {
            await CheckSimklAuthorizationCoreAsync(userCode, showToast: true, _disposeCancellation.Token);
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "SIMKL authorization failed", ex.Message);
        }
        finally
        {
            _isCheckingSimklPin = false;
        }
    }

    /// <summary>Saves only the token SIMKL just returned; other typed secrets, pending Clears and edits stay unsaved.</summary>
    private async Task SaveSimklTokenAsync(string token, SimklConnection connection)
    {
        var (_, before, edits) = connection;
        await _saveGate.WaitAsync(CancellationToken.None);
        try
        {
            // SIMKL does not return this token again, so leaving the page or stopping the check must not cancel this save.
            // Keys that were changed or saved while SIMKL answered are newer than this token.
            var unchanged = false;
            await SettingsStore.UpdateAsync(persisted =>
            {
                unchanged = edits == _simklKeyEdits && SameSimklKeys(persisted.Sources.Simkl, before);
                return !unchanged ? persisted : persisted with
                {
                    Sources = persisted.Sources with
                    {
                        Simkl = persisted.Sources.Simkl with { AccessToken = token }
                    }
                };
            }, CancellationToken.None);
            if (!unchanged)
            {
                if (_simklConnection is null)
                {
                    ShowToast(ToastKind.Error, "SIMKL not connected", "The SIMKL keys were changed in the meantime. Connect SIMKL again if needed.");
                }

                return;
            }

            if (edits == _simklKeyEdits)
            {
                // Otherwise a token was typed or cleared in the meantime; that newer change stays pending.
                _secretDrafts.Remove(SecretField.SimklAccessToken);
                _clearedSecrets.Remove(SecretField.SimklAccessToken);
                ForgetUnsavedSimklToken();
            }

            // A newer code was made for the same keys; this token is now one of them.
            if (_simklConnection is { } newer && SameSimklKeys(newer.Keys, before)) _simklConnection = newer with { Keys = before with { AccessToken = token } };
            if (SameSimklKeys(_loaded.Sources.Simkl, before)) _loaded.Sources.Simkl.AccessToken = token;
            if (!_secretDrafts.ContainsKey(SecretField.SimklAccessToken) && !_clearedSecrets.Contains(SecretField.SimklAccessToken))
            {
                _settings.Sources.Simkl.AccessToken = token;
            }
        }
        catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
        {
            // The token waits as an unsaved change, and is not sent to the browser.
            if (edits == _simklKeyEdits)
            {
                OnSecretChanged(SecretField.SimklAccessToken, token);
                _unsavedSimklTokenClientId = before.ClientId;
                _simklAuthorizationStatus = "Authorized, but not saved yet. Choose Save settings to try again.";
            }

            ShowToast(ToastKind.Error, "SIMKL token not saved", ex.Message);
            return;
        }
        finally
        {
            _saveGate.Release();
        }

        ShowToast(ToastKind.Success, "SIMKL connected", "Access token was saved locally.");
    }

    private void StartSimklAuthorizationPolling(SimklPinCodeResult pinCode)
    {
        StopSimklAuthorizationPolling();
        if (string.IsNullOrWhiteSpace(pinCode.UserCode))
        {
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellation.Token);
        _simklPinPollingCancellation = cancellation;
        _ = PollSimklAuthorizationAsync(pinCode, cancellation.Token);
    }

    private async Task PollSimklAuthorizationAsync(SimklPinCodeResult pinCode, CancellationToken cancellationToken)
    {
        var expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, pinCode.ExpiresInSeconds));
        var delay = TimeSpan.FromSeconds(Math.Clamp(pinCode.IntervalSeconds, 1, 60));
        var userCode = pinCode.UserCode ?? "";

        try
        {
            while (!cancellationToken.IsCancellationRequested && DateTimeOffset.UtcNow < expiresAtUtc)
            {
                await Task.Delay(delay, cancellationToken);
                if (_simklConnection?.Pin.UserCode != userCode)
                {
                    return;
                }

                try
                {
                    var completed = await CheckSimklAuthorizationCoreAsync(userCode, showToast: false, cancellationToken);
                    if (completed)
                    {
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (_simklConnection?.Pin.UserCode != userCode) return;
                    _simklAuthorizationStatus = $"Waiting for authorization. Last check failed: {ex.Message}";
                    await InvokeAsync(StateHasChanged);
                }
            }

            if (!cancellationToken.IsCancellationRequested && _simklConnection?.Pin.UserCode == userCode)
            {
                _simklAuthorizationStatus = "Authorization code expired";
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task<bool> CheckSimklAuthorizationCoreAsync(string userCode, bool showToast, CancellationToken cancellationToken)
    {
        // SIMKL hands out the token once. The automatic and the manual check therefore never run at the same time.
        await _simklCheckGate.WaitAsync(cancellationToken);
        try
        {
            return _simklConnection is not { } connection || connection.Pin.UserCode != userCode
                || await CheckSimklConnectionAsync(connection, showToast, cancellationToken);
        }
        finally
        {
            _simklCheckGate.Release();
        }
    }

    private async Task<bool> CheckSimklConnectionAsync(SimklConnection connection, bool showToast, CancellationToken cancellationToken)
    {
        var stored = await SettingsStore.GetAsync(cancellationToken);
        NormalizeSettings(stored);
        if (!ReferenceEquals(_simklConnection, connection)) return true;
        if (!SameSimklKeys(stored.Sources.Simkl, connection.Keys))
        {
            _changedElsewhere[SecretField.SimklAccessToken] = stored;
            StopSimklConnection(SimklStoppedElsewhere);
            await InvokeAsync(StateHasChanged);
            return true;
        }

        // The answer can hold the token that SIMKL returns only once, so a started request is never cancelled.
        var result = await SimklClient.CheckPinCodeAsync(connection.Pin.UserCode ?? "", CancellationToken.None);
        var token = result.Status == SimklPinStatus.Authorized ? result.AccessToken?.Trim() : null;
        if (string.IsNullOrEmpty(token) && !ReferenceEquals(_simklConnection, connection))
        {
            // A newer code replaced this one while SIMKL answered. A returned token stays useful, any other answer is outdated.
            return true;
        }

        switch (result.Status)
        {
            case SimklPinStatus.Authorized when !string.IsNullOrEmpty(token):
                if (ReferenceEquals(_simklConnection, connection)) StopSimklConnection(null);
                await SaveSimklTokenAsync(token, connection);
                await InvokeAsync(StateHasChanged);
                return true;
            case SimklPinStatus.Pending:
                _simklAuthorizationStatus = "Waiting for authorization";
                if (showToast)
                {
                    ShowToast(ToastKind.Info, "SIMKL authorization pending", result.Message ?? "Enter the displayed code on SIMKL, then check again.");
                }

                await InvokeAsync(StateHasChanged);
                return false;
            case SimklPinStatus.SlowDown:
                _simklAuthorizationStatus = "Waiting for authorization";
                if (showToast)
                {
                    ShowToast(ToastKind.Info, "SIMKL asked to slow down", result.Message ?? "Wait a few seconds before checking again.");
                }

                await InvokeAsync(StateHasChanged);
                return false;
            default:
                StopSimklConnection(result.Message ?? "Authorization failed");
                if (showToast)
                {
                    ShowToast(ToastKind.Error, "SIMKL authorization failed", result.Message ?? "SIMKL did not authorize this PIN.");
                }

                await InvokeAsync(StateHasChanged);
                return true;
        }
    }

    private void StopSimklAuthorizationPolling()
    {
        var cancellation = _simklPinPollingCancellation;
        _simklPinPollingCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        cancellation.Dispose();
    }

    private async Task SaveAsync(SecretField? settle = null, IntegrationSettings? shown = null)
    {
        if (_isSaving) return;
        _isSaving = true;
        try
        {
            var outcome = await PersistSettingsAsync(settle, shown);

            if (!HasMissingTmdbToken())
            {
                _showTmdbRequiredNotice = false;
            }

            if (outcome == SaveOutcome.Incomplete)
            {
                ShowToast(ToastKind.Info, IncompleteToastTitle, "Another page changed the same settings. Choose at the top of the page which ones to keep.");
                return;
            }

            ShowToast(ToastKind.Success, "Settings saved", "Integration and source API parameters were saved to the local database.");
            if (outcome == SaveOutcome.Saved && !_isDirty && !HasMissingTmdbToken() && !string.IsNullOrWhiteSpace(_tmdbReturnUrl))
            {
                Navigation.NavigateTo(_tmdbReturnUrl, replace: true);
            }
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Settings not saved", ex.Message);
        }
        finally
        {
            _isSaving = false;
        }
    }

    private async Task LoadSonarrOptionsAsync()
    {
        await LoadSonarrOptionsCoreAsync(showToast: true);
    }

    private async Task LoadSonarrOptionsCoreAsync(bool showToast, TimeSpan? timeout = null)
    {
        if (ArrUrlChanged(SecretField.SonarrApiKey) && !HasSecretDraft(SecretField.SonarrApiKey))
        {
            if (showToast)
            {
                ShowToast(ToastKind.Error, "Sonarr API key required", "The Sonarr URL changed, so the saved API key is not sent to it. Type the API key to test the connection.");
            }

            return;
        }

        _isLoadingSonarr = true;
        using var timeoutCts = timeout is null ? null : new CancellationTokenSource(timeout.Value);
        try
        {
            var (url, version) = (_settings.Sonarr.BaseUrl, Version(SecretField.SonarrApiKey));
            var options = await ArrService.GetSonarrOptionsAsync(
                _settings.Sonarr with { ApiKey = EffectiveSecret(SecretField.SonarrApiKey) },
                timeoutCts?.Token ?? default);
            // The folders and profiles of one server mean nothing on another.
            if (version != Version(SecretField.SonarrApiKey) || !SecretHostBinding.SameBaseUrl(url, _settings.Sonarr.BaseUrl)) return;
            _sonarrOptions = options;
            var selected = (_settings.Sonarr.RootFolderPath, _settings.Sonarr.QualityProfileId);
            var untouched = IntegrationSettingsMerge.Same(_settings.Sonarr, _loaded.Sonarr);
            _settings.Sonarr.RootFolderPath = FirstRootIfEmpty(_settings.Sonarr.RootFolderPath, _sonarrOptions);
            _settings.Sonarr.QualityProfileId ??= _sonarrOptions.QualityProfiles.FirstOrDefault()?.Id;
            if (selected != (_settings.Sonarr.RootFolderPath, _settings.Sonarr.QualityProfileId))
            {
                _autoFilledSonarr = untouched ? _settings.Sonarr with { } : null;
                _isDirty = true;
            }

            if (showToast)
            {
                ShowToast(ToastKind.Success, "Sonarr connected", "Root folders and quality profiles were loaded.");
            }
        }
        catch (Exception ex)
        {
            if (showToast)
            {
                ShowToast(ToastKind.Error, "Sonarr connection failed", ex.Message);
            }
        }
        finally
        {
            _isLoadingSonarr = false;
        }
    }

    private async Task LoadRadarrOptionsAsync()
    {
        await LoadRadarrOptionsCoreAsync(showToast: true);
    }

    private async Task LoadRadarrOptionsCoreAsync(bool showToast, TimeSpan? timeout = null)
    {
        if (ArrUrlChanged(SecretField.RadarrApiKey) && !HasSecretDraft(SecretField.RadarrApiKey))
        {
            if (showToast)
            {
                ShowToast(ToastKind.Error, "Radarr API key required", "The Radarr URL changed, so the saved API key is not sent to it. Type the API key to test the connection.");
            }

            return;
        }

        _isLoadingRadarr = true;
        using var timeoutCts = timeout is null ? null : new CancellationTokenSource(timeout.Value);
        try
        {
            var (url, version) = (_settings.Radarr.BaseUrl, Version(SecretField.RadarrApiKey));
            var options = await ArrService.GetRadarrOptionsAsync(
                _settings.Radarr with { ApiKey = EffectiveSecret(SecretField.RadarrApiKey) },
                timeoutCts?.Token ?? default);
            if (version != Version(SecretField.RadarrApiKey) || !SecretHostBinding.SameBaseUrl(url, _settings.Radarr.BaseUrl)) return;
            _radarrOptions = options;
            var selected = (_settings.Radarr.RootFolderPath, _settings.Radarr.QualityProfileId);
            var untouched = IntegrationSettingsMerge.Same(_settings.Radarr, _loaded.Radarr);
            _settings.Radarr.RootFolderPath = FirstRootIfEmpty(_settings.Radarr.RootFolderPath, _radarrOptions);
            _settings.Radarr.QualityProfileId ??= _radarrOptions.QualityProfiles.FirstOrDefault()?.Id;
            if (selected != (_settings.Radarr.RootFolderPath, _settings.Radarr.QualityProfileId))
            {
                _autoFilledRadarr = untouched ? _settings.Radarr with { } : null;
                _isDirty = true;
            }

            if (showToast)
            {
                ShowToast(ToastKind.Success, "Radarr connected", "Root folders and quality profiles were loaded.");
            }
        }
        catch (Exception ex)
        {
            if (showToast)
            {
                ShowToast(ToastKind.Error, "Radarr connection failed", ex.Message);
            }
        }
        finally
        {
            _isLoadingRadarr = false;
        }
    }

    private bool CanLoadSonarrOptions()
    {
        return _settings.Sonarr.Enabled
            && !string.IsNullOrWhiteSpace(_settings.Sonarr.BaseUrl)
            && !string.IsNullOrWhiteSpace(EffectiveSecret(SecretField.SonarrApiKey));
    }

    private bool CanLoadRadarrOptions()
    {
        return _settings.Radarr.Enabled
            && !string.IsNullOrWhiteSpace(_settings.Radarr.BaseUrl)
            && !string.IsNullOrWhiteSpace(EffectiveSecret(SecretField.RadarrApiKey));
    }

    private void NormalizeSettings()
    {
        _settings.Sources.Tvmaze.ScheduleCountries = ParseCountryCodes(_tvmazeScheduleCountries);
        _settings.Sources.Watchmode.Regions = ParseCountryCodes(_watchmodeRegions);
        NormalizeSettings(_settings);
    }

    private static void NormalizeSettings(IntegrationSettings settings)
    {
        settings.Sonarr.BaseUrl = NormalizeUrl(settings.Sonarr.BaseUrl);
        settings.Sonarr.ApiKey = settings.Sonarr.ApiKey.Trim();
        settings.Sonarr.RootFolderPath = settings.Sonarr.RootFolderPath.Trim();
        settings.Sonarr.SeriesType = string.IsNullOrWhiteSpace(settings.Sonarr.SeriesType) ? "standard" : settings.Sonarr.SeriesType.Trim();
        settings.Sonarr.Monitor = string.IsNullOrWhiteSpace(settings.Sonarr.Monitor) ? "all" : settings.Sonarr.Monitor.Trim();
        settings.Sonarr.TagOnAdd = settings.Sonarr.TagOnAdd.Trim();

        settings.Radarr.BaseUrl = NormalizeUrl(settings.Radarr.BaseUrl);
        settings.Radarr.ApiKey = settings.Radarr.ApiKey.Trim();
        settings.Radarr.RootFolderPath = settings.Radarr.RootFolderPath.Trim();
        settings.Radarr.MinimumAvailability = string.IsNullOrWhiteSpace(settings.Radarr.MinimumAvailability)
            ? "released"
            : settings.Radarr.MinimumAvailability.Trim();
        settings.Radarr.TagOnAdd = settings.Radarr.TagOnAdd.Trim();

        settings.Sources.Tmdb.BearerToken = settings.Sources.Tmdb.BearerToken.Trim();
        settings.Sources.Trakt.ClientId = settings.Sources.Trakt.ClientId.Trim();
        settings.Sources.Watchmode.ApiKey = settings.Sources.Watchmode.ApiKey.Trim();
        settings.Sources.Watchmode.EnableReleaseDiscovery = false;
        settings.Sources.Simkl.ClientId = settings.Sources.Simkl.ClientId.Trim();
        settings.Sources.Simkl.ClientSecret = settings.Sources.Simkl.ClientSecret.Trim();
        settings.Sources.Simkl.AccessToken = settings.Sources.Simkl.AccessToken.Trim();
        if (settings.Sources.Simkl.MinimumActivityCheckMinutes is null or <= 0) settings.Sources.Simkl.MinimumActivityCheckMinutes = 30;

        settings.Sources.Omdb.ApiKey = settings.Sources.Omdb.ApiKey.Trim();
        settings.Sources.Fanart.ApiKey = settings.Sources.Fanart.ApiKey.Trim();
        settings.Sources.TheTvdb.ApiKey = settings.Sources.TheTvdb.ApiKey.Trim();
    }

    private void HydrateDerivedSettingsFields()
    {
        _tvmazeScheduleCountries = string.Join(", ", _settings.Sources.Tvmaze.ScheduleCountries);
        _watchmodeRegions = string.Join(", ", _settings.Sources.Watchmode.Regions);
    }

    private void CreateEditContext()
    {
        if (_editContext is not null)
        {
            _editContext.OnFieldChanged -= MarkSettingsDirty;
        }

        _editContext = new EditContext(_settings);
        _editContext.OnFieldChanged += MarkSettingsDirty;
    }

    private void MarkSettingsDirty(object? sender, FieldChangedEventArgs args)
    {
        _isDirty = true;

        // From here on it is a choice of the user, also when it equals the automatic one.
        if (args.FieldIdentifier.Model is SonarrIntegrationSettings) _autoFilledSonarr = null;
        if (args.FieldIdentifier.Model is RadarrIntegrationSettings) _autoFilledRadarr = null;
    }

    private static string[] ParseCountryCodes(string value)
    {
        return value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string FirstRootIfEmpty(string currentValue, ArrConnectionOptions options)
    {
        return string.IsNullOrWhiteSpace(currentValue)
            ? options.RootFolders.FirstOrDefault()?.Path ?? ""
            : currentValue;
    }

    private static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim();
        return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : trimmed;
    }

    private void ShowToast(ToastKind kind, string title, string message)
    {
        // An action can end after the page was closed; nobody sees its message then.
        if (_disposeCancellation.IsCancellationRequested) return;
        var toast = new ToastMessage(Guid.NewGuid(), kind, title, message);
        ToastMessage.AddTo(_toasts, toast);
        if (kind != ToastKind.Error)
        {
            // Error toasts stay until the user dismisses them, like on the calendar.
            _ = RemoveToastAfterDelayAsync(toast.Id, _disposeCancellation.Token);
        }
    }

    private void DismissToast(Guid id)
    {
        _toasts.RemoveAll(toast => toast.Id == id);
    }

    private async Task RemoveToastAfterDelayAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _toasts.RemoveAll(toast => toast.Id == id);
            await InvokeAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    StateHasChanged();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        _disposeCancellation.Cancel();
        if (_editContext is not null)
        {
            _editContext.OnFieldChanged -= MarkSettingsDirty;
        }

        StopSimklAuthorizationPolling();
        _disposeCancellation.Dispose();
    }

    private sealed record ProviderAvailability(string Text, string CssClass)
    {
        public static ProviderAvailability Online { get; } = new("Online", "online");
        public static ProviderAvailability Available { get; } = new("Configured", "configured");
        public static ProviderAvailability NeedsSetup { get; } = new("Needs setup", "needs-setup");
        public static ProviderAvailability Disabled { get; } = new("Disabled", "disabled");
    }
}
