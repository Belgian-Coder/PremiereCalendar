using System.Collections.Immutable;
using System.Globalization;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.JSInterop;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public partial class Calendar
{
    private CalendarPageMode _pageMode;
    private CalendarFilters _filters = CalendarFilters.CreateDefault();
    private FilterCatalog _filterCatalog = new();
    private IReadOnlyList<PremiereItem> _items = [];
    private IReadOnlyList<PremiereItem> _visibleItems = [];
    private IReadOnlyList<HiddenTitle> _hiddenTitles = [];
    private long _hiddenTitlesReads;
    private HashSet<string> _hiddenKeys = [];
    private bool _preserveStreamedItemOrder;
    private IntegrationSettings _integrationSettings = new();
    private readonly List<LoadProgressEntry> _loadProgress = [];
    private IReadOnlyList<LoadProgressEntry> _groupedLoadProgressCache = [];
    private int _loadProgressVersion;
    private int _groupedLoadProgressCacheVersion = -1;
    private bool _groupedLoadProgressCacheLoadingState;
    // Replaced on every change, so the week board sees it.
    private ImmutableDictionary<string, ArrAddState> _arrAddStates = ImmutableDictionary<string, ArrAddState>.Empty;
    private ArrLibrary _arrLibrary = ArrLibrary.Empty;
    private readonly List<ToastMessage> _toasts = [];
    private IReadOnlyList<CacheFreshnessEntry> _cacheFreshness = [];
    // True while the retained freshness entries still describe the previous scope.
    private bool _cacheFreshnessChecking;
    private IReadOnlyList<CalendarFilterPreset> _filterPresets = [];
    private CalendarVisitChangeSummary? _visitChangeSummary;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private SimklMarks _simklMarks = SimklMarks.Empty;
    private CancellationTokenSource? _loadCancellation;
    private PageLoadDiagnostic? _pageLoadDiagnostic;
    private PageRenderDiagnostic? _pendingPageRenderDiagnostic;
    private long _cacheFreshnessRevision;
    private string? _displayScopeKey;
    private bool _isFilterPaneOpen;
    private string? _imageCacheVersion;
    private string? _error;
    private IReadOnlyList<SourceUnavailableNotice> _unavailableSources = [];
    private string? _sourceProgressFilter;
    private DateOnly? _selectedDay;
    private bool _isLoading = true;
    private bool _isEnriching;
    private bool _sourcesMissing;
    private bool _isStillLoading;
    private bool _hasCalendarReadySnapshot;
    private bool _isRefreshingStaleCache;
    private bool _isQueryProgressExpanded;
    private bool _isCommandPaletteOpen;
    private bool _compactDensity;
    private bool _isSavingPreset;
    private bool _hasRendered;
    private bool _focusCalendarHeadingAfterRender;
    private bool _integrationSettingsLoaded;
    private bool _hasLoadedAtLeastOnce;
    private string _presetName = "";
    private CalendarFilterPreset? _deletedPreset;
    private bool _forceLoadOnNextLocationChange;
    private Task? _filterCatalogLoad;
    private bool _filterCatalogFailed;
    // Set when a handler reset the displayed week before navigating; the next location change must load
    // even if a view-sync state resets _forceLoadOnNextLocationChange in between.
    private bool _pendingScopeLoad;
    private bool _isDisposed;
    private bool _viewSyncInitialized;
    private bool _applyingViewSyncNavigation;
    private bool _suppressLocalFilterRestoreOnce;
    // The view of the group is unknown, so what this page shows by itself must not replace it.
    private bool _viewSyncReadFailed;
    private string? _viewSyncDeviceId;
    private ViewSyncOverview? _viewSyncOverview;
    private ViewSyncGroupState? _queuedViewSyncState;
    // The view that this page and the group are known to share, so opening it needs no publishing.
    private string? _lastPublishedViewSyncUrl;
    // The address of the last choice that was made on this page. Only that one, and an address that the user opened as a
    // new page, become the view of the group. Back, menu links and restored filters are no choice.
    private string? _chosenUrl;
    private bool _openedByUser;
    private readonly Dictionary<string, long> _lastAppliedViewSyncRevisions = new(StringComparer.OrdinalIgnoreCase);
    private long _locationChangeRevision;
    // The page of the last address. _pageMode follows later, after the browser and the database answered.
    private CalendarPageMode _locationMode;

    private string PageTitleText()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "Series Calendar",
            CalendarPageMode.Movies => "Movie Calendar",
            _ => "Premiere Calendar"
        };
    }

    private string CalendarModeLabel()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "Series",
            CalendarPageMode.Movies => "Movies",
            _ => "All"
        };
    }

    private string CalendarScopeBadgeText()
    {
        return _pageMode != CalendarPageMode.Movies
            && _filters.SeriesFilters.SeriesDateMode == SeriesDateMode.NewSeriesOnly
                ? "New only"
                : string.Empty;
    }

    private string CompactWeekRangeText()
    {
        var start = _filters.WeekStart;
        var end = start.AddDays(6);

        if (start.Year == end.Year)
        {
            return $"{start.ToString("dd MMM", CultureInfo.InvariantCulture)}-{end.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}";
        }

        return $"{start.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}-{end.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}";
    }

    private bool _isSourceWarningExpanded;

    private void ToggleSourceWarning()
    {
        _isSourceWarningExpanded = !_isSourceWarningExpanded;
    }

    private string SourceWarningText()
    {
        var names = string.Join(", ", _unavailableSources.Select(source => source.DisplayName).Distinct());
        var retry = _unavailableSources.Min(source => source.RetryAtUtc).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return $"{names} temporarily unavailable. Results may be incomplete. Next check after {retry}.";
    }

    private string LoadingAnnouncementText(bool hasVisibleItemsForCurrentWeek)
    {
        if (_isLoading && !hasVisibleItemsForCurrentWeek)
        {
            return "Loading premieres for the selected week…";
        }

        return _isEnriching ? "Calendar ready. Updating details." : "";
    }

    private string VisibleResultCountText()
    {
        var count = _visibleItems.Count;
        if (_isLoading && count == 0)
        {
            return "Loading";
        }

        return count == 1
            ? "1 title"
            : $"{count.ToString("N0", CultureInfo.InvariantCulture)} titles";
    }

    private string EyebrowText()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "TV premieres and network discovery",
            CalendarPageMode.Movies => "Movie releases and provider discovery",
            _ => "Local-first TMDb calendar"
        };
    }

    private string SourceSectionTitle()
    {
        return _pageMode == CalendarPageMode.Movies ? "Providers" : "Sources";
    }

    private string SourceDropdownLabel()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "Providers, networks, and web channels",
            CalendarPageMode.Movies => "Streaming and release providers",
            _ => "Providers, networks, and channels"
        };
    }

    private string SourceInputPlaceholder()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "Type a provider, TV network, or web channel",
            CalendarPageMode.Movies => "Type a streaming provider",
            _ => "Type a provider, TV network, or channel"
        };
    }

    private string SourceInputAriaLabel()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => "Provider, TV network, or web channel",
            CalendarPageMode.Movies => "Streaming provider",
            _ => "Source, network, or channel"
        };
    }

    protected override async Task OnInitializedAsync()
    {
        _locationMode = _pageMode = ResolvePageMode();
        ApplyQueryParameters();
        ApplyPageMode();
        // Before the first wait: the page renders there, and that render can already navigate.
        Navigation.LocationChanged += OnLocationChanged;
        ViewSyncService.StateChanged += OnViewSyncStateChanged;
        ViewSyncService.DeviceChanged += OnViewSyncDeviceChanged;
        HiddenTitleService.Changed += OnHiddenTitlesChanged;
        await LoadHiddenTitlesAsync();
        RecalculateVisibleItems();
        await LoadPresetsAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        CompletePageRenderDiagnostic();
        if (firstRender)
        {
            try
            {
                _compactDensity = await JS.InvokeAsync<bool>("premiereCalendarDensity.initialize", "premiere-calendar:density");
            }
            // A sleeping phone does not answer in time; the load below must still run.
            catch (Exception ex) when (ex is JSException || ex is OperationCanceledException && !_isDisposed) { }
        }
        if (_focusCalendarHeadingAfterRender)
        {
            // One attempt per request; progress renders must never refocus the heading.
            _focusCalendarHeadingAfterRender = false;
            await FocusCalendarHeadingAsync();
        }

        if (!firstRender)
        {
            return;
        }

        _hasRendered = true;
        await InitializeViewSyncAsync();
        var location = Navigation.Uri;
        if (await ApplyLatestSyncedUrlIfNeededAsync(location)
            // The user opened another page meanwhile, and that page follows the group by itself.
            || ResolvePageMode(Navigation.Uri) != ResolvePageMode(location))
        {
            // The load follows from the location handler, which never loads the filter catalog.
            StartFilterCatalogLoadInBackground();
            return;
        }

        if (await RestoreSavedFiltersIfNeededAsync(Navigation.Uri))
        {
            StartFilterCatalogLoadInBackground();
            return;
        }

        // The browser can take up to a minute to answer the calls above. When the page is gone by then, its services are too.
        if (_isDisposed) return;

        var diagnostic = BeginPageLoadDiagnostic(forceRefresh: false);
        if (!await LoadIntegrationSettingsAsync(diagnostic))
        {
            RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = "precondition_failed", Reason = "settings" });
            return;
        }

        if (RedirectToSettingsIfTmdbMissing())
        {
            RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = "precondition_failed", Reason = "missing_configuration" });
            return;
        }

        // A URL that carries filter parameters is rewritten once to the explicit form so it
        // can be shared; a plain URL keeps its view-sync and saved-filter semantics.
        var canonicalUrl = CanonicalFilterUrlIfNeeded();
        var openedUrl = canonicalUrl ?? Navigation.Uri;
        if (_openedByUser
            && !_viewSyncReadFailed
            && NamesTheCalendar(openedUrl)
            && !string.Equals(ToRelativeCalendarUrl(openedUrl), _lastPublishedViewSyncUrl, StringComparison.Ordinal))
        {
            await PublishCurrentViewSyncUrlAsync(openedUrl);
        }
        if (canonicalUrl is not null)
        {
            // Mark the scope as displayed first so the location handler sees no change and does not reload.
            ResetDisplayedStateForScopeChange();
            UpdateUrl(replace: true, forceLoadOnChange: false, chosen: false);
        }

        // The catalog renders again when it arrives so an already-open filter dialog gets its options.
        StartFilterCatalogLoadInBackground();
        await LoadAsync(forceRefresh: false, diagnostic);
    }

    private Task EnsureFilterCatalogLoadStarted()
    {
        if (_filterCatalogLoad is null || (_filterCatalogFailed && _filterCatalogLoad.IsCompleted))
        {
            _filterCatalogFailed = false;
            _filterCatalogLoad = LoadFilterCatalogAsync();
        }

        return _filterCatalogLoad;
    }

    private void StartFilterCatalogLoadInBackground()
    {
        _ = RenderAfterFilterCatalogLoadAsync(EnsureFilterCatalogLoadStarted());
    }

    private async Task RenderAfterFilterCatalogLoadAsync(Task load)
    {
        try
        {
            await load;
            await InvokeAsync(() =>
            {
                if (!_isDisposed)
                {
                    StateHasChanged();
                }
            });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Rendering after the filter catalog load failed.");
        }
    }

    // A mark that only counts the use of a link (utm_source, fbclid) chooses nothing for the other devices.
    private bool NamesTheCalendar(string calendarUrl) => QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query).Keys
        .Any(QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(calendarUrl).Query).ContainsKey);

    private string? CanonicalFilterUrlIfNeeded()
    {
        if (!HasAnyQuery(Navigation.Uri))
        {
            return null;
        }

        var url = BuildFilterUrl();
        return string.Equals(Navigation.Uri, url, StringComparison.Ordinal) ? null : url;
    }

    private async Task ToggleDensityAsync()
    {
        try { _compactDensity = await JS.InvokeAsync<bool>("premiereCalendarDensity.toggle", "premiere-calendar:density"); } catch (JSException) { return; }
    }

    private async Task ShareCurrentViewAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("premiereCalendarActions.copyText", BuildFilterUrl());
            ShowToast(ToastKind.Success, "View link copied", "The current route, week, and filters are ready to paste.");
        }
        catch (JSException ex)
        {
            ShowToast(ToastKind.Error, "Copy failed", ex.Message);
        }
    }

    private string CalendarFeedUrl => Navigation.ToAbsoluteUri(CalendarFeed.Path.TrimStart('/')).AbsoluteUri;

    // A webcal address opens the calendar app's subscribe question; the server sends it on to https.
    private string CalendarFeedSubscribeUrl => "webcal" + CalendarFeedUrl[CalendarFeedUrl.IndexOf(':')..];

    private async Task CopyCalendarFeedUrlAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("premiereCalendarActions.copyText", CalendarFeedUrl);
            ShowToast(ToastKind.Success, "Calendar address copied", "Add it as a subscribed calendar on your phone. If the app is only reachable at home, save it on the phone, not in iCloud.");
        }
        catch (JSException ex)
        {
            ShowToast(ToastKind.Error, "Copy failed", ex.Message);
        }
    }

    private async Task ExportVisibleItemsAsync(string format)
    {
        var normalizedFormat = format.ToLowerInvariant();
        var (content, contentType) = normalizedFormat switch
        {
            "ics" => (CalendarExportService.ToIcs(_visibleItems), "text/calendar;charset=utf-8"),
            "csv" => (CalendarExportService.ToCsv(_visibleItems), "text/csv;charset=utf-8"),
            "json" => (CalendarExportService.ToJson(_visibleItems), "application/json;charset=utf-8"),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported calendar export format.")
        };

        var route = _pageMode.ToString().ToLowerInvariant();
        var fileName = $"premiere-calendar-{route}-{_filters.WeekStart:yyyy-MM-dd}.{normalizedFormat}";
        try
        {
            await JS.InvokeVoidAsync("premiereCalendarActions.downloadText", fileName, contentType, content);
            ShowToast(ToastKind.Success, "Export ready", $"Downloaded {_visibleItems.Count:N0} visible premieres as {normalizedFormat.ToUpperInvariant()}.");
        }
        catch (JSException ex)
        {
            ShowToast(ToastKind.Error, "Export failed", ex.Message);
        }
    }

    private async Task<bool> LoadIntegrationSettingsAsync(PageLoadDiagnostic? diagnostic = null)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        RecordPageDiagnostic(diagnostic, "settings_started");
        try
        {
            _integrationSettings = await IntegrationSettingsStore.GetAsync();
            _integrationSettingsLoaded = true;
            outcome = "loaded";
            return true;
        }
        catch (OperationCanceledException) when (_disposeCancellation.Token.IsCancellationRequested)
        {
            outcome = "canceled";
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Integration settings load failed.");
            _integrationSettings = new IntegrationSettings();
            _isLoading = false;
            _error = "Settings could not be loaded. Check local database access and try again.";
            await InvokeAsync(() => RequestPageRender(diagnostic, "settings_failure"));
            return false;
        }
        finally
        {
            if (diagnostic is not null) diagnostic.SettingsRecorded = true;
            RecordPageDiagnostic(diagnostic, "settings_completed", new()
            {
                Outcome = outcome, DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
        }
    }

    private async Task<bool> EnsureIntegrationSettingsLoadedAsync(PageLoadDiagnostic? diagnostic = null)
    {
        if (!_integrationSettingsLoaded)
        {
            return await LoadIntegrationSettingsAsync(diagnostic);
        }

        if (diagnostic is { SettingsRecorded: false })
        {
            diagnostic.SettingsRecorded = true;
            RecordPageDiagnostic(diagnostic, "settings_completed", new() { Outcome = "cached", DurationMilliseconds = 0 });
        }
        return true;
    }

    private bool HasTmdbSettings()
    {
        return !string.IsNullOrWhiteSpace(_integrationSettings.Sources.Tmdb.BearerToken);
    }

    private bool RedirectToSettingsIfTmdbMissing()
    {
        if (HasTmdbSettings())
        {
            return false;
        }

        _isLoading = false;
        _error = null;
        _loadProgress.Clear();
        InvalidateLoadProgressCache();
        _sourceProgressFilter = null;
        var returnUrl = TmdbSetupReturnUrl();
        Navigation.NavigateTo($"/settings?reason=tmdb&returnUrl={Uri.EscapeDataString(returnUrl)}", replace: true);
        return true;
    }

    private string TmdbSetupReturnUrl()
    {
        var currentUri = Navigation.ToAbsoluteUri(Navigation.Uri);
        if (string.Equals(currentUri.AbsolutePath, "/settings", StringComparison.OrdinalIgnoreCase))
        {
            var query = QueryHelpers.ParseQuery(currentUri.Query);
            if (query.TryGetValue("returnUrl", out var existingReturnUrl)
                && LocalReturnUrl.IsSafe(existingReturnUrl.ToString()))
            {
                return existingReturnUrl.ToString();
            }
        }

        return currentUri.PathAndQuery;
    }

    private async Task InitializeViewSyncAsync()
    {
        if (_viewSyncInitialized)
        {
            return;
        }

        try
        {
            _openedByUser = await JS.InvokeAsync<bool>("premiereViewSync.takeOpenedByUser");
            _viewSyncDeviceId = await JS.InvokeAsync<string?>("premiereViewSync.getOrCreateDeviceId");
            if (string.IsNullOrWhiteSpace(_viewSyncDeviceId))
            {
                _viewSyncDeviceId = Guid.NewGuid().ToString("N");
            }

            _viewSyncOverview = await ViewSyncService.GetOverviewAsync(_viewSyncDeviceId, _disposeCancellation.Token);
            _viewSyncInitialized = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException or OperationCanceledException)
        {
            _viewSyncInitialized = false;
        }
        catch (Exception ex)
        {
            _viewSyncInitialized = false;
            Logger.LogWarning(ex, "View sync initialization failed.");
        }
    }

    private async Task<bool> ApplyLatestSyncedUrlIfNeededAsync(string location)
    {
        var routeKey = ViewSyncRouteKeyFor(location);
        if (!_viewSyncInitialized
            || _viewSyncOverview?.Device.SyncEnabled != true
            || string.IsNullOrWhiteSpace(_viewSyncDeviceId)
            || routeKey is null)
        {
            return false;
        }

        var meaningful = HasMeaningfulFilterQuery(location);
        ViewSyncLastSeen? lastSeen = null;
        var currentUrl = ToRelativeCalendarUrl(location);
        if (meaningful)
        {
            // An explicit URL normally wins. It only follows the group when it is the URL this device
            // itself last published or applied for the route and the group has moved on since (a reload).
            lastSeen = await GetLastSeenViewSyncAsync(routeKey);
            // A record from another sync group (or from before groups were recorded) counts as unseen.
            if (lastSeen is null
                || !string.Equals(lastSeen.Url, currentUrl, StringComparison.Ordinal)
                || !string.Equals(lastSeen.GroupId, _viewSyncOverview.Device.GroupId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        ViewSyncGroupState? state;
        try
        {
            state = await ViewSyncService.GetLatestStateForDeviceAsync(_viewSyncDeviceId, routeKey, _disposeCancellation.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The page itself must still open.
            _viewSyncReadFailed = string.Equals(ToRelativeCalendarUrl(Navigation.Uri), currentUrl, StringComparison.Ordinal);
            Logger.LogWarning(ex, "The synced view could not be read.");
            return false;
        }

        // The user can go to another page while the view is read.
        if (state is null || !string.Equals(ToRelativeCalendarUrl(Navigation.Uri), currentUrl, StringComparison.Ordinal))
        {
            return false;
        }

        if (lastSeen is not null && state.Revision <= lastSeen.Revision)
        {
            if (string.Equals(state.RelativeUrl, currentUrl, StringComparison.Ordinal))
            {
                _lastPublishedViewSyncUrl = currentUrl;
            }

            return false;
        }

        return await ApplyViewSyncStateAsync(state, force: true, blockLocalRestoreWhenAlreadyCurrent: !meaningful);
    }

    private async Task<ViewSyncLastSeen?> GetLastSeenViewSyncAsync(string routeKey)
    {
        try
        {
            return await JS.InvokeAsync<ViewSyncLastSeen?>("premiereViewSync.getLastSeen", routeKey);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException or OperationCanceledException)
        {
            return null;
        }
    }

    // Fire-and-forget: it never delays navigation and observes its own failures.
    private async Task RememberViewSyncUrlAsync(string relativeUrl, long revision, string groupId)
    {
        if (ViewSyncUrlPolicy.RouteKeyFor(relativeUrl) is not { } routeKey)
        {
            return;
        }

        try
        {
            await JS.InvokeVoidAsync("premiereViewSync.setLastSeen", routeKey, relativeUrl, revision, groupId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException or OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Remembering the view-sync URL failed.");
        }
    }

    private void OnViewSyncStateChanged(object? sender, ViewSyncStateChangedEventArgs args)
    {
        _ = HandleViewSyncStateChangedAsync(args);
    }

    private void OnViewSyncDeviceChanged(object? sender, ViewSyncDevice device)
    {
        _ = HandleViewSyncDeviceChangedAsync(device);
    }

    // Another tab of this browser changed the group in Settings.
    private async Task HandleViewSyncDeviceChangedAsync(ViewSyncDevice device)
    {
        try
        {
            await InvokeAsync(() =>
            {
                if (_isDisposed || _viewSyncOverview is null || !string.Equals(device.DeviceId, _viewSyncDeviceId, StringComparison.Ordinal)) return;

                var groupChanged = !string.Equals(device.GroupId, _viewSyncOverview.Device.GroupId, StringComparison.Ordinal);
                _viewSyncOverview = _viewSyncOverview with { Device = device };
                if (groupChanged)
                {
                    // Every group counts its changes from one, so what was seen in the old group says nothing here.
                    _lastAppliedViewSyncRevisions.Clear();
                    _lastPublishedViewSyncUrl = null;
                }
                if (groupChanged || !device.SyncEnabled) _queuedViewSyncState = null;
                StateHasChanged();
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
        }
    }

    private async Task HandleViewSyncStateChangedAsync(ViewSyncStateChangedEventArgs args)
    {
        try
        {
            await InvokeAsync(async () =>
            {
                if (_isDisposed
                    || !_viewSyncInitialized
                    || _viewSyncOverview?.Device.SyncEnabled != true
                    || !string.Equals(_viewSyncOverview.Device.GroupId, args.GroupId, StringComparison.Ordinal)
                    || !string.Equals(args.State.RouteKey, ViewSyncRouteKeyFor(Navigation.Uri), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(args.State.UpdatedByDeviceId, _viewSyncDeviceId, StringComparison.Ordinal))
                {
                    return;
                }

                await ApplyViewSyncStateAsync(args.State);
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
        }
    }

    private Task<bool> ApplyViewSyncStateAsync(
        ViewSyncGroupState state,
        bool force = false,
        bool blockLocalRestoreWhenAlreadyCurrent = false)
    {
        _lastAppliedViewSyncRevisions.TryGetValue(state.RouteKey, out var lastAppliedRevision);
        if (!force && state.Revision <= lastAppliedRevision)
        {
            return Task.FromResult(false);
        }

        if (!ViewSyncUrlPolicy.TryNormalize(state.RelativeUrl, out var relativeUrl)
            || string.IsNullOrWhiteSpace(relativeUrl))
        {
            return Task.FromResult(false);
        }

        if (!force && _isFilterPaneOpen)
        {
            _queuedViewSyncState = state;
            StateHasChanged();
            return Task.FromResult(true);
        }

        _queuedViewSyncState = null;
        _lastAppliedViewSyncRevisions[state.RouteKey] = Math.Max(lastAppliedRevision, state.Revision);
        _lastPublishedViewSyncUrl = relativeUrl;
        _ = RememberViewSyncUrlAsync(relativeUrl, state.Revision, state.GroupId);
        if (string.Equals(ToRelativeCalendarUrl(Navigation.Uri), relativeUrl, StringComparison.Ordinal))
        {
            _suppressLocalFilterRestoreOnce = blockLocalRestoreWhenAlreadyCurrent;
            return Task.FromResult(false);
        }

        _applyingViewSyncNavigation = true;
        _suppressLocalFilterRestoreOnce = true;
        _forceLoadOnNextLocationChange = !_hasLoadedAtLeastOnce;
        Navigation.NavigateTo(relativeUrl, replace: true);
        return Task.FromResult(true);
    }

    private async Task PublishCurrentViewSyncUrlAsync(string location)
    {
        if (!_viewSyncInitialized
            || string.IsNullOrWhiteSpace(_viewSyncDeviceId)
            || _viewSyncOverview?.Device.SyncEnabled != true
            || string.IsNullOrWhiteSpace(_viewSyncOverview.Device.GroupId))
        {
            return;
        }

        var relativeUrl = ToRelativeCalendarUrl(location);
        if (string.IsNullOrWhiteSpace(relativeUrl))
        {
            return;
        }

        try
        {
            var result = await ViewSyncService.PublishUrlAsync(_viewSyncDeviceId, relativeUrl, _disposeCancellation.Token);
            if (result.State is not null)
            {
                _viewSyncOverview = _viewSyncOverview with { GroupState = result.State };
                _lastAppliedViewSyncRevisions.TryGetValue(result.State.RouteKey, out var lastAppliedRevision);
                _lastAppliedViewSyncRevisions[result.State.RouteKey] = Math.Max(lastAppliedRevision, result.State.Revision);
                if (_queuedViewSyncState is { } queued && queued.Revision <= result.State.Revision) _queuedViewSyncState = null;
            }

            if (result.Published || result.State is not null)
            {
                _lastPublishedViewSyncUrl = relativeUrl;
            }

            if (result.State is { } publishedState
                && (result.Published || string.Equals(publishedState.RelativeUrl, relativeUrl, StringComparison.Ordinal)))
            {
                _ = RememberViewSyncUrlAsync(relativeUrl, publishedState.Revision, publishedState.GroupId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "View sync publish failed.");
        }
    }

    private string? ToRelativeCalendarUrl(string location)
    {
        try
        {
            var uri = Navigation.ToAbsoluteUri(location);
            return CalendarViewSyncNavigationCoordinator.Normalize(uri);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private string? ViewSyncRouteKeyFor(string location)
    {
        return ToRelativeCalendarUrl(location) is { } relativeUrl
            ? ViewSyncUrlPolicy.RouteKeyFor(relativeUrl)
            : null;
    }

    private bool HasAnyQuery(string location)
    {
        try
        {
            return CalendarQueryCodec.HasQuery(Navigation.ToAbsoluteUri(location));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task ApplyQueuedViewSyncAsync()
    {
        if (_queuedViewSyncState is not { } state)
        {
            return;
        }

        _queuedViewSyncState = null;
        _isFilterPaneOpen = false;
        await ApplyViewSyncStateAsync(state, force: true);
    }

    private void DismissQueuedViewSync()
    {
        _queuedViewSyncState = null;
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs args)
    {
        var revision = Interlocked.Increment(ref _locationChangeRevision);
        var forceLoad = _forceLoadOnNextLocationChange;
        var appliesGroupView = _applyingViewSyncNavigation;
        var chosen = _chosenUrl is not null && string.Equals(ToRelativeCalendarUrl(args.Location), ToRelativeCalendarUrl(_chosenUrl), StringComparison.Ordinal);
        if (chosen) _chosenUrl = null;
        _forceLoadOnNextLocationChange = false;
        _applyingViewSyncNavigation = false;
        var nextMode = ResolvePageMode(args.Location);
        var opensAnotherPage = nextMode != _locationMode;
        _locationMode = nextMode;
        _ = HandleLocationChangedAsync(args, revision, forceLoad, appliesGroupView, opensAnotherPage, chosen);
    }

    private async Task HandleLocationChangedAsync(
        LocationChangedEventArgs args,
        long revision,
        bool forceLoad,
        bool appliesGroupView,
        bool opensAnotherPage,
        bool chosen)
    {
        try
        {
            await InvokeAsync(async () =>
            {
                if (!IsLatestLocationChange(revision))
                {
                    return;
                }

                if (!string.Equals(_queuedViewSyncState?.RouteKey, ViewSyncRouteKeyFor(args.Location), StringComparison.OrdinalIgnoreCase))
                {
                    _queuedViewSyncState = null;
                }

                _viewSyncReadFailed = false;

                // Only a menu link has no query at all; the page itself always names the week. As on a first visit, the
                // page then follows the group.
                if (!appliesGroupView
                    && (!HasAnyQuery(args.Location) || opensAnotherPage)
                    && await ApplyLatestSyncedUrlIfNeededAsync(args.Location))
                {
                    return;
                }

                if (!IsLatestLocationChange(revision))
                {
                    return;
                }

                // Default filters do not count as filters in an address, but choosing them is a choice.
                if (chosen) _suppressLocalFilterRestoreOnce = true;
                if (await RestoreSavedFiltersIfNeededAsync(args.Location))
                {
                    return;
                }

                if (!IsLatestLocationChange(revision))
                {
                    return;
                }

                var previousWeekStart = _filters.WeekStart;
                var previousMode = _pageMode;
                var previousSelectedDay = _selectedDay;
                var previousSortMode = _filters.SortMode;
                var previousSortDirection = _filters.SortDirection;
                var previousCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
                _pageMode = ResolvePageMode(args.Location);
                ApplyQueryParameters(args.Location);
                ApplyPageMode();
                var scopeChanged = ResetDisplayedStateForScopeChange();
                if (scopeChanged)
                {
                    // A later location change can overtake this one during the waits below, and then it has to load.
                    _pendingScopeLoad = true;
                    StateHasChanged();
                }
                if (_pageMode != previousMode)
                {
                    await ResetCalendarScrollAsync();
                    await LoadPresetsAsync();
                }

                if (!IsLatestLocationChange(revision))
                {
                    return;
                }

                var nextCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
                var sortChanged = _filters.SortMode != previousSortMode
                    || _filters.SortDirection != previousSortDirection;

                if (chosen)
                {
                    await PublishCurrentViewSyncUrlAsync(args.Location);
                }

                if (!IsLatestLocationChange(revision))
                {
                    return;
                }

                if (forceLoad
                    || _pendingScopeLoad
                    || _filters.WeekStart != previousWeekStart
                    || !string.Equals(previousCriteriaKey, nextCriteriaKey, StringComparison.Ordinal))
                {
                    // Reconcile the new route/filter against the cards already on screen once.
                    // Subsequent streamed batches retain that presentation and append discoveries.
                    RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: false);
                    await LoadAsync();
                }
                else if (sortChanged)
                {
                    RecalculateVisibleItems();
                    StateHasChanged();
                }
                else if (_pageMode != previousMode)
                {
                    StateHasChanged();
                }
                else if (_selectedDay != previousSelectedDay)
                {
                    StateHasChanged();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "Calendar route change stopped after circuit shutdown.");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Calendar route change failed.");
        }
    }

    private bool IsLatestLocationChange(long revision)
    {
        return !_isDisposed && revision == Volatile.Read(ref _locationChangeRevision);
    }

    private async Task LoadFilterCatalogAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        try
        {
            _filterCatalog = await FilterCatalogService.GetCatalogAsync(cancellationToken, forceRefresh);
            _filterCatalogFailed = _filterCatalog.IsIncomplete;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Filter catalog load failed.");
            // Let the next dialog open retry instead of caching the failure.
            _filterCatalogFailed = true;
        }
    }

    // One call per server, so that a slow one does not hold back the marks of the other.
    private async Task UpdateArrLibraryAsync(ArrIntegrationTarget target, bool fresh)
    {
        var token = _disposeCancellation.Token;
        try
        {
            var titles = await ArrIntegrationService.GetTitlesAsync(target, fresh).WaitAsync(token);
            var library = target == ArrIntegrationTarget.Radarr
                ? _arrLibrary with { Movies = titles }
                : _arrLibrary with { Series = titles };
            if (_isDisposed || library == _arrLibrary) return;
            _arrLibrary = library;
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The Sonarr and Radarr marks could not be shown.");
        }
    }

    private async Task UpdateSimklMarksAsync()
    {
        if (PageServices.GetService<ISimklLibrary>() is not { } library) return;
        var token = _disposeCancellation.Token;
        try
        {
            await ShowAsync(await library.ReadAsync(token));
            await ShowAsync(await library.RefreshAsync().WaitAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The SIMKL marks could not be shown.");
        }

        async Task ShowAsync(SimklMarks marks)
        {
            if (_isDisposed || ReferenceEquals(marks, _simklMarks)) return;
            _simklMarks = marks;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task LoadAsync()
    {
        await LoadAsync(forceRefresh: false);
    }

    private async Task RefreshAsync()
    {
        await LoadAsync(forceRefresh: true);
    }

    private async Task QuickRefreshAsync()
    {
        await LoadAsync(forceRefresh: false);
    }

    private async Task LoadAsync(bool forceRefresh = false, PageLoadDiagnostic? diagnostic = null)
    {
        if (_isDisposed) return;
        ResetDisplayedStateForScopeChange();
        // Cleared before any way out: a load that leads to Settings would otherwise be started again and again.
        _pendingScopeLoad = false;
        diagnostic ??= BeginPageLoadDiagnostic(forceRefresh);
        if (!await EnsureIntegrationSettingsLoadedAsync(diagnostic))
        {
            RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = "precondition_failed", Reason = "settings" });
            return;
        }

        if (diagnostic is not null && !IsCurrentPageDiagnostic(diagnostic))
        {
            RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = "canceled", Reason = "superseded" });
            return;
        }
        if (RedirectToSettingsIfTmdbMissing())
        {
            RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = "precondition_failed", Reason = "missing_configuration" });
            return;
        }

        // Not awaited: the calendar never waits for SIMKL, Sonarr or Radarr.
        _ = UpdateSimklMarksAsync();
        _ = UpdateArrLibraryAsync(ArrIntegrationTarget.Radarr, forceRefresh);
        _ = UpdateArrLibraryAsync(ArrIntegrationTarget.Sonarr, forceRefresh);

        var foregroundLoad = CalendarLoadCoordinator.BeginForegroundLoad();
        var previousCancellation = _loadCancellation;
        var budgetSeconds = Math.Max(1, CalendarLoadOptions.Value.ForegroundLoadBudgetSeconds);
        var backgroundCompletionBudgetSeconds = Math.Clamp(CalendarLoadOptions.Value.BackgroundCompletionBudgetSeconds, 1, 300);
        var staleCacheBudgetSeconds = Math.Clamp(
            CalendarLoadOptions.Value.StaleCacheForegroundBudgetSeconds,
            1,
            budgetSeconds);
        using var budgetCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds));
        using var staleCacheBudgetCancellation = new CancellationTokenSource();
        // Keep the original stream/watch alive after the foreground presentation budget.
        // Reopening the service stream could enqueue another provider refresh.
        var loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellation.Token);
        var foregroundDeadline = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budgetRegistration = budgetCancellation.Token.Register(() => foregroundDeadline.TrySetResult("foreground_budget"));
        using var staleBudgetRegistration = staleCacheBudgetCancellation.Token.Register(() => foregroundDeadline.TrySetResult("stale_cache_budget"));
        var isForeground = true;
        var staleDeadlineStarted = false;
        _loadCancellation = loadCancellation;
        var shouldPrefetchAdjacentWeeks = false;
        var prefetchWeekStart = default(DateOnly);
        CalendarFilters? prefetchFilters = null;
        var hasAuthoritativeResult = false;
        var hasFinalResult = false;
        var hasCalendarReadyResult = false;
        var firstResult = true;
        var firstNonemptyResult = true;
        var firstCachedFreshnessStarted = false;
        var loadOutcome = "ended_without_final";
        string? loadReason = null;
        try
        {
            previousCancellation?.Cancel();
        }
        finally
        {
            previousCancellation?.Dispose();
        }

        var token = loadCancellation.Token;

        _isLoading = true;
        _isEnriching = false;
        _sourcesMissing = false;
        _isStillLoading = false;
        _hasCalendarReadySnapshot = false;
        _isRefreshingStaleCache = false;
        _error = null;
        _unavailableSources = [];
        _visitChangeSummary = null;
        _loadProgress.Clear();
        InvalidateLoadProgressCache();
        _sourceProgressFilter = null;
        RecalculateVisibleItems(
            preserveCurrentOrder: _visibleItems.Count > 0,
            retainMissingItems: true);
        _imageCacheVersion = null;

        var observation = new CalendarObservationScope();
        var completion = ObserveLoadCompletionAsync(ConsumeLoadAsync());
        if (await Task.WhenAny(completion, foregroundDeadline.Task) == completion)
        {
            await completion;
            return;
        }

        await InvokeAsync(() =>
        {
            if (_isDisposed || !ReferenceEquals(_loadCancellation, loadCancellation))
            {
                return;
            }

            isForeground = false;
            foregroundLoad.Dispose();
            RecordPageDiagnostic(diagnostic, "foreground_handoff", new()
            {
                Outcome = hasFinalResult ? "final_metadata_pending" : "background_watch",
                Reason = foregroundDeadline.Task.Result,
                Limit = hasFinalResult ? null : backgroundCompletionBudgetSeconds
            });
            // Final data can arrive before slow usage/freshness writes finish. Only a live
            // provider stream needs a bounded watch and a background-running status.
            if (!hasFinalResult)
            {
                loadCancellation.CancelAfter(TimeSpan.FromSeconds(backgroundCompletionBudgetSeconds));
                // Readiness releases foreground demand without marking unfinished optional
                // providers complete or adding a timeout warning.
                if (!hasCalendarReadyResult)
                {
                    FinalizeOpenProgressEntries();
                    _isStillLoading = true;
                    if (foregroundDeadline.Task.Result == "stale_cache_budget")
                    {
                        AddBackgroundRefreshProgressEntry(staleCacheBudgetSeconds);
                    }
                    else
                    {
                        AddLoadBudgetProgressEntry(budgetSeconds);
                        _sourcesMissing = true;
                    }
                }
            }
            _isLoading = false;
            _isRefreshingStaleCache = false;
            _hasLoadedAtLeastOnce = true;
            RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: !hasCalendarReadyResult);
            CalendarLoadCoordinator.UpdatePageState(_filters.WeekStart, _pageMode.ToString(), loading: false, _visibleItems.Count);
            RequestPageRender(diagnostic, "foreground_handoff");
        });
        try { await observation.ReleaseForegroundAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }


        async Task ConsumeLoadAsync()
        {
            using var observationContext = observation.Enter();
            // Declared outside the try so the cleanup can flush a batch the throttle was still holding.
            var trailingRenderScheduled = false;
            PremiereLoadProgress? latestUpdate = null;
            PremiereLoadProgress? lastRenderedUpdate = null;
            try
            {
                var start = _filters.WeekStart;
                var end = start.AddDays(6);
                var pageMode = _pageMode;
                CalendarLoadCoordinator.UpdatePageState(start, pageMode.ToString(), loading: true, _visibleItems.Count);
                var loadFilters = CalendarFilterState.Clone(_filters);
                loadFilters.PriorityDate = PriorityDateForCurrentWeek(start, end);
                var lastUiUpdateUtc = DateTimeOffset.MinValue;
                var renderedFirstUpdate = false;
                var renderedReadyUpdate = false;
                IAsyncEnumerable<PremiereLoadProgress> stream;
                using (diagnostic?.Telemetry.UseDiagnosticContext(diagnostic.Context))
                {
                    // The service captures this context synchronously. Never retain an AsyncLocal
                    // scope while yielding to the renderer or another page load.
                    stream = forceRefresh
                        ? PremiereService.StreamSourceRefreshAsync(start, end, loadFilters, token)
                        : PremiereService.StreamPremieresAsync(start, end, false, loadFilters, token);
                }
                var readyPrefetchRequested = false;

                // Recalculates the visible cards from the newest items and renders. Used by every
                // update that passes the throttle and by the single trailing flush.
                void RenderUpdate(PremiereLoadProgress renderedUpdate, string renderReason)
                {
                    lastRenderedUpdate = renderedUpdate;
                    ApplyVisibleRecalculation(renderedUpdate);
                    CalendarLoadCoordinator.UpdatePageState(start, pageMode.ToString(), loading: isForeground && !hasCalendarReadyResult && !renderedUpdate.IsFinal, _visibleItems.Count);
                    RequestPageRender(diagnostic, renderReason);
                }

                // A throttled update would otherwise stay invisible until the next one arrives.
                // Schedule exactly one delayed render of the newest update.
                void ScheduleTrailingRender(TimeSpan delay)
                {
                    if (trailingRenderScheduled)
                    {
                        return;
                    }

                    trailingRenderScheduled = true;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(delay, token);
                            await InvokeAsync(() =>
                            {
                                trailingRenderScheduled = false;
                                var pendingUpdate = latestUpdate;
                                if (_isDisposed
                                    || token.IsCancellationRequested
                                    || !ReferenceEquals(_loadCancellation, loadCancellation)
                                    || pendingUpdate is null
                                    || ReferenceEquals(pendingUpdate, lastRenderedUpdate))
                                {
                                    return;
                                }

                                lastUiUpdateUtc = DateTimeOffset.UtcNow;
                                RenderUpdate(pendingUpdate, "progress");
                            });
                        }
                        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or JSDisconnectedException)
                        {
                        }
                    });
                }

                await foreach (var update in stream.WithCancellation(token))
                {
                    var refreshFirstCachedFreshness = false;
                    var requestReadyPrefetch = false;
                    IReadOnlyList<string>? posterWarmupUrls = null;
                    await InvokeAsync(() =>
                    {
                        if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(_loadCancellation, loadCancellation))
                        {
                            return;
                        }

                        _items = update.Items;
                        latestUpdate = update;
                        if (update.IsCalendarReady || update.IsFinal)
                        {
                            _sourcesMissing = false;
                            _isStillLoading = false;
                        }
                        if (update.IsCalendarReady)
                        {
                            hasCalendarReadyResult = true;
                            _hasCalendarReadySnapshot = true;
                            _isLoading = false;
                            _isRefreshingStaleCache = false;
                            _isEnriching = update.IsEnriching && !update.IsFinal;
                            _hasLoadedAtLeastOnce = true;
                            foregroundDeadline.TrySetResult("calendar_ready");
                        }
                        if (diagnostic is not null) diagnostic.ItemCount = update.Items.Count;
                        if (firstResult)
                        {
                            firstResult = false;
                            RecordPageDiagnostic(diagnostic, "first_result", new()
                            {
                                FromCache = update.FromCache, IsFinal = update.IsFinal,
                                Cache = update.IsStaleCache ? "stale" : update.FromCache ? "cached" : "miss"
                            });
                        }
                        if (firstNonemptyResult && update.Items.Count > 0)
                        {
                            firstNonemptyResult = false;
                            RecordPageDiagnostic(diagnostic, "first_nonempty_result", new()
                            {
                                FromCache = update.FromCache, IsFinal = update.IsFinal,
                                Cache = update.IsStaleCache ? "stale" : update.FromCache ? "cached" : "miss"
                            });
                        }
                        if (update.FromCache && !firstCachedFreshnessStarted)
                        {
                            firstCachedFreshnessStarted = true;
                            refreshFirstCachedFreshness = true;
                        }
                        if (update.IsStaleCache)
                        {
                            _isRefreshingStaleCache = isForeground && !update.IsFinal;
                            if (!update.IsFinal && isForeground && !staleDeadlineStarted)
                            {
                                staleDeadlineStarted = true;
                                staleCacheBudgetCancellation.CancelAfter(TimeSpan.FromSeconds(staleCacheBudgetSeconds));
                            }
                        }
                        if (update.IsFinal)
                        {
                            hasFinalResult = true;
                            loadCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                            _isEnriching = false;
                            _unavailableSources = update.UnavailableSources;
                            hasAuthoritativeResult = !update.HasSourceErrors && !update.IsStaleCache;
                            loadOutcome = update.IsDegradedResult ? "degraded" : update.RetryAfterUtc > DateTimeOffset.UtcNow ? "cooldown"
                                : update.HasSourceErrors ? "partial" : update.IsStaleCache ? "stale" : "complete";
                            RecordPageDiagnostic(diagnostic, "result_completed", new()
                            {
                                Outcome = loadOutcome, FromCache = update.FromCache, IsFinal = true
                            });
                            _isRefreshingStaleCache = false;
                            _loadProgress.RemoveAll(entry => entry.SourceName is "Background refresh" or "Load budget");
                            FinalizeOpenProgressEntries();
                        }

                        var progressEntry = new LoadProgressEntry(
                            update.SourceName,
                            update.SourceItemCount,
                            update.TotalItemCount,
                            update.IsFinal,
                            update.FromCache,
                            update.SourceItems,
                            update.Items,
                            update.CompletedWork,
                            update.TotalWork,
                            update.ProgressText,
                            update.ElapsedMilliseconds,
                            update.Phase,
                            update.UnmappedCount);
                        var existingProgressIndex = _loadProgress.FindIndex(entry =>
                            string.Equals(entry.SourceName, progressEntry.SourceName, StringComparison.Ordinal));
                        if (existingProgressIndex >= 0)
                        {
                            _loadProgress[existingProgressIndex] = progressEntry;
                        }
                        else
                        {
                            _loadProgress.Add(progressEntry);
                        }

                        InvalidateLoadProgressCache();

                        var now = DateTimeOffset.UtcNow;
                        var minimumUiUpdateInterval = update.Items.Count >= 200
                            ? TimeSpan.FromMilliseconds(750)
                            : TimeSpan.FromMilliseconds(250);
                        // Only the first transition to ready and the final result bypass the throttle.
                        var firstReady = update.IsCalendarReady && !renderedReadyUpdate;
                        if (!renderedFirstUpdate
                            || firstReady
                            || update.IsFinal
                            || now - lastUiUpdateUtc >= minimumUiUpdateInterval)
                        {
                            var renderReason = update.IsFinal ? "final_result" : renderedFirstUpdate ? "progress" : "first_result";
                            renderedFirstUpdate = true;
                            renderedReadyUpdate |= update.IsCalendarReady;
                            lastUiUpdateUtc = now;
                            RenderUpdate(update, renderReason);
                        }
                        else
                        {
                            ScheduleTrailingRender(minimumUiUpdateInterval - (now - lastUiUpdateUtc));
                        }

                        // Adjacent weeks can start as soon as this week is usable; the stream may keep
                        // enriching details for a long time afterwards.
                        if (update.IsCalendarReady
                            && !update.IsStaleCache
                            && !update.HasSourceErrors
                            && !readyPrefetchRequested)
                        {
                            readyPrefetchRequested = true;
                            requestReadyPrefetch = true;
                        }

                        if (requestReadyPrefetch || update.IsFinal)
                        {
                            posterWarmupUrls = BuildPosterWarmupUrls(start);
                        }
                    });
                    if (refreshFirstCachedFreshness)
                    {
                        _ = RefreshFirstCachedFreshnessAsync(token, loadCancellation, diagnostic);
                    }

                    if ((requestReadyPrefetch || posterWarmupUrls is { Count: > 0 })
                        && !token.IsCancellationRequested
                        && ReferenceEquals(_loadCancellation, loadCancellation))
                    {
                        if (posterWarmupUrls is { Count: > 0 })
                        {
                            PageServices.GetService<IPosterWarmupQueue>()?.Enqueue(posterWarmupUrls);
                        }

                        if (requestReadyPrefetch)
                        {
                            AdjacentWeekPrefetcher.PrefetchAdjacentWeeks(start, CalendarFilterState.Clone(loadFilters));
                        }
                    }
                }

                if (!token.IsCancellationRequested && ReferenceEquals(_loadCancellation, loadCancellation))
                {
                    _hasLoadedAtLeastOnce = true;
                    await RecordFilterUsageAsync(pageMode, loadFilters, _items.Count, token);
                    if (!token.IsCancellationRequested && ReferenceEquals(_loadCancellation, loadCancellation))
                    {
                        shouldPrefetchAdjacentWeeks = hasAuthoritativeResult && !readyPrefetchRequested;
                        prefetchWeekStart = start;
                        prefetchFilters = CalendarFilterState.Clone(loadFilters);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                loadOutcome = "canceled";
                loadReason = _isDisposed ? "disposed" : "superseded";
                if (!_isDisposed && !isForeground && !hasFinalResult
                    && ReferenceEquals(_loadCancellation, loadCancellation))
                {
                    loadOutcome = "deadline";
                    loadReason = "background_budget";
                    RecordPageDiagnostic(diagnostic, "deadline", new() { Outcome = loadOutcome, Reason = loadReason });
                    await InvokeAsync(() =>
                    {
                        if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation))
                        {
                            StopBackgroundObservationProgress(backgroundCompletionBudgetSeconds);
                            _sourcesMissing = !hasCalendarReadyResult;
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                loadOutcome = "failed";
                loadReason = "service_exception";
                if (_isDisposed || !ReferenceEquals(_loadCancellation, loadCancellation))
                {
                    return;
                }

                _loadProgress.RemoveAll(entry => entry.SourceName is "Background refresh" or "Load budget");
                InvalidateLoadProgressCache();
                if (_visibleItems.Count > 0)
                {
                    ShowToast(ToastKind.Error, "Calendar refresh failed", ex.Message);
                }
                else
                {
                    _error = ex.Message;
                }
            }
            finally
            {
                foregroundLoad.Dispose();

                try
                {
                    if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation))
                    {
                        await RefreshCacheFreshnessAsync(token, loadCancellation, diagnostic, "load_cleanup");
                        if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation))
                        {
                            if (hasAuthoritativeResult)
                            {
                                await RefreshVisitChangeSummaryAsync(token);
                            }
                            else
                            {
                                _visitChangeSummary = null;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                finally
                {
                    try
                    {
                        // Runs on every path, including a deadline that cancelled the refresh above.
                        await ResolveCacheFreshnessCheckingAsync(loadCancellation, diagnostic);
                        if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation))
                        {
                            _isLoading = false;
                            _isEnriching = false;
                            _isStillLoading = false;
                            _isRefreshingStaleCache = false;
                            CalendarLoadCoordinator.UpdatePageState(_filters.WeekStart, _pageMode.ToString(), loading: false, _visibleItems.Count);
                            _loadCancellation = null;
                            await InvokeAsync(() =>
                            {
                                if (!_isDisposed)
                                {
                                    // The stream ended (or hit its deadline) while a throttled batch was still
                                    // waiting for its trailing render: show it now.
                                    // Without a final update (deadline, hand-off) the chosen sort has not been applied yet.
                                    if (latestUpdate is not null
                                        && (!ReferenceEquals(latestUpdate, lastRenderedUpdate)
                                            || (!hasFinalResult && !IsDefaultSort())))
                                    {
                                        lastRenderedUpdate = latestUpdate;
                                        ApplyVisibleRecalculation(latestUpdate, endOfLoad: true);
                                        CalendarLoadCoordinator.UpdatePageState(_filters.WeekStart, _pageMode.ToString(), loading: false, _visibleItems.Count);
                                    }
                                    RequestPageRender(diagnostic, "load_cleanup");
                                }
                            });
                        }
                    }
                    finally
                    {
                        if (token.IsCancellationRequested && loadOutcome is not "deadline" and not "failed")
                        {
                            loadOutcome = "canceled";
                            loadReason = _isDisposed ? "disposed" : "superseded";
                        }
                        RecordPageDiagnostic(diagnostic, "finished", new() { Outcome = loadOutcome, Reason = loadReason });
                        loadCancellation.Dispose();
                    }
                }
            }

            if (!token.IsCancellationRequested && shouldPrefetchAdjacentWeeks && prefetchFilters is not null)
            {
                AdjacentWeekPrefetcher.PrefetchAdjacentWeeks(prefetchWeekStart, prefetchFilters);
            }
        }
    }

    private async Task ObserveLoadCompletionAsync(Task completion)
    {
        // A background continuation has no awaiting UI event handler. Always observe its result.
        try
        {
            await completion;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "Calendar completion stopped after circuit shutdown.");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Calendar completion failed.");
        }
    }

    private async Task RefreshFirstCachedFreshnessAsync(
        CancellationToken cancellationToken, CancellationTokenSource loadCancellation, PageLoadDiagnostic? diagnostic)
    {
        try
        {
            if (await RefreshCacheFreshnessAsync(cancellationToken, loadCancellation, diagnostic, "first_cached_result"))
            {
                await InvokeAsync(() =>
                {
                    if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation)
                        && !cancellationToken.IsCancellationRequested)
                    {
                        RequestPageRender(diagnostic, "cache_metadata");
                    }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "Initial cache freshness stopped after circuit shutdown.");
        }
    }

    private async Task<bool> RefreshCacheFreshnessAsync(
        CancellationToken cancellationToken, CancellationTokenSource loadCancellation,
        PageLoadDiagnostic? diagnostic, string reason)
    {
        if (_isDisposed || cancellationToken.IsCancellationRequested
            || !ReferenceEquals(_loadCancellation, loadCancellation)
            || (diagnostic is not null && !IsCurrentPageDiagnostic(diagnostic))) return false;
        var started = Stopwatch.GetTimestamp();
        var revision = Interlocked.Increment(ref _cacheFreshnessRevision);
        var outcome = "failed";
        RecordPageDiagnostic(diagnostic, "cache_metadata_started", new() { Reason = reason });
        try
        {
            var start = _filters.WeekStart;
            var end = start.AddDays(6);
            var requests = CacheFreshnessModes().Select(entry =>
                (entry.Label, CacheKey: PremiereDiscoveryCriteria.FromFilters(FiltersForCacheFreshness(entry.Mode)).CacheKey())).ToArray();
            var entries = new List<CacheFreshnessEntry>();
            foreach (var request in requests)
            {
                var metadata = await CalendarCacheMaintenance.GetWeekMetadataAsync(
                    start, end, request.CacheKey, cancellationToken);
                entries.Add(new CacheFreshnessEntry(request.Label, metadata));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposed || !ReferenceEquals(_loadCancellation, loadCancellation)
                || revision != Volatile.Read(ref _cacheFreshnessRevision)
                || (diagnostic is not null && !IsCurrentPageDiagnostic(diagnostic)))
            {
                outcome = "superseded";
                return false;
            }
            _cacheFreshness = entries;
            _cacheFreshnessChecking = false;
            outcome = "applied";
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "canceled";
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_isDisposed && ReferenceEquals(_loadCancellation, loadCancellation)
                && revision == Volatile.Read(ref _cacheFreshnessRevision))
            {
                _cacheFreshness = [];
                _cacheFreshnessChecking = false;
            }
            return false;
        }
        finally
        {
            RecordPageDiagnostic(diagnostic, "cache_metadata_completed", new()
            {
                Reason = reason, Outcome = outcome, DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
        }
    }

    // The load token may already be cancelled (background-budget deadline), which makes the normal refresh
    // a no-op. Never leave the previous scope's entries marked "checking": refresh with the page token, or clear.
    private async Task ResolveCacheFreshnessCheckingAsync(CancellationTokenSource loadCancellation, PageLoadDiagnostic? diagnostic)
    {
        if (!_cacheFreshnessChecking || _isDisposed || !ReferenceEquals(_loadCancellation, loadCancellation))
        {
            return;
        }

        try
        {
            await RefreshCacheFreshnessAsync(_disposeCancellation.Token, loadCancellation, diagnostic, "load_cleanup_resolve");
        }
        catch (OperationCanceledException)
        {
        }

        if (_cacheFreshnessChecking && ReferenceEquals(_loadCancellation, loadCancellation))
        {
            _cacheFreshness = [];
            _cacheFreshnessChecking = false;
        }
    }

    private async Task RefreshVisitChangeSummaryAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cacheKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
            var summary = await CalendarVisitChangeService.RecordVisitAsync(
                new CalendarVisitScope(_pageMode, _filters.WeekStart, cacheKey),
                _items.Select(item => item.CanonicalId).ToArray(),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _visitChangeSummary = summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _visitChangeSummary = null;
        }
    }

    private bool ShouldShowVisitChangeSummary()
    {
        return _visitChangeSummary is { HasPreviousVisit: true }
            && (_visitChangeSummary.NewCount > 0 || _visitChangeSummary.RemovedCount > 0);
    }

    private IReadOnlyList<CacheFreshnessEntry> VisibleCacheFreshnessEntries()
    {
        if (_cacheFreshness.Count == 0)
        {
            return [];
        }

        // Entries are kept across a scope change (marked as checking); never show a label the page does not cover.
        var labels = CacheFreshnessModes().Select(mode => mode.Label).ToHashSet(StringComparer.Ordinal);
        var entries = _cacheFreshness.Where(entry => labels.Contains(entry.Label)).ToArray();
        if (ShouldShowCompletedCacheFreshness())
        {
            return entries;
        }

        return entries
            .Where(IsActionableCacheFreshnessEntry)
            .ToArray();
    }

    private bool ShouldShowCompletedCacheFreshness()
    {
        return _pageMode != CalendarPageMode.All
            || _isLoading
            || _isQueryProgressExpanded
            || !string.IsNullOrWhiteSpace(_sourceProgressFilter);
    }

    private static bool IsActionableCacheFreshnessEntry(CacheFreshnessEntry entry)
    {
        return entry.Metadata is null
            || entry.Metadata.Completeness == CalendarCacheCompleteness.Partial;
    }

    private string VisitChangeText()
    {
        if (_visitChangeSummary is not { } summary)
        {
            return "";
        }

        var parts = new List<string>();
        if (summary.NewCount > 0)
        {
            parts.Add(summary.NewCount == 1 ? "1 new" : $"{summary.NewCount.ToString("N0", CultureInfo.InvariantCulture)} new");
        }

        if (summary.RemovedCount > 0)
        {
            parts.Add(summary.RemovedCount == 1 ? "1 removed" : $"{summary.RemovedCount.ToString("N0", CultureInfo.InvariantCulture)} removed");
        }

        return string.Join(" · ", parts);
    }

    private IReadOnlyList<(CalendarPageMode Mode, string Label)> CacheFreshnessModes()
    {
        return _pageMode switch
        {
            CalendarPageMode.Series => [(CalendarPageMode.Series, "Series")],
            CalendarPageMode.Movies => [(CalendarPageMode.Movies, "Movies")],
            _ => AllCacheFreshnessModes()
        };
    }

    private IReadOnlyList<(CalendarPageMode Mode, string Label)> AllCacheFreshnessModes()
    {
        if (_filters.ShowSeries && !_filters.ShowMovies)
        {
            return [(CalendarPageMode.Series, "Series")];
        }

        if (!_filters.ShowSeries && _filters.ShowMovies)
        {
            return [(CalendarPageMode.Movies, "Movies")];
        }

        return [(CalendarPageMode.Series, "Series"), (CalendarPageMode.Movies, "Movies")];
    }

    private CalendarFilters FiltersForCacheFreshness(CalendarPageMode mode)
    {
        var filters = CalendarFilterState.Clone(_filters);
        CalendarFilterState.ApplyPageMode(filters, mode);
        CalendarFilterState.NormalizeForCalendar(filters);
        return filters;
    }

    private string CacheFreshnessClass(CacheFreshnessEntry entry)
    {
        if (_cacheFreshnessChecking)
        {
            // Neutral while the entries still describe another scope.
            return "cache-freshness-pill checking";
        }

        var baseClass = entry.Metadata is null
            ? "cache-freshness-pill missing"
            : entry.Metadata.Completeness == CalendarCacheCompleteness.Partial
                ? "cache-freshness-pill partial"
                : "cache-freshness-pill complete";
        return baseClass;
    }

    private string DataFreshnessCardClass(IReadOnlyList<CacheFreshnessEntry> entries)
    {
        return IsPassiveDataFreshness(entries)
            ? "data-freshness-card passive"
            : "data-freshness-card";
    }

    private bool IsPassiveDataFreshness(IReadOnlyList<CacheFreshnessEntry> entries)
    {
        return !ShouldShowVisitChangeSummary()
            && entries.Count > 0
            && entries.All(entry => entry.Metadata is { Completeness: CalendarCacheCompleteness.Complete });
    }

    private string CacheFreshnessText(CacheFreshnessEntry entry)
    {
        return _cacheFreshnessChecking ? "checking…" : CacheFreshnessBaseText(entry);
    }

    private static string CacheFreshnessBaseText(CacheFreshnessEntry entry)
    {
        if (entry.Metadata is not { } metadata)
        {
            return "not updated yet";
        }

        var local = metadata.CachedAtUtc.ToLocalTime();
        var notComplete = metadata.Completeness == CalendarCacheCompleteness.Partial ? " · not complete" : "";
        return $"updated {local:dd MMM HH:mm} · {metadata.ItemCount.ToString(CultureInfo.InvariantCulture)} titles{notComplete}";
    }

    private void AddLoadBudgetProgressEntry(int budgetSeconds)
    {
        var entry = new LoadProgressEntry(
            "Load budget",
            _items.Count,
            _items.Count,
            IsFinal: true,
            FromCache: false,
            SourceItems: _items,
            Items: _items,
            CompletedWork: null,
            TotalWork: null,
            ProgressText: $"Stopped after {budgetSeconds.ToString(CultureInfo.InvariantCulture)} s foreground budget",
            ElapsedMilliseconds: budgetSeconds * 1000L,
            Phase: "complete",
            UnmappedCount: _items.Count(item => item.VerificationState == PremiereVerificationState.Unverified));
        var existingIndex = _loadProgress.FindIndex(progress =>
            string.Equals(progress.SourceName, entry.SourceName, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            _loadProgress[existingIndex] = entry;
        }
        else
        {
            _loadProgress.Add(entry);
        }

        InvalidateLoadProgressCache();
    }

    private void AddBackgroundRefreshProgressEntry(int budgetSeconds)
    {
        var entry = new LoadProgressEntry(
            "Background refresh",
            _items.Count,
            _items.Count,
            IsFinal: true,
            FromCache: true,
            SourceItems: _items,
            Items: _items,
            CompletedWork: null,
            TotalWork: null,
            ProgressText: $"Cached results shown after {budgetSeconds.ToString(CultureInfo.InvariantCulture)} s; provider refresh continues in background",
            ElapsedMilliseconds: budgetSeconds * 1000L,
            Phase: "complete",
            UnmappedCount: _items.Count(item => item.VerificationState == PremiereVerificationState.Unverified));
        var existingIndex = _loadProgress.FindIndex(progress =>
            string.Equals(progress.SourceName, entry.SourceName, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            _loadProgress[existingIndex] = entry;
        }
        else
        {
            _loadProgress.Add(entry);
        }

        InvalidateLoadProgressCache();
    }

    private void StopBackgroundObservationProgress(int budgetSeconds)
    {
        _loadProgress.RemoveAll(entry => entry.SourceName is "Background refresh" or "Load budget");
        var stoppedText = $"Stopped checking after {budgetSeconds.ToString(CultureInfo.InvariantCulture)} s; showing what has loaded";
        var stoppedSource = false;
        for (var index = 0; index < _loadProgress.Count; index++)
        {
            var entry = _loadProgress[index];
            if (entry.FromCache)
            {
                continue;
            }

            // The watch ended, so incomplete provider work must not look active or complete.
            _loadProgress[index] = entry with
            {
                IsFinal = false,
                CompletedWork = null,
                TotalWork = null,
                ProgressText = stoppedText,
                Phase = "stopped"
            };
            stoppedSource = true;
        }

        if (!stoppedSource)
        {
            _loadProgress.Add(new LoadProgressEntry(
                "Background observation", _items.Count, _items.Count, IsFinal: false, FromCache: false,
                SourceItems: _items, Items: _items, CompletedWork: null, TotalWork: null,
                ProgressText: stoppedText, ElapsedMilliseconds: budgetSeconds * 1000L,
                Phase: "stopped", UnmappedCount: null));
        }
        InvalidateLoadProgressCache();
    }

    private async Task RecordFilterUsageAsync(
        CalendarPageMode pageMode,
        CalendarFilters filters,
        int itemCount,
        CancellationToken cancellationToken)
    {
        try
        {
            await CalendarFilterUsageStore.RecordUseAsync(
                pageMode,
                filters,
                itemCount,
                DateTimeOffset.UtcNow,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Calendar filter usage tracking failed.");
        }
    }

    private void MarkScopeChangePending()
    {
        if (ResetDisplayedStateForScopeChange())
        {
            _pendingScopeLoad = true;
        }
    }

    private bool ResetDisplayedStateForScopeChange()
    {
        var scopeKey = $"{_pageMode}|{_filters.WeekStart:yyyyMMdd}|{PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey()}";
        if (string.Equals(_displayScopeKey, scopeKey, StringComparison.Ordinal))
        {
            return false;
        }

        _displayScopeKey = scopeKey;
        var previousCancellation = _loadCancellation;
        _loadCancellation = null;
        if (previousCancellation is not null)
        {
            previousCancellation.Cancel();
            previousCancellation.Dispose();
        }

        Interlocked.Increment(ref _cacheFreshnessRevision);
        _items = [];
        _visibleItems = [];
        // Keep the previous freshness entries (marked as checking) so the status row does not collapse.
        _cacheFreshnessChecking = _cacheFreshness.Count > 0;
        _visitChangeSummary = null;
        _loadProgress.Clear();
        InvalidateLoadProgressCache();
        _sourceProgressFilter = null;
        _isLoading = true;
        _isEnriching = false;
        _sourcesMissing = false;
        _isStillLoading = false;
        _hasCalendarReadySnapshot = false;
        _isRefreshingStaleCache = false;
        _preserveStreamedItemOrder = false;
        _error = null;
        CalendarLoadCoordinator.UpdatePageState(_filters.WeekStart, _pageMode.ToString(), loading: true, 0);
        return true;
    }

    private void RecalculateVisibleItems(
        bool preserveCurrentOrder = false,
        bool retainMissingItems = false)
    {
        var items = SourceProgressFilteredItems();
        if (_hiddenKeys.Count > 0) items = items.Where(item => !IsHidden(item)).ToArray();
        var nextItems = PremiereFilter.Apply(items, _filters);
        _preserveStreamedItemOrder = preserveCurrentOrder;
        if (!preserveCurrentOrder || _visibleItems.Count == 0)
        {
            _visibleItems = nextItems;
            return;
        }

        var nextById = nextItems.ToDictionary(item => item.CanonicalId, StringComparer.Ordinal);
        // An unverified external row that becomes verified gets a new CanonicalId but keeps its
        // ExternalCandidateKey; match on that alias so the card is never shown twice. Same verification
        // state: replaced in its slot. Changed state: moved to the end of its new section.
        var nextByAlias = new Dictionary<string, PremiereItem>(StringComparer.Ordinal);
        foreach (var nextItem in nextItems)
        {
            if (!string.IsNullOrWhiteSpace(nextItem.ExternalCandidateKey))
            {
                nextByAlias.TryAdd(nextItem.ExternalCandidateKey, nextItem);
            }
        }

        var reconciled = new List<PremiereItem>(nextItems.Count);
        var retainedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var visibleItem in _visibleItems)
        {
            nextById.TryGetValue(visibleItem.CanonicalId, out var updatedItem);
            if (updatedItem is null
                && !string.IsNullOrWhiteSpace(visibleItem.ExternalCandidateKey)
                && nextByAlias.TryGetValue(visibleItem.ExternalCandidateKey, out var aliasedItem)
                && !retainedIds.Contains(aliasedItem.CanonicalId)
                && !_visibleItems.Any(other => string.Equals(other.CanonicalId, aliasedItem.CanonicalId, StringComparison.Ordinal)))
            {
                if (aliasedItem.VerificationState != visibleItem.VerificationState)
                {
                    // The day renders verified and unverified cards in separate grids. Replacing in place would
                    // insert the card mid-way through its new grid and push later cards down: drop the old row
                    // and let the new item be appended at the end of its section instead.
                    retainedIds.Add(visibleItem.CanonicalId);
                    continue;
                }

                updatedItem = aliasedItem;
            }

            if (updatedItem is not null)
            {
                if (retainedIds.Add(updatedItem.CanonicalId))
                {
                    reconciled.Add(updatedItem);
                }
            }
            else if (retainMissingItems && !IsHidden(visibleItem))
            {
                // Provider progress is not guaranteed to be a cumulative snapshot. Once a card has
                // been shown during this load, retain it so a temporary omission cannot blank or
                // reshuffle the day. A later explicit filter/sort/navigation performs a clean pass.
                reconciled.Add(visibleItem);
            }
            retainedIds.Add(visibleItem.CanonicalId);
        }

        foreach (var nextItem in nextItems)
        {
            if (retainedIds.Add(nextItem.CanonicalId))
            {
                reconciled.Add(nextItem);
            }
        }

        _visibleItems = reconciled;
    }

    // A calendar load can stream many differently ordered provider batches.
    // Keep existing cards in place, update matching cards, and append discoveries so
    // the page fills progressively without rebuilding or reshuffling the whole grid.
    // A final that failed item-cache validation is the service's last word: it already excluded cards.
    private void ApplyVisibleRecalculation(PremiereLoadProgress update, bool endOfLoad = false)
    {
        var dirtyFinal = update.IsFinal && update.FailedSourceNames.Contains(PremiereLoadProgress.ItemCacheValidationSourceName, StringComparer.OrdinalIgnoreCase);
        RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: !update.IsCalendarReady && !dirtyFinal);
        if ((update.IsFinal || endOfLoad) && !IsDefaultSort())
        {
            // Streamed cards keep arrival order; the chosen sort is applied once, when the load ends.
            RecalculateVisibleItems();
        }
    }

    private bool IsDefaultSort()
    {
        return _filters.SortMode == PremiereSortMode.PremiereDate
            && _filters.SortDirection == SortDirection.Ascending;
    }

    private bool HasVisibleItemsForCurrentWeek(IReadOnlyList<PremiereItem> items)
    {
        var start = _filters.WeekStart;
        var end = start.AddDays(6);
        return items.Any(item => item.PremiereDate >= start && item.PremiereDate <= end);
    }

    private IReadOnlyList<string> BuildPosterWarmupUrls(DateOnly weekStart)
    {
        const int MaxPosters = 400;
        var weekEnd = weekStart.AddDays(6);
        var priorityDay = PriorityDateForCurrentWeek(weekStart, weekEnd);
        IEnumerable<PremiereItem> ordered = _preserveStreamedItemOrder
            ? _visibleItems
            : PremiereFilter.SortItems(_visibleItems, _filters.SortMode, _filters.SortDirection, _filters.ScoreSource);

        return ordered
            .Where(item => item.PremiereDate >= weekStart
                && item.PremiereDate <= weekEnd
                && !string.IsNullOrWhiteSpace(item.PosterUrl))
            .OrderBy(item => item.PremiereDate == priorityDay ? 0 : 1)
            .ThenBy(item => item.PremiereDate)
            .ThenBy(item => item.VerificationState == PremiereVerificationState.Unverified ? 1 : 0)
            .Select(item => item.PosterUrl!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxPosters)
            .ToArray();
    }

    private IReadOnlyList<PremiereItem> SourceProgressFilteredItems()
    {
        if (string.IsNullOrWhiteSpace(_sourceProgressFilter))
        {
            return _items;
        }

        var groupedEntry = GroupedLoadProgressEntries()
            .LastOrDefault(progress => string.Equals(progress.SourceName, _sourceProgressFilter, StringComparison.OrdinalIgnoreCase));
        if (groupedEntry is not null)
        {
            return CurrentSourceItems(groupedEntry.SourceItems);
        }

        var entry = _loadProgress
            .LastOrDefault(progress => string.Equals(progress.SourceName, _sourceProgressFilter, StringComparison.OrdinalIgnoreCase));

        return entry is null ? _items : CurrentSourceItems(entry.SourceItems);

        IReadOnlyList<PremiereItem> CurrentSourceItems(IReadOnlyList<PremiereItem> sourceItems)
        {
            if (!_hasCalendarReadySnapshot)
            {
                return sourceItems;
            }

            // Keep source membership while applying the latest authoritative details and
            // removals, so a selected source cannot revive an outdated filtered card.
            var sourceIds = sourceItems.Select(item => item.CanonicalId).ToHashSet(StringComparer.Ordinal);
            return _items.Where(item => sourceIds.Contains(item.CanonicalId)).ToArray();
        }
    }

    private IReadOnlyList<LoadProgressEntry> GroupedLoadProgressEntries()
    {
        if (_loadProgress.Count == 0)
        {
            return [];
        }

        if (_groupedLoadProgressCacheVersion == _loadProgressVersion
            && _groupedLoadProgressCacheLoadingState == _isLoading)
        {
            return _groupedLoadProgressCache;
        }

        var groupedEntries = new List<LoadProgressEntry>();
        foreach (var group in _loadProgress.GroupBy(entry => ProgressGroupName(entry.SourceName), StringComparer.Ordinal))
        {
            var entries = group.ToArray();
            if (entries.Length == 1 && string.Equals(entries[0].SourceName, group.Key, StringComparison.Ordinal))
            {
                groupedEntries.Add(entries[0]);
                continue;
            }

            var sourceItems = MergeVisibleItems(entries.SelectMany(entry => entry.SourceItems));
            var allItems = MergeVisibleItems(entries.SelectMany(entry => entry.Items));
            var completedWork = entries.Any(entry => entry.CompletedWork is not null)
                ? entries.Sum(entry => entry.CompletedWork ?? 0)
                : (int?)null;
            var totalWork = entries.Any(entry => entry.TotalWork is not null)
                ? entries.Sum(entry => entry.TotalWork ?? 0)
                : (int?)null;
            var latestDetail = entries.LastOrDefault(entry => !string.IsNullOrWhiteSpace(entry.ProgressText))?.ProgressText;
            var unmappedCount = entries.Sum(entry => entry.UnmappedCount ?? 0);
            var daySourceGroupStillLoading = IsDaySourceProgressGroup(group.Key) && _isLoading;
            if (daySourceGroupStillLoading)
            {
                latestDetail = StripTerminalProgressPrefix(latestDetail);
                if (completedWork is { } completed && totalWork is { } total && completed >= total)
                {
                    totalWork = completed + 1;
                }
            }

            var progressText = daySourceGroupStillLoading
                ? string.IsNullOrWhiteSpace(latestDetail)
                    ? FormatDayBatchCount(entries.Length)
                    : $"{FormatDayBatchCount(entries.Length)} · {latestDetail}"
                : entries.Length == 1
                    ? latestDetail
                    : string.IsNullOrWhiteSpace(latestDetail)
                        ? FormatDayBatchCount(entries.Length)
                        : $"{FormatDayBatchCount(entries.Length)} · {latestDetail}";
            if (daySourceGroupStillLoading && string.IsNullOrWhiteSpace(progressText))
            {
                progressText = FormatDayBatchCount(entries.Length);
            }

            var phase = !daySourceGroupStillLoading
                && entries.Any(entry => string.Equals(entry.Phase, "stopped", StringComparison.OrdinalIgnoreCase))
                && entries.All(IsCompletedProgressEntry)
                ? "stopped"
                : !daySourceGroupStillLoading
                && entries.All(entry => entry.IsFinal || string.Equals(entry.Phase, "complete", StringComparison.OrdinalIgnoreCase))
                ? "complete"
                : entries.All(entry => string.Equals(entry.Phase, "cache", StringComparison.OrdinalIgnoreCase))
                    ? "cache"
                    : "loading";

            groupedEntries.Add(new LoadProgressEntry(
                group.Key,
                sourceItems.Count,
                entries.Max(entry => entry.TotalItemCount),
                !daySourceGroupStillLoading && entries.All(entry => entry.IsFinal),
                entries.All(entry => entry.FromCache),
                sourceItems,
                allItems,
                completedWork,
                totalWork,
                progressText,
                entries.Max(entry => entry.ElapsedMilliseconds),
                phase,
                unmappedCount));
        }

        _groupedLoadProgressCache = groupedEntries;
        _groupedLoadProgressCacheVersion = _loadProgressVersion;
        _groupedLoadProgressCacheLoadingState = _isLoading;
        return _groupedLoadProgressCache;
    }

    private void InvalidateLoadProgressCache()
    {
        unchecked
        {
            _loadProgressVersion++;
        }
    }

    private static bool IsDaySourceProgressGroup(string sourceName)
    {
        return string.Equals(sourceName, "TMDb series", StringComparison.Ordinal)
            || string.Equals(sourceName, "TMDb movies", StringComparison.Ordinal);
    }

    private static string FormatDayBatchCount(int count)
    {
        return count == 1 ? "1 day batch" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} day batches";
    }

    private static string? StripTerminalProgressPrefix(string? progressText)
    {
        if (string.IsNullOrWhiteSpace(progressText))
        {
            return progressText;
        }

        const string donePrefix = "Done - ";
        if (progressText.StartsWith(donePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return progressText[donePrefix.Length..];
        }

        return string.Equals(progressText, "Done", StringComparison.OrdinalIgnoreCase)
            ? null
            : progressText;
    }

    private void FinalizeOpenProgressEntries()
    {
        for (var index = 0; index < _loadProgress.Count; index++)
        {
            var entry = _loadProgress[index];
            if (entry.IsFinal)
            {
                continue;
            }

            _loadProgress[index] = entry with
            {
                IsFinal = true,
                CompletedWork = entry.TotalWork is > 0 ? entry.TotalWork : entry.CompletedWork,
                ProgressText = string.Equals(entry.Phase, "complete", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entry.ProgressText)
                    ? entry.ProgressText
                    : SourceCompletionProgressText(entry),
                Phase = "complete"
            };
            InvalidateLoadProgressCache();
        }
    }

    private static string SourceCompletionProgressText(LoadProgressEntry entry)
    {
        return entry.SourceItemCount == 0 ? "Done - no matching cards" : "Done";
    }

    private static string ProgressGroupName(string sourceName)
    {
        if (sourceName.StartsWith("TMDb series ", StringComparison.Ordinal))
        {
            return "TMDb series";
        }

        if (sourceName.StartsWith("TMDb movies ", StringComparison.Ordinal))
        {
            return "TMDb movies";
        }

        return sourceName;
    }

    private static IReadOnlyList<PremiereItem> MergeVisibleItems(IEnumerable<PremiereItem> items)
    {
        return items
            .GroupBy(item => item.CanonicalId)
            .Select(group => group
                .OrderByDescending(item => item.VerificationState == PremiereVerificationState.Verified)
                .ThenByDescending(item => item.TrailerUrl is not null)
                .ThenByDescending(item => item.PosterUrl is not null)
                .ThenByDescending(item => item.SourceNames.Length)
                .ThenByDescending(item => item.Genres.Length)
                .First())
            .OrderBy(item => item.PremiereDate)
            .ThenBy(item => item.VerificationState == PremiereVerificationState.Unverified ? 1 : 0)
            .ThenBy(item => item.MediaType)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private string QueryProgressPanelClass()
    {
        var className = _isQueryProgressExpanded ? "query-progress" : "query-progress compact";
        return ShouldQuietCompactQueryProgressOnMobile()
            ? $"{className} mobile-quiet"
            : className;
    }

    private bool ShouldShowQueryProgress()
    {
        var entries = GroupedLoadProgressEntries();
        if (!HasQueryProgressEntries(entries))
        {
            return false;
        }

        if (_isQueryProgressExpanded || !string.IsNullOrWhiteSpace(_sourceProgressFilter))
        {
            return true;
        }

        if (_isLoading)
        {
            if (_hasLoadedAtLeastOnce)
            {
                return false;
            }

            return _items.Count > 0
            || entries.Any(entry => entry.SourceItemCount > 0 || entry.TotalItemCount > 0);
        }

        return entries.Any(IsAttentionProgressEntry);
    }

    private bool HasQueryProgressEntries()
    {
        return HasQueryProgressEntries(GroupedLoadProgressEntries());
    }

    private static bool HasQueryProgressEntries(IReadOnlyList<LoadProgressEntry> entries)
    {
        return entries.Any(entry =>
            !entry.IsFinal
            || !string.Equals(entry.SourceName, "Complete", StringComparison.Ordinal));
    }

    private static bool IsAttentionProgressEntry(LoadProgressEntry entry)
    {
        return string.Equals(entry.SourceName, "Load budget", StringComparison.Ordinal)
            || !IsCompletedProgressEntry(entry);
    }

    private static bool IsCompletedProgressEntry(LoadProgressEntry entry)
    {
        return entry.IsFinal
            || string.Equals(entry.Phase, "complete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Phase, "cache", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Phase, "stopped", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldQuietCompactQueryProgressOnMobile()
    {
        if (_isLoading
            || _isQueryProgressExpanded
            || !string.IsNullOrWhiteSpace(_sourceProgressFilter))
        {
            return false;
        }

        return !GroupedLoadProgressEntries().Any(IsFailureProgressEntry);
    }

    private static bool IsFailureProgressEntry(LoadProgressEntry entry)
    {
        return string.Equals(entry.Phase, "error", StringComparison.OrdinalIgnoreCase)
            || entry.ProgressText?.Contains("failed", StringComparison.OrdinalIgnoreCase) == true
            || entry.ProgressText?.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) == true;
    }

    private string QueryProgressSummaryText()
    {
        if (!string.IsNullOrWhiteSpace(_sourceProgressFilter))
        {
            return $"{_sourceProgressFilter}: {_visibleItems.Count.ToString("N0", CultureInfo.InvariantCulture)} shown / {_items.Count.ToString("N0", CultureInfo.InvariantCulture)} total";
        }

        return $"{_items.Count.ToString("N0", CultureInfo.InvariantCulture)} total";
    }

    private string? QueryProgressDetailsId()
    {
        return _isQueryProgressExpanded ? "query-progress-details" : null;
    }

    private static string AriaExpanded(bool expanded)
    {
        return expanded ? "true" : "false";
    }

    private void ToggleQueryProgressDetails()
    {
        _isQueryProgressExpanded = !_isQueryProgressExpanded;
    }

    private async Task ToggleCommandPalette()
    {
        _isCommandPaletteOpen = !_isCommandPaletteOpen;
        _deletedPreset = null;
        // Another device can have saved or deleted presets, or hidden titles, since this page read them.
        if (_isCommandPaletteOpen)
        {
            await LoadPresetsAsync();
            await LoadHiddenTitlesAsync();
            RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: _isLoading);
        }
    }

    private void CloseCommandPalette()
    {
        _isCommandPaletteOpen = false;
        _deletedPreset = null;
    }

    private async Task QuickRefreshFromCommandPaletteAsync()
    {
        _isCommandPaletteOpen = false;
        await QuickRefreshAsync();
    }

    private async Task FullRefreshFromCommandPaletteAsync()
    {
        _isCommandPaletteOpen = false;
        await RefreshAsync();
    }

    private void ShowSourceDetailsFromCommandPalette()
    {
        _isCommandPaletteOpen = false;
        _isQueryProgressExpanded = true;
    }

    private async Task CurrentWeekFromCommandPaletteAsync()
    {
        _isCommandPaletteOpen = false;
        await CurrentWeek();
    }

    private void OpenSettings()
    {
        _isCommandPaletteOpen = false;
        Navigation.NavigateTo("/settings");
    }

    private string QueryProgressClass(LoadProgressEntry entry)
    {
        var classes = new List<string> { "query-progress-entry" };
        if (IsSourceProgressFilterActive(entry))
        {
            classes.Add("active");
        }

        if (entry.IsFinal || string.Equals(entry.Phase, "complete", StringComparison.OrdinalIgnoreCase))
        {
            classes.Add("final");
        }

        if (entry.FromCache)
        {
            classes.Add("cache");
        }

        if (string.Equals(entry.Phase, "stopped", StringComparison.OrdinalIgnoreCase))
        {
            classes.Add("stopped");
        }

        return string.Join(' ', classes);
    }

    private string QueryProgressTitle(LoadProgressEntry entry)
    {
        return IsSourceProgressFilterActive(entry)
            ? "Show all loaded sources"
            : $"Show only {entry.SourceName} results";
    }

    private static int QueryProgressPercent(LoadProgressEntry entry)
    {
        if (entry.IsFinal || string.Equals(entry.Phase, "complete", StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (entry.CompletedWork is not { } completed || entry.TotalWork is not > 0)
        {
            return 0;
        }

        return Math.Clamp((int)Math.Round(completed * 100d / entry.TotalWork.Value), 0, 100);
    }

    private static string QueryProgressWidth(LoadProgressEntry entry)
    {
        return $"{QueryProgressPercent(entry).ToString(CultureInfo.InvariantCulture)}%";
    }

    private static string FormatElapsed(long elapsedMilliseconds)
    {
        return elapsedMilliseconds < 1000
            ? $"{elapsedMilliseconds.ToString(CultureInfo.InvariantCulture)} ms"
            : $"{(elapsedMilliseconds / 1000d).ToString("0.0", CultureInfo.InvariantCulture)} s";
    }

    private static string FormatSourceCardCount(int itemCount)
    {
        return itemCount == 1 ? "1 card" : $"{itemCount.ToString("N0", CultureInfo.InvariantCulture)} cards";
    }

    private static string FormatUnmappedCount(int count)
    {
        return count == 1 ? "1 unverified" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} unverified";
    }

    private bool IsSourceProgressFilterActive(LoadProgressEntry entry)
    {
        return string.Equals(_sourceProgressFilter, entry.SourceName, StringComparison.OrdinalIgnoreCase);
    }

    private void ToggleSourceProgressFilter(LoadProgressEntry entry)
    {
        _sourceProgressFilter = IsSourceProgressFilterActive(entry)
            ? null
            : entry.SourceName;
        RecalculateVisibleItems();
    }

    private async Task ClearSourceProgressFilterAsync()
    {
        await FocusCalendarHeadingAsync();
        _sourceProgressFilter = null;
        RecalculateVisibleItems();
        QueueCalendarHeadingFocus();
        await FocusCalendarHeadingAsync();
    }

    private async Task OnSelectedDayChanged(DateOnly day)
    {
        _selectedDay = day;
        UpdateUrl(replace: true, forceLoadOnChange: false);
        await Task.CompletedTask;
    }

    private async Task NavigateToCalendarDayAsync(DateOnly day)
    {
        _selectedDay = day;
        var targetWeekStart = CalendarFilters.StartOfWeek(day);
        if (_filters.WeekStart == targetWeekStart)
        {
            return;
        }

        _filters.WeekStart = targetWeekStart;
        MarkScopeChangePending();
        RecalculateVisibleItems();
        var navigationChanged = UpdateUrl(replace: true);
        // The last day was left at the bottom of the page; the new week starts at the top, like with Next.
        await ResetCalendarScrollAsync();
        await PersistCurrentFiltersAsync();
        if (!navigationChanged)
        {
            await LoadAsync();
        }
    }

    private DateOnly? PriorityDateForCurrentWeek(DateOnly start, DateOnly end)
    {
        if (_selectedDay is { } selectedDay && selectedDay >= start && selectedDay <= end)
        {
            return selectedDay;
        }

        // A bare week URL selects today when the shown week contains it.
        var today = DateOnly.FromDateTime(DateTime.Today);
        return today >= start && today <= end ? today : start;
    }

    private CalendarPageMode ResolvePageMode()
    {
        return ResolvePageMode(Navigation.Uri);
    }

    private CalendarPageMode ResolvePageMode(string uri)
    {
        return CalendarQueryCodec.ResolvePageMode(Navigation.ToAbsoluteUri(uri));
    }

    private void ApplyPageMode()
    {
        ApplyPageMode(_filters);
    }

    private void ApplyPageMode(CalendarFilters filters)
    {
        CalendarFilterState.ApplyPageMode(filters, _pageMode);
    }

    private void OpenFilters()
    {
        _isCommandPaletteOpen = false;
        _isFilterPaneOpen = true;
        if (_hasRendered && _filterCatalogFailed)
        {
            StartFilterCatalogLoadInBackground();
        }
    }

    private async Task LoadPresetsAsync()
    {
        try
        {
            _filterPresets = await CalendarPresetService.GetPresetsAsync(_pageMode, _disposeCancellation.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _filterPresets = [];
        }
    }

    private bool IsHidden(PremiereItem item) => HiddenTitleService.IsHidden(item, _hiddenKeys);

    private async Task LoadHiddenTitlesAsync()
    {
        // Only the newest read counts: an older one may end after it.
        var read = ++_hiddenTitlesReads;
        try
        {
            var titles = await HiddenTitleService.GetAsync(_disposeCancellation.Token);
            if (read == _hiddenTitlesReads) UseHiddenTitles(titles);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The calendar still works; hidden titles show until the list can be read again.
            Logger.LogWarning(ex, "The hidden titles could not be read.");
        }
    }

    private void OnHiddenTitlesChanged() => _ = ApplyHiddenTitlesChangeAsync();

    private async Task ApplyHiddenTitlesChangeAsync()
    {
        try
        {
            await InvokeAsync(async () =>
            {
                if (_isDisposed) return;
                await LoadHiddenTitlesAsync();
                if (_isDisposed) return;
                RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: _isLoading);
                StateHasChanged();
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or ObjectDisposedException or JSDisconnectedException)
        {
            // The page is closing.
        }
    }

    private void UseHiddenTitles(IReadOnlyList<HiddenTitle> titles)
    {
        _hiddenTitles = titles;
        _hiddenKeys = HiddenTitleService.Keys(titles);
    }

    private Task HideTitleAsync(PremiereItem item) => ChangeHiddenTitlesAsync(
        () => HiddenTitleService.HideAsync(item, _disposeCancellation.Token),
        $"{item.Title} is hidden", "Bring it back under More, Hidden titles.");

    private Task ShowTitleAgainAsync(HiddenTitle title) => ChangeHiddenTitlesAsync(
        () => HiddenTitleService.ShowAsync(title.Key, _disposeCancellation.Token),
        $"{title.Name} is shown again", "It is back in the weeks where it premieres.");

    private async Task ChangeHiddenTitlesAsync(Func<Task<IReadOnlyList<HiddenTitle>>> change, string done, string hint)
    {
        try
        {
            _hiddenTitlesReads++;
            UseHiddenTitles(await change());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The hidden titles could not be saved.");
            ShowToast(ToastKind.Error, "Not saved", "The list of hidden titles could not be saved.");
            return;
        }

        RecalculateVisibleItems(preserveCurrentOrder: true, retainMissingItems: _isLoading);
        ShowToast(ToastKind.Success, done, hint);
    }

    private async Task SavePresetAsync()
    {
        if (_isSavingPreset)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_presetName))
        {
            ShowToast(ToastKind.Info, "Preset not saved", "Type a name for the preset first.");
            return;
        }

        _isSavingPreset = true;
        try
        {
            // Replace only a preset this page showed: another device may have saved the name since the list was read.
            var preset = await CalendarPresetService.SaveAsync(_presetName, _pageMode, _filters, _disposeCancellation.Token,
                replaceExisting: PresetNameExists());
            if (preset is null)
            {
                await LoadPresetsAsync();
                ShowToast(ToastKind.Info, "Preset not saved", "A preset with this name was saved elsewhere. Choose Replace preset to overwrite it, or type another name.");
                return;
            }

            _presetName = "";
            await LoadPresetsAsync();
            // A replaced preset keeps the date it was first saved.
            ShowToast(ToastKind.Success, preset.CreatedUtc == preset.UpdatedUtc ? "Preset saved" : "Preset replaced", preset.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Preset failed", ex.Message);
        }
        finally
        {
            _isSavingPreset = false;
        }
    }

    private async Task OnPresetNameKeyDownAsync(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs args)
    {
        if (args.Key == "Enter" && !args.Repeat)
        {
            await SavePresetAsync();
        }
    }

    private bool PresetNameExists() => _filterPresets.Any(preset =>
        string.Equals(preset.Name, _presetName.Trim(), StringComparison.CurrentCultureIgnoreCase));

    private async Task DeletePresetAsync(CalendarFilterPreset preset)
    {
        try
        {
            _deletedPreset = await CalendarPresetService.DeleteAsync(preset.Id, _disposeCancellation.Token);
            await LoadPresetsAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Preset not deleted", ex.Message);
        }
    }

    private async Task UndoDeletePresetAsync()
    {
        if (_deletedPreset is not { } preset) return;

        try
        {
            if (await CalendarPresetService.RestoreAsync(preset, _disposeCancellation.Token))
            {
                ShowToast(ToastKind.Success, "Preset is back", preset.Name);
            }
            else
            {
                ShowToast(ToastKind.Info, "Preset not brought back", $"There is a newer preset with the name {preset.Name}.");
            }

            _deletedPreset = null;
            await LoadPresetsAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowToast(ToastKind.Error, "Preset not brought back", ex.Message);
        }
    }

    private async Task ApplyPresetAsync(CalendarFilterPreset preset)
    {
        var weekStart = _filters.WeekStart;
        var selectedDay = _selectedDay;
        var previousCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
        var filters = CalendarFilterState.Clone(preset.Filters);
        filters.WeekStart = weekStart;
        CalendarFilterState.ApplyPageMode(filters, _pageMode);
        CalendarFilterState.NormalizeForCalendar(filters);
        _filters = filters;
        _selectedDay = selectedDay;
        _isCommandPaletteOpen = false;
        ShowToast(ToastKind.Success, "Preset applied", preset.Name);
        RecalculateVisibleItems();
        var nextCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
        var forceLoadOnChange = !string.Equals(previousCriteriaKey, nextCriteriaKey, StringComparison.Ordinal);
        var navigationChanged = UpdateUrl(replace: true, forceLoadOnChange);
        await PersistCurrentFiltersAsync();
        if (!navigationChanged && forceLoadOnChange)
        {
            await LoadAsync();
        }
    }

    private async Task AddToArrAsync(PremiereItem item)
    {
        var key = ArrAddKey.For(item);
        if (_arrAddStates.ContainsKey(key))
        {
            return;
        }

        _arrAddStates = _arrAddStates.SetItem(key, ArrAddState.Adding);
        var added = false;
        try
        {
            var result = await ArrIntegrationService.AddAsync(item);
            added = result.Succeeded;
            if (result.Succeeded)
            {
                var title = result.Target == ArrIntegrationTarget.Radarr ? "Radarr" : "Sonarr";
                ShowToast(ToastKind.Success, title, result.Message);
            }
            else
            {
                // Not "failed": the message can also say that the answer is unknown.
                var title = result.Target == ArrIntegrationTarget.Radarr ? "Radarr problem" : "Sonarr problem";
                ShowToast(ToastKind.Error, title, result.Message);
            }
        }
        catch (Exception ex)
        {
            ShowToast(ToastKind.Error, "Integration failed", ex.Message);
        }
        finally
        {
            _arrAddStates = added
                ? _arrAddStates.SetItem(key, ArrAddState.Added)
                : _arrAddStates.Remove(key);
        }
    }

    private void ShowToast(ToastKind kind, string title, string message)
    {
        // An action can end after the page was closed; nobody sees its message then.
        if (_disposeCancellation.IsCancellationRequested) return;
        var toast = new ToastMessage(Guid.NewGuid(), kind, title, message);
        ToastMessage.AddTo(_toasts, toast);
        if (kind != ToastKind.Error)
        {
            // Error toasts stay until the user dismisses them.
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

    private Task CloseFilters()
    {
        _isFilterPaneOpen = false;
        return Task.CompletedTask;
    }

    private async Task SaveFilters(CalendarFilters savedFilters)
    {
        var weekStart = _filters.WeekStart;
        var previousCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
        CalendarFilterState.NormalizeForCalendar(savedFilters);
        CalendarFilterState.ApplyPageMode(savedFilters, _pageMode);
        // The dialog cannot show these, and it has them already as filters for series and movies.
        CalendarFilterState.ClearSharedLinkFilters(savedFilters);
        _filters = CalendarFilterState.Clone(savedFilters);
        _filters.WeekStart = weekStart;
        _isFilterPaneOpen = false;
        _queuedViewSyncState = null;
        RecalculateVisibleItems();
        var nextCriteriaKey = PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey();
        var forceLoadOnChange = !string.Equals(previousCriteriaKey, nextCriteriaKey, StringComparison.Ordinal);
        var navigationChanged = UpdateUrl(replace: true, forceLoadOnChange);
        await PersistCurrentFiltersAsync();
        if (!navigationChanged && forceLoadOnChange)
        {
            await LoadAsync();
        }
    }

    private int ActiveFilterCount()
    {
        return CalendarFilterSummary.Describe(_filters, _pageMode).Count;
    }

    private async Task PreviousWeek()
    {
        _filters.WeekStart = _filters.WeekStart.AddDays(-7);
        _selectedDay = _filters.WeekStart;
        // Show the loading state for the new week on the very next render.
        MarkScopeChangePending();
        var navigationChanged = UpdateUrl(replace: true);
        await ResetCalendarScrollAsync();
        await PersistCurrentFiltersAsync();
        if (!navigationChanged)
        {
            await LoadAsync();
        }
    }

    private async Task CurrentWeek()
    {
        _filters.WeekStart = CalendarFilters.StartOfWeek(DateOnly.FromDateTime(DateTime.Today));
        _selectedDay = DateOnly.FromDateTime(DateTime.Today);
        MarkScopeChangePending();
        var navigationChanged = UpdateUrl(replace: true);
        await ResetCalendarScrollAsync();
        await PersistCurrentFiltersAsync();
        if (!navigationChanged)
        {
            await LoadAsync();
        }
    }

    private async Task NextWeek()
    {
        _filters.WeekStart = _filters.WeekStart.AddDays(7);
        _selectedDay = _filters.WeekStart;
        MarkScopeChangePending();
        var navigationChanged = UpdateUrl(replace: true);
        await ResetCalendarScrollAsync();
        await PersistCurrentFiltersAsync();
        if (!navigationChanged)
        {
            await LoadAsync();
        }
    }

    private void ApplyQueryParameters()
    {
        ApplyQueryParameters(Navigation.Uri);
    }

    private void ApplyQueryParameters(string uri)
    {
        var query = QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(uri).Query);
        var previousWeek = _filters.WeekStart;
        _filters = CalendarFilters.CreateDefault();
        _filters.WeekStart = previousWeek;
        _filters.ShowSeries = true;
        _filters.ShowMovies = true;

        if (TryGet(query, "week", out var week)
            && DateOnly.TryParseExact(week, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var weekStart))
        {
            _filters.WeekStart = CalendarFilters.StartOfWeek(weekStart);
        }

        _selectedDay = null;
        if (TryGet(query, "day", out var day)
            && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var selectedDay))
        {
            _selectedDay = selectedDay;
            _filters.WeekStart = CalendarFilters.StartOfWeek(selectedDay);
        }

        if (TryGet(query, "media", out var media))
        {
            (_filters.ShowSeries, _filters.ShowMovies) = media.ToLowerInvariant() switch
            {
                "series" => (true, false),
                "movies" => (false, true),
                _ => (true, true)
            };
        }

        if (TryGet(query, "sort", out var sort))
        {
            _filters.SortMode = ParseSortMode(sort);
        }

        if (TryGet(query, "dir", out var direction))
        {
            _filters.SortDirection = string.Equals(direction, "desc", StringComparison.OrdinalIgnoreCase)
                ? SortDirection.Descending
                : SortDirection.Ascending;
        }

        _filters.MinScore = ParseDouble(query, "min", _filters.MinScore);
        _filters.MaxScore = ParseDouble(query, "max", _filters.MaxScore);
        _filters.MinVoteCount = ParseInt(query, "minVotes", _filters.MinVoteCount);
        _filters.RuntimeMinMinutes = ParseInt(query, "runtimeMin", _filters.RuntimeMinMinutes);
        _filters.RuntimeMaxMinutes = ParseInt(query, "runtimeMax", _filters.RuntimeMaxMinutes);
        if (TryGet(query, "score", out var scoreSource))
        {
            _filters.ScoreSource = ParseScoreSource(scoreSource);
        }

        if (TryGet(query, "lang", out var language))
        {
            _filters.Language = language.ToLowerInvariant() switch
            {
                "en" => LanguageFilter.English,
                "nl" => LanguageFilter.Dutch,
                "fr" => LanguageFilter.French,
                _ => LanguageFilter.Both
            };
        }

        if (TryGet(query, "origin", out var origin))
        {
            _filters.OriginGroup = origin.ToLowerInvariant() switch
            {
                "be" => OriginGroupFilter.Belgium,
                "us" => OriginGroupFilter.UnitedStates,
                "gb" => OriginGroupFilter.UnitedKingdom,
                "au" => OriginGroupFilter.Australia,
                "nl" => OriginGroupFilter.DutchLanguage,
                _ => OriginGroupFilter.AllConfigured
            };
        }

        if (TryGet(query, "genres", out var genres))
        {
            _filters.GenreIds = genres
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct()
                .Order()
                .ToList();
        }

        if (TryGet(query, "sources", out var sources))
        {
            _filters.SelectedSources = sources
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(source => !string.IsNullOrWhiteSpace(source))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(source => source, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        _filters.NetworkText = QueryText(query, "network");
        _filters.KeywordText = QueryText(query, "keywords");
        _filters.SearchText = QueryText(query, "q");

        ApplyMediaFilterQuery(query, PremiereMediaType.Series, "series", _filters.SeriesFilters);
        ApplyMediaFilterQuery(query, PremiereMediaType.Movie, "movie", _filters.MovieFilters);
        ApplyLegacyMediaQuery(query);
        MirrorSingleMediaLanguageQueryForAllView(query);
        CalendarFilterState.NormalizeForCalendar(_filters);
    }

    private void ApplyMediaFilterQuery(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        PremiereMediaType mediaType,
        string prefix,
        MediaFilterSet filters)
    {
        if (TryGet(query, $"{prefix}Lang", out var language))
        {
            filters.OriginalLanguages = [.. LanguageCodes.NormalizeAll(language.Split(',')
                .Where(value => !value.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)))];
        }

        filters.OriginCountries = ParseStringList(query, $"{prefix}Origins", ',')
            .Select(country => country.ToUpperInvariant())
            .ToList();
        filters.GenreIds = ParseIntList(query, $"{prefix}Genres");
        filters.SelectedSources = ParseStringList(query, $"{prefix}Sources", '|');
        filters.WatchRegion = QueryText(query, $"{prefix}WatchRegion").ToUpperInvariant();
        filters.SourceText = QueryText(query, $"{prefix}SourceText");
        filters.MonetizationTypes = ParseStringList(query, $"{prefix}Availabilities", ',');
        if (mediaType == PremiereMediaType.Movie)
        {
            filters.MovieReleaseTypes = ParseIntList(query, $"{prefix}ReleaseTypes");
            filters.Certifications = ParseStringList(query, $"{prefix}Certifications", '|');
            filters.CertificationCountry = QueryText(query, $"{prefix}CertificationCountry").ToUpperInvariant();
        }

        if (mediaType == PremiereMediaType.Series)
        {
            filters.TvStatuses = ParseStringList(query, $"{prefix}Statuses", '|');
            filters.TvTypes = ParseStringList(query, $"{prefix}Types", '|');
        }

        filters.RuntimeMinMinutes = ParseInt(query, $"{prefix}RuntimeMin", filters.RuntimeMinMinutes);
        filters.RuntimeMaxMinutes = ParseInt(query, $"{prefix}RuntimeMax", filters.RuntimeMaxMinutes);
        filters.KeywordText = QueryText(query, $"{prefix}Keywords");
        filters.SearchText = QueryText(query, $"{prefix}Q");
    }

    private void ApplyLegacyMediaQuery(IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query)
    {
        var targets = _pageMode switch
        {
            CalendarPageMode.Series => new[] { (Prefix: "series", Filters: _filters.SeriesFilters) },
            CalendarPageMode.Movies => new[] { (Prefix: "movie", Filters: _filters.MovieFilters) },
            _ => new[] { (Prefix: "series", Filters: _filters.SeriesFilters), (Prefix: "movie", Filters: _filters.MovieFilters) }
        };

        foreach (var (prefix, target) in targets)
        {
            if (TryGet(query, "lang", out _) && !TryGet(query, $"{prefix}Lang", out _))
            {
                target.OriginalLanguages = CalendarFilterState.LanguageValue(_filters.Language) == "both"
                    ? []
                    : [CalendarFilterState.LanguageValue(_filters.Language)];
            }
            if (TryGet(query, "runtimeMin", out _) && !TryGet(query, $"{prefix}RuntimeMin", out _))
            {
                target.RuntimeMinMinutes = _filters.RuntimeMinMinutes;
            }
            if (TryGet(query, "runtimeMax", out _) && !TryGet(query, $"{prefix}RuntimeMax", out _))
            {
                target.RuntimeMaxMinutes = _filters.RuntimeMaxMinutes;
            }
            if (HasMediaFilterQuery(query, prefix))
            {
                continue;
            }

            target.OriginCountries = CalendarFilterState.OriginCountryValues(_filters.OriginGroup);
            target.GenreIds = [.. _filters.GenreIds];
            target.SelectedSources = [.. _filters.SelectedSources];
            target.SourceText = _filters.NetworkText;
            target.KeywordText = _filters.KeywordText;
            target.SearchText = _filters.SearchText;
        }
    }

    private static bool HasMediaFilterQuery(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string prefix)
    {
        return query.Keys.Any(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (key[prefix.Length..].ToLowerInvariant() switch
            {
                "lang" or "origins" or "genres" or "sources" or "watchregion" or "sourcetext"
                    or "availabilities" or "runtimemin" or "runtimemax" or "keywords" or "q" => true,
                "releasetypes" or "certifications" or "certificationcountry" => prefix == "movie",
                "statuses" or "types" => prefix == "series",
                _ => false
            }));
    }

    private void MirrorSingleMediaLanguageQueryForAllView(IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query)
    {
        if (_pageMode != CalendarPageMode.All || !_filters.ShowSeries || !_filters.ShowMovies)
        {
            return;
        }

        var hasSeriesLanguageQuery = TryGet(query, "seriesLang", out _);
        var hasMovieLanguageQuery = TryGet(query, "movieLang", out _);

        if (hasSeriesLanguageQuery && !hasMovieLanguageQuery)
        {
            _filters.MovieFilters.OriginalLanguages = [.. _filters.SeriesFilters.OriginalLanguages];
        }
        else if (hasMovieLanguageQuery && !hasSeriesLanguageQuery)
        {
            _filters.SeriesFilters.OriginalLanguages = [.. _filters.MovieFilters.OriginalLanguages];
        }
    }

    private bool UpdateUrl(bool replace, bool forceLoadOnChange = true, bool chosen = true)
    {
        var url = BuildFilterUrl();
        if (!string.Equals(Navigation.Uri, url, StringComparison.Ordinal))
        {
            _forceLoadOnNextLocationChange = forceLoadOnChange;
            _chosenUrl = chosen ? url : null;
            Navigation.NavigateTo(url, replace: replace);
            return true;
        }

        // Choosing what Back already shows here is a choice too, but no change of the address reports it.
        if (chosen) _ = PublishCurrentViewSyncUrlAsync(url);
        return false;
    }

    private void QueueCalendarHeadingFocus()
    {
        _focusCalendarHeadingAfterRender = true;
    }

    private async Task FocusCalendarHeadingAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("premiereCalendarWeek.focusSelector", "[data-testid='calendar-focus-target']");
        }
        catch (InvalidOperationException)
        {
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ResetCalendarScrollAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("premiereCalendarWeek.scrollCalendarToTop");
        }
        catch (InvalidOperationException)
        {
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PersistCurrentFiltersAsync()
    {
        if (!_hasRendered)
        {
            return;
        }

        await PersistFiltersForModeAsync(_pageMode, _filters);
    }

    private async Task PersistFiltersForModeAsync(CalendarPageMode mode, CalendarFilters filters)
    {
        try
        {
            var query = BuildFilterQuery(mode, filters);
            await JS.InvokeVoidAsync("premiereFilterStorage.set", StorageKey(mode), query);
        }
        catch (InvalidOperationException)
        {
        }
        catch (JSException)
        {
        }
        catch (JSDisconnectedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> RestoreSavedFiltersIfNeededAsync(string location)
    {
        // Always consume the one-shot flag, even when this location is returned early below.
        var suppressRestore = _suppressLocalFilterRestoreOnce;
        _suppressLocalFilterRestoreOnce = false;
        if (suppressRestore || !_hasRendered || HasMeaningfulFilterQuery(location))
        {
            return false;
        }

        var mode = ResolvePageMode(location);
        try
        {
            var savedQuery = await GetSavedFilterQueryAsync(mode);
            // The user can go to another page while the browser answers.
            if (string.IsNullOrWhiteSpace(savedQuery) || _isDisposed || !string.Equals(Navigation.Uri, location, StringComparison.Ordinal))
            {
                return false;
            }

            var absoluteUri = Navigation.ToAbsoluteUri(location);
            var path = absoluteUri.GetLeftPart(UriPartial.Path);
            var restoredQuery = FilterStorageQueryComposer.ComposeRestoredQuery(absoluteUri.Query, savedQuery);
            if (string.IsNullOrWhiteSpace(restoredQuery)
                || !FilterStorageQueryComposer.HasMeaningfulFilterQuery($"?{restoredQuery}"))
            {
                return false;
            }

            var target = $"{path}?{restoredQuery}";
            if (string.Equals(target, $"{path}{absoluteUri.Query}", StringComparison.Ordinal))
            {
                return false;
            }

            _forceLoadOnNextLocationChange = !_hasLoadedAtLeastOnce;
            Navigation.NavigateTo(target, replace: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (JSException)
        {
            return false;
        }
        catch (JSDisconnectedException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<string?> GetSavedFilterQueryAsync(CalendarPageMode mode)
    {
        try
        {
            return await JS.InvokeAsync<string?>("premiereFilterStorage.get", StorageKey(mode));
        }
        catch (JSDisconnectedException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static bool HasMeaningfulFilterQuery(string location)
    {
        return FilterStorageQueryComposer.HasMeaningfulFilterQuery(new Uri(location, UriKind.Absolute).Query);
    }

    private static string StorageKey(CalendarPageMode mode)
    {
        return mode switch
        {
            CalendarPageMode.Series => "premiere-calendar:filters:v2:series",
            CalendarPageMode.Movies => "premiere-calendar:filters:v2:movies",
            _ => "premiere-calendar:filters:v2:all"
        };
    }

    private string BuildFilterUrl()
    {
        return BuildFilterUrl(_pageMode, _filters, _selectedDay);
    }

    private string BuildFilterUrl(CalendarPageMode mode, CalendarFilters filters, DateOnly? selectedDay = null)
    {
        var baseUri = Navigation.ToAbsoluteUri(Navigation.Uri).GetLeftPart(UriPartial.Path);
        var parameters = BuildFilterParameters(mode, filters, includeWeek: true, selectedDay);

        return parameters.Count == 0
            ? baseUri
            : QueryHelpers.AddQueryString(baseUri, parameters);
    }

    private string BuildFilterQuery(CalendarPageMode mode, CalendarFilters filters)
    {
        return ToQueryString(BuildFilterParameters(mode, filters, includeWeek: false));
    }

    private static Dictionary<string, string?> BuildFilterParameters(
        CalendarPageMode mode,
        CalendarFilters filters,
        bool includeWeek,
        DateOnly? selectedDay = null)
    {
        var parameters = new Dictionary<string, string?>();

        if (includeWeek)
        {
            parameters["week"] = filters.WeekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (selectedDay is { } day
                && day >= filters.WeekStart
                && day <= filters.WeekStart.AddDays(6))
            {
                parameters["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }

        if (filters.SortMode != PremiereSortMode.PremiereDate)
        {
            parameters["sort"] = SortModeValue(filters.SortMode);
        }

        if (filters.SortDirection != SortDirection.Ascending)
        {
            parameters["dir"] = filters.SortDirection == SortDirection.Descending ? "desc" : "asc";
        }

        if (filters.MinScore > 0)
        {
            parameters["min"] = PremiereDiscoveryCriteria.FormatScore(filters.MinScore);
        }

        if (filters.MaxScore < 10)
        {
            parameters["max"] = PremiereDiscoveryCriteria.FormatScore(filters.MaxScore);
        }

        if (filters.ScoreSource != ScoreSource.Tmdb)
        {
            parameters["score"] = ScoreSourceValue(filters.ScoreSource);
        }

        if (filters.MinVoteCount > 0)
        {
            parameters["minVotes"] = filters.MinVoteCount.ToString(CultureInfo.InvariantCulture);
        }

        if (filters.Language != LanguageFilter.Both)
        {
            parameters["lang"] = CalendarFilterState.LanguageValue(filters.Language);
        }

        if (filters.OriginGroup != OriginGroupFilter.AllConfigured)
        {
            parameters["origin"] = OriginValue(filters.OriginGroup);
        }

        if (filters.RuntimeMinMinutes > 0)
        {
            parameters["runtimeMin"] = filters.RuntimeMinMinutes.ToString(CultureInfo.InvariantCulture);
        }

        if (filters.RuntimeMaxMinutes < 360)
        {
            parameters["runtimeMax"] = filters.RuntimeMaxMinutes.ToString(CultureInfo.InvariantCulture);
        }

        if (mode == CalendarPageMode.All && MediaValue(filters) != "all")
        {
            parameters["media"] = MediaValue(filters);
        }

        if (filters.GenreIds.Count > 0)
        {
            parameters["genres"] = string.Join(',', filters.GenreIds);
        }

        if (filters.SelectedSources.Count > 0)
        {
            parameters["sources"] = string.Join('|', filters.SelectedSources);
        }

        AddIfNotBlank(parameters, "network", filters.NetworkText);
        AddIfNotBlank(parameters, "keywords", filters.KeywordText);
        AddIfNotBlank(parameters, "q", filters.SearchText);

        if (mode is CalendarPageMode.All or CalendarPageMode.Series)
        {
            AddMediaFilterParameters(parameters, PremiereMediaType.Series, "series", filters.SeriesFilters);
        }

        if (mode is CalendarPageMode.All or CalendarPageMode.Movies)
        {
            AddMediaFilterParameters(parameters, PremiereMediaType.Movie, "movie", filters.MovieFilters);
        }

        return parameters;
    }

    private static void AddMediaFilterParameters(
        IDictionary<string, string?> parameters,
        PremiereMediaType mediaType,
        string prefix,
        MediaFilterSet filters)
    {
        // The language and runtime profile is always explicit so a shared or bookmarked URL does not
        // depend on the receiving device's saved filters or built-in defaults.
        parameters[$"{prefix}Lang"] = filters.OriginalLanguages.Count == 0 ? "all" : string.Join(',', filters.OriginalLanguages);
        AddIfNotEmpty(parameters, $"{prefix}Origins", filters.OriginCountries, ',');
        AddIfNotEmpty(parameters, $"{prefix}Genres", filters.GenreIds, ',');
        AddIfNotEmpty(parameters, $"{prefix}Sources", filters.SelectedSources, '|');
        AddIfNotBlank(parameters, $"{prefix}WatchRegion", filters.WatchRegion);
        AddIfNotBlank(parameters, $"{prefix}SourceText", filters.SourceText);
        AddIfNotEmpty(parameters, $"{prefix}Availabilities", filters.MonetizationTypes, ',');
        if (mediaType == PremiereMediaType.Movie)
        {
            AddIfNotEmpty(parameters, $"{prefix}ReleaseTypes", filters.MovieReleaseTypes, ',');
            AddIfNotEmpty(parameters, $"{prefix}Certifications", filters.Certifications, '|');
            AddIfNotBlank(parameters, $"{prefix}CertificationCountry", filters.CertificationCountry);
        }

        if (mediaType == PremiereMediaType.Series)
        {
            AddIfNotEmpty(parameters, $"{prefix}Statuses", filters.TvStatuses, '|');
            AddIfNotEmpty(parameters, $"{prefix}Types", filters.TvTypes, '|');
        }

        parameters[$"{prefix}RuntimeMin"] = filters.RuntimeMinMinutes.ToString(CultureInfo.InvariantCulture);
        parameters[$"{prefix}RuntimeMax"] = filters.RuntimeMaxMinutes.ToString(CultureInfo.InvariantCulture);

        AddIfNotBlank(parameters, $"{prefix}Keywords", filters.KeywordText);
        AddIfNotBlank(parameters, $"{prefix}Q", filters.SearchText);
    }

    private static void AddIfNotBlank(IDictionary<string, string?> parameters, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parameters[key] = value.Trim();
        }
    }

    private static void AddIfNotEmpty<T>(
        IDictionary<string, string?> parameters,
        string key,
        IReadOnlyCollection<T> values,
        char separator)
    {
        if (values.Count > 0)
        {
            parameters[key] = string.Join(separator, values);
        }
    }

    private static string ToQueryString(IDictionary<string, string?> parameters)
    {
        return string.Join(
            '&',
            parameters
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}"));
    }

    private static string MediaValue(CalendarFilters filters)
    {
        if (filters.ShowSeries && !filters.ShowMovies)
        {
            return "series";
        }

        if (!filters.ShowSeries && filters.ShowMovies)
        {
            return "movies";
        }

        return "all";
    }

    private static PremiereSortMode ParseSortMode(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "title" => PremiereSortMode.Title,
            "score" => PremiereSortMode.Score,
            "votes" => PremiereSortMode.VoteCount,
            "runtime" => PremiereSortMode.Runtime,
            _ => PremiereSortMode.PremiereDate
        };
    }

    private static string SortModeValue(PremiereSortMode value)
    {
        return value switch
        {
            PremiereSortMode.Title => "title",
            PremiereSortMode.Score => "score",
            PremiereSortMode.VoteCount => "votes",
            PremiereSortMode.Runtime => "runtime",
            _ => "date"
        };
    }

    private static ScoreSource ParseScoreSource(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "imdb" => ScoreSource.Imdb,
            "rt" or "rotten" or "rottentomatoes" => ScoreSource.RottenTomatoes,
            "meta" or "metacritic" => ScoreSource.Metacritic,
            _ => ScoreSource.Tmdb
        };
    }

    private static string ScoreSourceValue(ScoreSource value)
    {
        return value switch
        {
            ScoreSource.Imdb => "imdb",
            ScoreSource.RottenTomatoes => "rt",
            ScoreSource.Metacritic => "meta",
            _ => "tmdb"
        };
    }

    private static string OriginValue(OriginGroupFilter value)
    {
        return value switch
        {
            OriginGroupFilter.Belgium => "be",
            OriginGroupFilter.UnitedStates => "us",
            OriginGroupFilter.UnitedKingdom => "gb",
            OriginGroupFilter.Australia => "au",
            OriginGroupFilter.DutchLanguage => "nl",
            _ => "all"
        };
    }

    private static bool TryGet(IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string key, out string value)
    {
        if (query.TryGetValue(key, out var values) && values.Count > 0)
        {
            for (var index = values.Count - 1; index >= 0; index--)
            {
                if (!string.IsNullOrWhiteSpace(values[index]))
                {
                    value = values[index]!;
                    return true;
                }
            }

            value = values[0] ?? "";
            return true;
        }

        value = "";
        return false;
    }

    private static string QueryText(IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string key)
    {
        return TryGet(query, key, out var value) ? value : "";
    }

    private static int ParseInt(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string key,
        int fallback)
    {
        return TryGet(query, key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static double ParseDouble(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string key,
        double fallback)
    {
        return TryGet(query, key, out var value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            ? parsed
            : fallback;
    }

    private static List<string> ParseStringList(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string key,
        char separator)
    {
        return TryGet(query, key, out var value)
            ? value
                .Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];
    }

    private static List<int> ParseIntList(
        IDictionary<string, Microsoft.Extensions.Primitives.StringValues> query,
        string key)
    {
        return TryGet(query, key, out var value)
            ? value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(item => int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct()
                .Order()
                .ToList()
            : [];
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Navigation.LocationChanged -= OnLocationChanged;
        ViewSyncService.StateChanged -= OnViewSyncStateChanged;
        ViewSyncService.DeviceChanged -= OnViewSyncDeviceChanged;
        HiddenTitleService.Changed -= OnHiddenTitlesChanged;
        _disposeCancellation.Cancel();
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _disposeCancellation.Dispose();
    }

    private PageLoadDiagnostic? BeginPageLoadDiagnostic(bool forceRefresh)
    {
        var telemetry = PageServices.GetService<PremiereTelemetry>();
        if (telemetry is null) return null;
        var diagnostic = new PageLoadDiagnostic(telemetry, telemetry.CreateDiagnosticContext(), _filters.WeekStart,
            _pageMode.ToString().ToLowerInvariant(), PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey());
        _pageLoadDiagnostic = diagnostic;
        _pendingPageRenderDiagnostic = null;
        RecordPageDiagnostic(diagnostic, "started", new() { Reason = forceRefresh ? "source_lists" : "normal" });
        return diagnostic;
    }

    private bool IsCurrentPageDiagnostic(PageLoadDiagnostic diagnostic)
        => !_isDisposed && ReferenceEquals(_pageLoadDiagnostic, diagnostic)
            && diagnostic.WeekStart == _filters.WeekStart
            && string.Equals(diagnostic.Media, _pageMode.ToString(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(diagnostic.CacheKey, PremiereDiscoveryCriteria.FromFilters(_filters).CacheKey(), StringComparison.Ordinal);

    private void RecordPageDiagnostic(PageLoadDiagnostic? diagnostic, string eventName, PerformanceDiagnosticDetails? details = null)
    {
        if (diagnostic is null) return;
        var measurements = (details ?? new PerformanceDiagnosticDetails()) with
        {
            Stage = diagnostic.Media, WeekStart = diagnostic.WeekStart, WeekEnd = diagnostic.WeekStart.AddDays(6),
            CacheKey = diagnostic.CacheKey, Count = details?.Count ?? diagnostic.ItemCount,
            Total = details?.Total ?? diagnostic.VisibleCount,
            DurationMilliseconds = details?.DurationMilliseconds ?? Stopwatch.GetElapsedTime(diagnostic.Started).TotalMilliseconds
        };
        diagnostic.Telemetry.RecordDiagnostic("calendar.page." + eventName, diagnostic.Context, measurements);
    }

    private void RequestPageRender(PageLoadDiagnostic? diagnostic, string reason)
    {
        if (diagnostic is not null && IsCurrentPageDiagnostic(diagnostic))
        {
            diagnostic.ItemCount = _items.Count;
            diagnostic.VisibleCount = _visibleItems.Count;
            if (_pendingPageRenderDiagnostic is { } previous)
            {
                RecordPageDiagnostic(previous.Load, "render_coalesced", new()
                {
                    Sequence = previous.Sequence, Reason = previous.Reason, Outcome = "coalesced"
                });
            }
            var request = new PageRenderDiagnostic(diagnostic, ++diagnostic.RenderSequence, reason, Stopwatch.GetTimestamp());
            _pendingPageRenderDiagnostic = request;
            RecordPageDiagnostic(diagnostic, "render_requested", new() { Sequence = request.Sequence, Reason = reason });
        }
        StateHasChanged();
    }

    private void CompletePageRenderDiagnostic()
    {
        var pending = _pendingPageRenderDiagnostic;
        _pendingPageRenderDiagnostic = null;
        if (pending is null || !IsCurrentPageDiagnostic(pending.Load)) return;
        // This is the server component lifecycle commit, not a measurement of browser paint.
        RecordPageDiagnostic(pending.Load, "render_completed", new()
        {
            Sequence = pending.Sequence, Reason = pending.Reason, Outcome = "server_render_commit",
            DurationMilliseconds = Stopwatch.GetElapsedTime(pending.Started).TotalMilliseconds
        });
    }

    private sealed class PageLoadDiagnostic(
        PremiereTelemetry telemetry, PerformanceDiagnosticContext context, DateOnly weekStart, string media, string cacheKey)
    {
        public PremiereTelemetry Telemetry { get; } = telemetry;
        public PerformanceDiagnosticContext Context { get; } = context;
        public DateOnly WeekStart { get; } = weekStart;
        public string Media { get; } = media;
        public string CacheKey { get; } = cacheKey;
        public long Started { get; } = Stopwatch.GetTimestamp();
        public bool SettingsRecorded { get; set; }
        public int ItemCount { get; set; }
        public int VisibleCount { get; set; }
        public long RenderSequence { get; set; }
    }

    private sealed record PageRenderDiagnostic(PageLoadDiagnostic Load, long Sequence, string Reason, long Started);

    private sealed record LoadProgressEntry(
        string SourceName,
        int SourceItemCount,
        int TotalItemCount,
        bool IsFinal,
        bool FromCache,
        IReadOnlyList<PremiereItem> SourceItems,
        IReadOnlyList<PremiereItem> Items,
        int? CompletedWork,
        int? TotalWork,
        string? ProgressText,
        long? ElapsedMilliseconds,
        string Phase,
        int? UnmappedCount);

    private sealed record CacheFreshnessEntry(
        string Label,
        CalendarCacheMetadata? Metadata);
}
