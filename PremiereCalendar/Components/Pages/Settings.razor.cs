using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.JSInterop;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public partial class Settings
{
    // Replaced as a whole by a reload or an import, never filled with other values: see SettingsForm.
    private SettingsForm _form = new(new IntegrationSettings());

    // Actions that write settings or replace the form take turns, in the order of the clicks.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private int _actionsInTurn;
    private SettingsConflict? _conflict;
    private ElementReference _saveButton;
    private readonly List<ToastMessage> _toasts = [];
    private bool _isLoading = true;
    private bool _detailsRequested;
    // Null while the status loads, and false when it could not be read.
    private bool? _statusLoaded;
    private bool _isSaving;
    // Counted: the load of a replaced form may still run when the new form starts its own.
    private int _sonarrLoads;
    private int _radarrLoads;
    private bool _isLoadingSonarr => _sonarrLoads > 0;
    private bool _isLoadingRadarr => _radarrLoads > 0;
    private bool _isRequestingSimklPin;
    private bool _isCheckingSimklPin;
    private SimklConnection? _simklConnection;
    private string? _simklAuthorizationStatus;
    // Of the saved account; read again whenever this page stores another token.
    private SimklSyncStatus? _simklSync;
    private string? _loadError;
    private string? _tmdbReturnUrl;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private bool _viewSyncLoaded;
    // The stored settings are unknown then, so nothing of view sync is shown or saved.
    private bool _viewSyncLoadFailed;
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

    /// <summary>What was saved elsewhere, and the version that a choice in the notice is about.</summary>
    private sealed class SettingsConflict(long revision, IReadOnlyList<string> parts)
    {
        /// <summary>Moves along when this page stores a SIMKL token, so a choice that was already clicked still counts.</summary>
        public long Revision { get; set; } = revision;
        public IReadOnlyList<string> Parts { get; } = parts;
    }

    private bool IsBusy => _actionsInTurn > 0;

    // Persistent (until dismissed) notices: a removed Arr key must not vanish with the 3 second toast.
    private readonly List<string> _keyNotices = [];

    private void AddKeyNotice(string notice)
    {
        if (!_keyNotices.Contains(notice))
        {
            _keyNotices.Add(notice);
        }
    }

    private void DismissKeyNotice(string notice) => _keyNotices.Remove(notice);

    /// <summary>
    /// Runs one action at a time. An action that was chosen on a form that was replaced in the meantime does nothing.
    /// Closing the page does not stop a save that was already chosen.
    /// </summary>
    private async Task RunInTurnAsync(Func<SettingsForm, Task> action)
    {
        var form = _form;
        _actionsInTurn++;
        try
        {
            await _turn.WaitAsync();
            try
            {
                if (ReferenceEquals(form, _form)) await action(form);
            }
            finally
            {
                _turn.Release();
            }
        }
        catch (Exception) when (_disposeCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            _actionsInTurn--;
        }
    }

    /// <summary>
    /// Saves everything on the form. When something else was saved since the form was loaded, nothing is saved and the
    /// page asks which of the two to keep.
    /// </summary>
    private async Task<bool> SaveFormAsync(SettingsForm form, long? overwriteRevision = null)
    {
        var save = form.BeginSave(overwriteRevision);
        while (true)
        {
            try
            {
                await SettingsStore.SaveAsync(save.Values);
                break;
            }
            catch (SettingsChangedException)
            {
                var current = await SettingsStore.GetAsync();
                var parts = form.ChangedElsewhere(current, save);
                if (parts.Count > 0)
                {
                    _conflict = new SettingsConflict(current.Revision, parts);
                    return false;
                }

                // Nothing to choose, so save the same values on top of the other save. What was typed since stays unsaved.
                save.Values.Revision = current.Revision;
            }
        }

        var (sonarrMoved, radarrMoved) = (form.SonarrAddressChanged(save.Values), form.RadarrAddressChanged(save.Values));
        form.CompleteSave(save);
        _conflict = null;
        EndSimklConnectionOfAnotherClient();
        await LoadSimklSyncAsync();
        foreach (var notice in save.Notices)
        {
            AddKeyNotice(notice);
        }

        if (!HasMissingTmdbToken())
        {
            _showTmdbRequiredNotice = false;
        }

        // Another server can give the same profile number to another profile, so a kept choice needs a look after a new address.
        var choices = Choices(form);
        // Also an address that was changed and changed back after its options were not loaded again.
        sonarrMoved |= form.SonarrChoicesNeedCheck && (choices.Item1.Length > 0 || choices.Item2 is not null);
        radarrMoved |= form.RadarrChoicesNeedCheck && (choices.Item3.Length > 0 || choices.Item4 is not null);
        // Saved without loading its choices: ask the server now, so a folder of the old one does not stay.
        if (form.ChoicesNeedCheck) await LoadConfiguredOptionsAsync(form);
        var loaded = Choices(form);
        // Filling an empty choice replaces nothing.
        var sonarrReplaced = choices.Item1.Length > 0 && choices.Item1 != loaded.Item1 || choices.Item2 is not null && choices.Item2 != loaded.Item2;
        var radarrReplaced = choices.Item3.Length > 0 && choices.Item3 != loaded.Item3 || choices.Item4 is not null && choices.Item4 != loaded.Item4;
        if (sonarrReplaced || radarrReplaced)
            AddKeyNotice("The new server does not offer the saved folder or profile. Check them and save again.");
        var moved = new[]
        {
            sonarrMoved && !sonarrReplaced && (loaded.Item1.Length > 0 || loaded.Item2 is not null) ? "Sonarr" : null,
            radarrMoved && !radarrReplaced && (loaded.Item3.Length > 0 || loaded.Item4 is not null) ? "Radarr" : null
        }.OfType<string>().ToArray();
        if (moved.Length > 0)
            AddKeyNotice($"The {string.Join(" and ", moved)} address changed. Check that the folder and quality profile are still right.");

        return true;
    }

    private static (string, int?, string, int?) Choices(SettingsForm form) => (form.Values.Sonarr.RootFolderPath,
        form.Values.Sonarr.QualityProfileId, form.Values.Radarr.RootFolderPath, form.Values.Radarr.QualityProfileId);

    private Task ReloadSavedAsync(SettingsConflict shown) => ReplaceFormAsync(async () =>
    {
        if (!ReferenceEquals(_conflict, shown)) return null;
        var form = new SettingsForm(await SettingsStore.GetAsync(_disposeCancellation.Token));
        ShowToast(ToastKind.Success, "Saved settings loaded", "This page shows the saved settings again.");
        return form;
    }, "Settings not loaded");

    private async Task OverwriteSavedAsync(SettingsConflict shown)
    {
        await SaveChangesAsync(shown);
        if (_conflict is null) await FocusSaveButtonAsync();
    }

    private async Task ReplaceFormAsync(Func<Task<SettingsForm?>> load, string failureTitle)
    {
        SettingsForm? loaded = null;
        await RunInTurnAsync(async _ =>
        {
            try
            {
                loaded = await load();
                if (loaded is null) return;
                _form = loaded;
                _conflict = null;
                EndSimklConnectionOfAnotherClient();
            }
            catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
            {
                ShowToast(ToastKind.Error, failureTitle, ex.Message);
            }
        });

        if (loaded is not null)
        {
            if (!HasMissingTmdbToken()) _showTmdbRequiredNotice = false;
            await LoadSimklSyncAsync();
            await FocusSaveButtonAsync();
            await LoadConfiguredOptionsAsync(loaded);
        }
    }

    // The notice with the chosen button is gone, so keyboard users continue at the save bar.
    private async Task FocusSaveButtonAsync()
    {
        StateHasChanged();
        try
        {
            await _saveButton.FocusAsync(preventScroll: true);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    private RenderFragment SecretInput(SettingsForm form, SecretField field, string label, string? id = null) => builder =>
    {
        var draft = form.Draft(field);
        var hasStored = !string.IsNullOrWhiteSpace(form.ShownSecret(field));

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
        // A save empties this field, so nothing can be typed in it until that save is done.
        builder.AddAttribute(7, "disabled", IsBusy);
        builder.AddAttribute(8, "value", draft ?? "");
        builder.AddAttribute(9, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(
            this,
            args => form.TypeSecret(field, args.Value?.ToString())));
        builder.CloseElement();

        if (hasStored && draft is null && form.OwnerChanged(field))
        {
            builder.OpenElement(10, "small");
            builder.AddAttribute(11, "class", "settings-help");
            builder.AddAttribute(12, "role", "status");
            builder.AddAttribute(13, "data-testid", $"secret-url-hint-{field}");
            builder.AddContent(14, field == SecretField.SimklAccessToken
                ? "Client ID changed \u2013 connect SIMKL again."
                : "URL changed \u2013 enter the API key again.");
            builder.CloseElement();
        }

        builder.OpenElement(15, "small");
        builder.AddAttribute(16, "class", "settings-help");
        builder.AddAttribute(17, "data-testid", $"secret-status-{field}");
        builder.AddContent(18, draft is not null
            ? "New value will replace the saved one when you save."
            : hasStored
                ? "Saved. Leave blank to keep it."
                : "Not set.");
        builder.CloseElement();

        if (hasStored || draft is not null)
        {
            builder.OpenElement(19, "button");
            builder.AddAttribute(20, "type", "button");
            builder.AddAttribute(21, "class", "tool-button compact-command");
            builder.AddAttribute(22, "aria-label", $"Clear {label}");
            builder.AddAttribute(23, "disabled", IsBusy);
            builder.AddAttribute(24, "onclick", EventCallback.Factory.Create(this, () => form.ClearSecret(field)));
            builder.AddContent(25, "Clear");
            builder.CloseElement();
        }
    };

    private bool HasSimklAccessToken => !string.IsNullOrWhiteSpace(_form.ShownSecret(SecretField.SimklAccessToken));

    private string SimklConnectButtonText => HasSimklAccessToken ? "Reconnect SIMKL" : "Connect SIMKL";

    private string SettingsDirtyText => HasUnsavedChanges ? "Unsaved changes" : "All changes saved";

    private string SettingsDirtyClass => HasUnsavedChanges ? "settings-dirty dirty" : "settings-dirty clean";

    private bool HasUnsavedChanges => _form.HasUnsavedChanges || HasUnsavedViewSync;

    private bool HasUnsavedViewSync => _viewSyncLoaded
        && _viewSyncOverview?.Device is { } device
        && (_viewSyncEnabled != device.SyncEnabled
            || (_selectedViewSyncGroupId ?? "") != (device.GroupId ?? "")
            || _viewSyncDeviceName != device.DisplayName);

    private async Task ConfirmLeaveAsync(LocationChangingContext context)
    {
        // A change of only the query or fragment keeps this page and what was typed.
        if (!HasUnsavedChanges
            || Navigation.ToAbsoluteUri(context.TargetLocation).AbsolutePath == Navigation.ToAbsoluteUri(Navigation.Uri).AbsolutePath)
        {
            return;
        }

        var leave = false;
        try
        {
            leave = await JS.InvokeAsync<bool>("confirm", "Leave this page and drop your unsaved changes?");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
        }

        if (!leave) context.PreventNavigation();
    }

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
                : "Connecting is optional. The calendar only needs the client ID.";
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

            if (!HasSimklAccessToken) return "Not connected";
            return _simklSync is { Failed: true } ? "Sync failed" : "Connected";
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

            if (!HasSimklAccessToken) return "idle";
            return _simklSync is { Failed: true } ? "pending" : "connected";
        }
    }

    private ProviderAvailability StatusAvailability(ProviderAvailability loaded) =>
        _statusLoaded switch { true => loaded, false => ProviderAvailability.Unknown, null => ProviderAvailability.Loading };

    private RenderFragment StatusBadge(string name, ProviderAvailability status) => builder =>
    {
        builder.OpenElement(0, "span");
        builder.AddAttribute(1, "class", $"integration-status {status.CssClass}");
        builder.AddContent(2, $"{name}: {status.Text}");
        builder.CloseElement();
    };

    private ProviderAvailability ViewSyncProviderStatus()
    {
        if (_viewSyncLoadFailed)
        {
            return ProviderAvailability.Unknown;
        }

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
        if (!_form.Values.Sonarr.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        if (!CanLoadSonarrOptions())
        {
            return ProviderAvailability.NeedsSetup;
        }

        return HasLoadedOptions(_form.SonarrOptions) ? ProviderAvailability.Online : ProviderAvailability.Available;
    }

    private ProviderAvailability RadarrProviderStatus()
    {
        if (!_form.Values.Radarr.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        if (!CanLoadRadarrOptions())
        {
            return ProviderAvailability.NeedsSetup;
        }

        return HasLoadedOptions(_form.RadarrOptions) ? ProviderAvailability.Online : ProviderAvailability.Available;
    }

    private ProviderAvailability TmdbProviderStatus()
    {
        return string.IsNullOrWhiteSpace(_form.ShownSecret(SecretField.TmdbBearerToken))
            ? ProviderAvailability.NeedsSetup
            : ProviderAvailability.Available;
    }

    private ProviderAvailability TvmazeProviderStatus()
    {
        return _form.Values.Sources.Tvmaze.Enabled
            ? ProviderAvailability.Available
            : ProviderAvailability.Disabled;
    }

    private ProviderAvailability TraktProviderStatus()
    {
        return EnabledWithRequiredValue(_form.Values.Sources.Trakt.Enabled, _form.ShownSecret(SecretField.TraktClientId));
    }

    private ProviderAvailability WatchmodeAvailabilityProviderStatus()
    {
        return EnabledWithRequiredValue(
            _form.Values.Sources.Watchmode.Enabled && _form.Values.Sources.Watchmode.EnableAvailabilityEnrichment,
            _form.ShownSecret(SecretField.WatchmodeApiKey));
    }

    private ProviderAvailability SimklProviderStatus()
    {
        if (!_form.Values.Sources.Simkl.Enabled)
        {
            return ProviderAvailability.Disabled;
        }

        // The release calendar is all SIMKL does here, and it needs only the client ID.
        return string.IsNullOrWhiteSpace(_form.ShownSecret(SecretField.SimklClientId))
            ? ProviderAvailability.NeedsSetup
            : ProviderAvailability.Available;
    }

    private ProviderAvailability OmdbProviderStatus()
    {
        return EnabledWithRequiredValue(_form.Values.Sources.Omdb.Enabled, _form.ShownSecret(SecretField.OmdbApiKey));
    }

    private ProviderAvailability FanartProviderStatus()
    {
        return EnabledWithRequiredValue(_form.Values.Sources.Fanart.Enabled, _form.ShownSecret(SecretField.FanartApiKey));
    }

    private ProviderAvailability TheTvdbProviderStatus()
    {
        return EnabledWithRequiredValue(_form.Values.Sources.TheTvdb.Enabled, _form.ShownSecret(SecretField.TheTvdbApiKey));
    }

    private ProviderAvailability WikimediaProviderStatus()
    {
        return _form.Values.Sources.Wikimedia.Enabled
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
            await LoadSimklSyncAsync();
            // Off the page's thread: walking the cache files is slow on a NAS disk.
            _cacheSummary = await Task.Run(() => CacheInspector.GetSummary(_disposeCancellation.Token), _disposeCancellation.Token);
            _jobEvents = await BackgroundJobTimeline.GetRecentAsync(_disposeCancellation.Token);
            _sourceHealth = await SourceHealthService.GetOverviewAsync(_disposeCancellation.Token);
            _systemStatus = ServiceProvider.GetService<SystemStatusService>() is { } systemStatusService
                ? await systemStatusService.GetAsync(_disposeCancellation.Token)
                : null;
            _statusLoaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // What was read before may no longer be true.
            (_statusLoaded, _cacheSummary, _jobEvents, _sourceHealth, _systemStatus) = (false, null, [], null, null);
            ShowToast(ToastKind.Error, "Status failed", ex.Message);
        }
    }

    private async Task BackfillScoresAsync()
    {
        _isBackfillingScores = true;
        try
        {
            var result = await DataMaintenanceService.BackfillRecentScoresAsync(_disposeCancellation.Token);
            _maintenanceResult = $"Checked {result.ScannedCount.ToString("N0", CultureInfo.InvariantCulture)} saved cards and updated {result.ChangedCount.ToString("N0", CultureInfo.InvariantCulture)}.";
            ShowToast(ToastKind.Success, "Missing scores filled", _maintenanceResult);
            await RefreshLocalStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Filling scores failed", ex.Message);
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
            // The box can be changed while the export runs; the message is about the text that was made.
            var includeSecrets = _includeBackupSecrets;
            _backupJson = await SettingsBackupService.ExportAsync(includeSecrets, _disposeCancellation.Token);
            var message = includeSecrets
                ? "Settings backup JSON is ready with API secrets included."
                : "Settings backup JSON is ready with API secrets redacted.";
            ShowToast(ToastKind.Success, "Backup exported", message);
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Backup failed", ex.Message);
        }
    }

    private Task ImportBackupAsync() => ReplaceFormAsync(async () =>
    {
        // View sync is not part of a backup, so only the form is at risk.
        if (_form.HasUnsavedChanges && !await JS.InvokeAsync<bool>("confirm",
                "Importing replaces the settings on this page and drops your unsaved changes. Import anyway?")) return null;

        // Closing the page does not stop an import halfway.
        var importNotices = await SettingsBackupService.ImportAsync(_backupJson, CancellationToken.None);
        // The backup was chosen later than the code, so a token that still arrives must not replace what it brought.
        if (_simklConnection is not null) EndSimklConnection(_simklConnection, "The import ended the SIMKL code. Connect SIMKL again if you still need it.");
        var form = new SettingsForm(await SettingsStore.GetAsync(_disposeCancellation.Token));
        await RefreshLocalStatusAsync();
        ShowToast(ToastKind.Success, "Backup imported", "Settings were restored from the backup JSON.");
        foreach (var notice in importNotices)
        {
            AddKeyNotice(notice);
        }

        return form;
    }, "Import failed");

    private async Task LoadSimklSyncAsync()
    {
        // Not cancelled with the page: a save that is under way goes on after it closes.
        if (ServiceProvider.GetService<ISimklLibrary>() is { } library)
            _simklSync = await library.ReadStatusAsync(CancellationToken.None);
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
            _form = new SettingsForm(await SettingsStore.GetAsync());
            _showTmdbRequiredNotice = showTmdbRequiredNotice && HasMissingTmdbToken();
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
        return string.IsNullOrWhiteSpace(_form.ShownSecret(SecretField.TmdbBearerToken));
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
        // Sonarr and Radarr can take seconds to answer, so the form does not wait for them. Only the page in the browser
        // asks them, not the HTML that is sent before it.
        var details = Task.CompletedTask;
        if (!_isLoading && _loadError is null && !_detailsRequested)
        {
            _detailsRequested = true;
            details = Task.WhenAll(ShowWhenDoneAsync(LoadConfiguredOptionsAsync(_form)), ShowWhenDoneAsync(RefreshLocalStatusAsync()));
            // Shows that the options are being loaded.
            StateHasChanged();
        }

        if (firstRender) await LoadViewSyncOverviewAsync();
        await details;
    }

    private async Task ShowWhenDoneAsync(Task load)
    {
        try
        {
            await load;
            if (!_disposeCancellation.IsCancellationRequested) StateHasChanged();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
    }

    private async Task LoadViewSyncOverviewAsync()
    {
        _viewSyncLoadFailed = false;
        try
        {
            _viewSyncDeviceId = await JS.InvokeAsync<string?>("premiereViewSync.getOrCreateDeviceId")
                ?? Guid.NewGuid().ToString("N");
            _viewSyncOverview = await ViewSyncService.GetOverviewAsync(_viewSyncDeviceId, _disposeCancellation.Token);
            ApplyViewSyncOverview(_viewSyncOverview);
            _viewSyncLoaded = true;
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException) when (_disposeCancellation.IsCancellationRequested)
        {
        }
        // A sleeping phone does not answer in time, and that is a cancellation too.
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException or OperationCanceledException)
        {
            _viewSyncLoadFailed = true;
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "View sync overview load failed.");
            _viewSyncLoadFailed = true;
            await InvokeAsync(StateHasChanged);
        }
    }

    private void ApplyViewSyncOverview(ViewSyncOverview overview)
    {
        _viewSyncOverview = overview;
        _viewSyncGroupBeforeOff = null;     // what was loaded or saved is the choice now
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

    // A device in a group is saved as syncing, so switching the sync off also leaves the group. Ticking it again
    // before saving brings the group back.
    private string? _viewSyncGroupBeforeOff;

    private void LeaveViewSyncGroupWhenOff()
    {
        if (_viewSyncEnabled)
        {
            _selectedViewSyncGroupId ??= _viewSyncGroupBeforeOff;
            return;
        }

        _viewSyncGroupBeforeOff = _selectedViewSyncGroupId;
        _selectedViewSyncGroupId = null;
    }

    private void SelectViewSyncGroup(string groupId)
    {
        _selectedViewSyncGroupId = groupId;
        _viewSyncEnabled = true;
    }

    private async Task<bool> SaveViewSyncSettingsAsync()
    {
        if (string.IsNullOrWhiteSpace(_viewSyncDeviceId))
        {
            return false;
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
            return true;
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "View sync failed", ex.Message);
            return false;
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

    /// <summary>One code that SIMKL gave out, and the client ID it belongs to.</summary>
    private sealed class SimklConnection(string clientId, SimklPinCodeResult pin)
    {
        public string ClientId { get; } = clientId;
        public SimklPinCodeResult Pin { get; } = pin;
        public CancellationTokenSource Stopped { get; } = new();

        // SIMKL gives the token only once, so the button and the automatic check never ask at the same time.
        public SemaphoreSlim Checks { get; } = new(1, 1);

        // Kept until it is stored, so a database error does not lose it.
        public string? Token { get; set; }
        public object? TokenEditBefore { get; set; }
    }

    private async Task ConnectSimklAsync()
    {
        var shown = _simklConnection;
        await RunInTurnAsync(async form =>
        {
            // The second click of a double click must not replace the code that the first one just showed.
            if (!ReferenceEquals(shown, _simklConnection)) return;

            _isRequestingSimklPin = true;
            try
            {
                if ((form.HasUnsavedChanges || HasUnsavedViewSync) && !await JS.InvokeAsync<bool>("confirm",
                        "Connecting SIMKL first saves all unsaved changes on this page. Save them and connect?")) return;
                if (!await SaveFormAsync(form)) return;
                if (HasUnsavedViewSync) await SaveViewSyncSettingsAsync();

                var clientId = form.ShownSecret(SecretField.SimklClientId).Trim();
                var pin = await SimklClient.RequestPinCodeAsync(clientId, _disposeCancellation.Token);
                if (!pin.Success || string.IsNullOrWhiteSpace(pin.UserCode))
                {
                    if (_simklConnection is null) _simklAuthorizationStatus = null;
                    ShowToast(ToastKind.Error, "SIMKL PIN failed", pin.Error ?? "SIMKL did not return a PIN.");
                    return;
                }

                // SIMKL gave the token of the shown code already, and gives it only once. That one is stored below.
                if (_simklConnection is { Token: not null }) return;

                // Only now: until there is a new code, the old one may still be used.
                if (_simklConnection is not null) EndSimklConnection(_simklConnection, null);
                _simklConnection = new SimklConnection(clientId, pin);
                _simklAuthorizationStatus = "Waiting for authorization";
                _ = PollSimklAuthorizationAsync(_simklConnection);
                ShowToast(ToastKind.Info, "SIMKL authorization started", "Open SIMKL, enter the displayed code, and leave this page open.");
            }
            catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
            {
                ShowToast(ToastKind.Error, "SIMKL PIN failed", ex.Message);
            }
            finally
            {
                _isRequestingSimklPin = false;
            }
        });

        if (_simklConnection is { Token: not null }) await SaveSimklTokenAfterAuthorizationAsync();
    }

    private async Task SaveSimklTokenAfterAuthorizationAsync()
    {
        if (_simklConnection is not { } connection)
        {
            return;
        }

        _isCheckingSimklPin = true;
        try
        {
            await CheckSimklConnectionAsync(connection, showToast: true, _disposeCancellation.Token);
        }
        catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
        {
            ShowToast(ToastKind.Error, "SIMKL authorization failed", ex.Message);
        }
        catch (Exception) when (_disposeCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            _isCheckingSimklPin = false;
        }
    }

    private async Task PollSimklAuthorizationAsync(SimklConnection connection)
    {
        var expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, connection.Pin.ExpiresInSeconds));
        var delay = TimeSpan.FromSeconds(Math.Clamp(connection.Pin.IntervalSeconds, 1, 60));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Stopped.Token, _disposeCancellation.Token);

        try
        {
            while (DateTimeOffset.UtcNow < expiresAtUtc)
            {
                await Task.Delay(delay, cancellation.Token);
                try
                {
                    if (await CheckSimklConnectionAsync(connection, showToast: false, cancellation.Token))
                    {
                        return;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    _simklAuthorizationStatus = connection.Token is null
                        ? $"Waiting for authorization. Last check failed: {ex.Message}"
                        : $"SIMKL accepted the code, but the token is not saved yet: {ex.Message}";
                    await InvokeAsync(StateHasChanged);
                }
            }

            if (ReferenceEquals(connection, _simklConnection) && connection.Token is null)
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

    /// <returns>True when this code needs no further check.</returns>
    private async Task<bool> CheckSimklConnectionAsync(SimklConnection connection, bool showToast, CancellationToken cancellationToken)
    {
        await connection.Checks.WaitAsync(cancellationToken);
        try
        {
            if (!ReferenceEquals(connection, _simklConnection)) return true;

            if (connection.Token is null)
            {
                connection.TokenEditBefore = _form.SimklTokenEdit;
                // Not cancelled when the page closes: SIMKL may already have handed out the token. The HTTP timeout still applies.
                var result = await SimklClient.CheckPinCodeAsync(connection.Pin.UserCode!, connection.ClientId, CancellationToken.None);
                if (!ReferenceEquals(connection, _simklConnection)) return true;

                switch (result.Status)
                {
                    case SimklPinStatus.Authorized when !string.IsNullOrWhiteSpace(result.AccessToken):
                        connection.Token = result.AccessToken.Trim();
                        break;
                    case SimklPinStatus.Pending:
                        _simklAuthorizationStatus = "Waiting for authorization";
                        if (showToast)
                        {
                            ShowToast(ToastKind.Info, "SIMKL authorization pending", result.Message ?? "Enter the displayed code on SIMKL, then check again.");
                        }

                        return false;
                    case SimklPinStatus.SlowDown:
                        _simklAuthorizationStatus = "Waiting for authorization";
                        if (showToast)
                        {
                            ShowToast(ToastKind.Info, "SIMKL asked to slow down", result.Message ?? "Wait a few seconds before checking again.");
                        }

                        return false;
                    default:
                        EndSimklConnection(connection, result.Message ?? "Authorization failed");
                        if (showToast)
                        {
                            ShowToast(ToastKind.Error, "SIMKL authorization failed", result.Message ?? "SIMKL did not authorize this PIN.");
                        }

                        return true;
                }
            }

            await StoreSimklTokenAsync(connection, connection.Token);
            return true;
        }
        finally
        {
            connection.Checks.Release();
            await InvokeAsync(StateHasChanged);
        }
    }

    /// <summary>
    /// Stores only the returned token. Closing the page does not stop this: SIMKL does not give the token a second time.
    /// </summary>
    private async Task StoreSimklTokenAsync(SimklConnection connection, string token)
    {
        await _turn.WaitAsync();
        try
        {
            // An import or a newer code took its place while this one waited.
            if (!ReferenceEquals(connection, _simklConnection)) return;

            IntegrationSettings settings;
            long before;
            while (true)
            {
                settings = await SettingsStore.GetAsync();
                before = settings.Revision;
                if (settings.Sources.Simkl.ClientId.Trim() != connection.ClientId)
                {
                    EndSimklConnection(connection, null);
                    ShowToast(ToastKind.Error, "SIMKL not connected", "The SIMKL client ID was changed in the meantime. Connect SIMKL again.");
                    return;
                }

                settings.Sources.Simkl.AccessToken = token;
                try
                {
                    await SettingsStore.SaveAsync(settings);
                    break;
                }
                catch (SettingsChangedException)
                {
                    // Another page saved between the two lines above. Put the token in what it stored.
                }
            }

            _form.AcceptSimklToken(settings, connection.TokenEditBefore);
            if (_conflict?.Revision == before)
            {
                _conflict.Revision = settings.Revision;
            }

            EndSimklConnection(connection, null);
            await LoadSimklSyncAsync();
            ShowToast(ToastKind.Success, "SIMKL connected", "Access token was saved locally.");
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>A shown code is of no use once this page saved or loaded another client ID.</summary>
    private void EndSimklConnectionOfAnotherClient()
    {
        if (_simklConnection is { } connection && connection.ClientId != _form.ShownSecret(SecretField.SimklClientId).Trim())
        {
            EndSimklConnection(connection, null);
        }
    }

    private void EndSimklConnection(SimklConnection connection, string? status)
    {
        connection.Stopped.Cancel();
        if (ReferenceEquals(connection, _simklConnection))
        {
            _simklConnection = null;
            _simklAuthorizationStatus = status;
        }
    }

    private Task SaveAsync() => SaveChangesAsync(null);

    private Task SaveChangesAsync(SettingsConflict? overwrite) => RunInTurnAsync(async form =>
    {
        // The notice was answered or renewed while this click waited.
        if (overwrite is not null && !ReferenceEquals(overwrite, _conflict)) return;

        _isSaving = true;
        try
        {
            if (!await SaveFormAsync(form, overwrite?.Revision)) return;
            // The failure has its own message, and "saved" next to it would hide it.
            if (HasUnsavedViewSync && !await SaveViewSyncSettingsAsync()) return;

            ShowToast(ToastKind.Success, "Settings saved", "Integration and source API parameters were saved to the local database.");
            if (!HasUnsavedChanges && !HasMissingTmdbToken() && !string.IsNullOrWhiteSpace(_tmdbReturnUrl))
            {
                Navigation.NavigateTo(_tmdbReturnUrl, replace: true);
            }
        }
        catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
        {
            ShowToast(ToastKind.Error, "Settings not saved", ex.Message);
        }
        finally
        {
            _isSaving = false;
        }
    });

    private async Task LoadConfiguredOptionsAsync(SettingsForm form)
    {
        var timeout = TimeSpan.FromSeconds(3);
        await Task.WhenAll(
            CanLoadSonarrOptions() ? LoadSonarrOptionsCoreAsync(form, showToast: false, timeout) : Task.CompletedTask,
            CanLoadRadarrOptions() ? LoadRadarrOptionsCoreAsync(form, showToast: false, timeout) : Task.CompletedTask);
    }

    private Task LoadSonarrOptionsAsync() => LoadSonarrOptionsCoreAsync(_form, showToast: true);

    private async Task LoadSonarrOptionsCoreAsync(SettingsForm form, bool showToast, TimeSpan? timeout = null)
    {
        _sonarrLoads++;
        try
        {
            await LoadArrOptionsAsync(form, "Sonarr", SecretField.SonarrApiKey, () => form.Values.Sonarr.BaseUrl, showToast, timeout,
                (key, token) => ArrService.GetSonarrOptionsAsync(form.Values.Sonarr with { ApiKey = key }, token), form.UseSonarrOptions);
        }
        finally
        {
            _sonarrLoads--;
        }
    }

    private Task LoadRadarrOptionsAsync() => LoadRadarrOptionsCoreAsync(_form, showToast: true);

    private async Task LoadRadarrOptionsCoreAsync(SettingsForm form, bool showToast, TimeSpan? timeout = null)
    {
        _radarrLoads++;
        try
        {
            await LoadArrOptionsAsync(form, "Radarr", SecretField.RadarrApiKey, () => form.Values.Radarr.BaseUrl, showToast, timeout,
                (key, token) => ArrService.GetRadarrOptionsAsync(form.Values.Radarr with { ApiKey = key }, token), form.UseRadarrOptions);
        }
        finally
        {
            _radarrLoads--;
        }
    }

    private async Task LoadArrOptionsAsync(SettingsForm form, string name, SecretField keyField, Func<string> baseUrl, bool showToast,
        TimeSpan? timeout, Func<string, CancellationToken, Task<ArrConnectionOptions>> load, Action<ArrConnectionOptions> use)
    {
        if (form.OwnerChanged(keyField) && form.Draft(keyField) is null)
        {
            if (showToast)
            {
                ShowToast(ToastKind.Error, $"{name} API key required", $"The {name} URL changed, so the saved API key is not sent to it. Type the API key to test the connection.");
            }

            return;
        }

        var (url, key) = (baseUrl(), form.EffectiveSecret(keyField));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellation.Token);
        if (timeout is { } limit) cancellation.CancelAfter(limit);
        try
        {
            var options = await load(key, cancellation.Token);
            if (!ReferenceEquals(form, _form)) return;
            if (baseUrl() != url || form.EffectiveSecret(keyField) != key)
            {
                if (showToast)
                {
                    ShowToast(ToastKind.Info, $"{name} options not used", "The URL or API key changed while they were loading. Load the options again.");
                }

                return;
            }

            use(options);
            if (showToast)
            {
                ShowToast(ToastKind.Success, $"{name} connected", "Root folders and quality profiles were loaded.");
            }
        }
        catch (Exception ex) when (!_disposeCancellation.IsCancellationRequested)
        {
            if (showToast && ReferenceEquals(form, _form))
            {
                ShowToast(ToastKind.Error, $"{name} connection failed", ex.Message);
            }
        }
        catch (Exception) when (_disposeCancellation.IsCancellationRequested)
        {
            // Nobody sees this page any more, and an error that gets out would end the whole session.
        }
    }

    private bool CanLoadSonarrOptions()
    {
        return _form.Values.Sonarr.Enabled
            && !string.IsNullOrWhiteSpace(_form.Values.Sonarr.BaseUrl)
            && !string.IsNullOrWhiteSpace(_form.EffectiveSecret(SecretField.SonarrApiKey));
    }

    private bool CanLoadRadarrOptions()
    {
        return _form.Values.Radarr.Enabled
            && !string.IsNullOrWhiteSpace(_form.Values.Radarr.BaseUrl)
            && !string.IsNullOrWhiteSpace(_form.EffectiveSecret(SecretField.RadarrApiKey));
    }

    private void ShowToast(ToastKind kind, string title, string message)
    {
        var toast = new ToastMessage(Guid.NewGuid(), kind, title, message);
        ToastMessage.AddTo(_toasts, toast);

        // An error stays until it is dismissed, so it can be read and acted on.
        if (kind != ToastKind.Error) _ = RemoveToastAfterDelayAsync(toast.Id, _disposeCancellation.Token);
    }

    private void DismissToast(Guid id) => _toasts.RemoveAll(toast => toast.Id == id);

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
        _simklConnection?.Stopped.Cancel();
        // Not disposed: a save or a returned SIMKL token may still be stored after the page is closed.
    }

    private sealed record ProviderAvailability(string Text, string CssClass)
    {
        public static ProviderAvailability Online { get; } = new("Online", "online");
        public static ProviderAvailability Available { get; } = new("Configured", "configured");
        public static ProviderAvailability NeedsSetup { get; } = new("Needs setup", "needs-setup");
        public static ProviderAvailability Disabled { get; } = new("Disabled", "disabled");
        public static ProviderAvailability Loading { get; } = new("Loading", "disabled");
        public static ProviderAvailability Unknown { get; } = new("Unknown", "disabled");
    }
}
