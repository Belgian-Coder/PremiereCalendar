using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using PremiereCalendar.Models;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class SimklClient : ISimklClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan CalendarCacheDuration = TimeSpan.FromHours(5);
    private const int MaxCalendarCacheEntries = 8;
    private const int MaxConcurrentCalendarFeeds = 2;
    private static readonly ConditionalWeakTable<IMemoryCache, CalendarReuseState> CalendarStates = new();

    private readonly HttpClient _httpClient;
    private readonly SimklOptions _options;
    private readonly ISimklSyncStateStore _stateStore;
    private readonly IIntegrationSettingsStore? _settingsStore;
    private readonly PremiereTelemetry? _telemetry;
    private readonly IMemoryCache _failureCache;
    private readonly SemaphoreSlim _calendarFeedSlots;
    private readonly object _calendarCacheLock;
    private readonly Dictionary<string, LinkedListNode<CalendarCacheEntry>> _calendarCache;
    private readonly LinkedList<CalendarCacheEntry> _calendarCacheLru;
    private readonly Dictionary<string, CalendarPublicationState> _calendarPublications;

    private sealed class CalendarReuseState
    {
        public readonly SemaphoreSlim Slots = new(MaxConcurrentCalendarFeeds);
        public readonly object Gate = new();
        public readonly Dictionary<string, LinkedListNode<CalendarCacheEntry>> Cache = new(StringComparer.Ordinal);
        public readonly LinkedList<CalendarCacheEntry> Lru = new();
        public readonly Dictionary<string, CalendarPublicationState> Publications = new(StringComparer.Ordinal);
    }

    public SimklClient(
        HttpClient httpClient,
        IOptions<SimklOptions> options,
        ISimklSyncStateStore stateStore,
        IIntegrationSettingsStore? settingsStore = null,
        PremiereTelemetry? telemetry = null,
        IMemoryCache? cache = null)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _stateStore = stateStore;
        _settingsStore = settingsStore;
        _telemetry = telemetry;
        _failureCache = cache ?? new MemoryCache(new MemoryCacheOptions());
        var reuse = CalendarStates.GetValue(_failureCache, static _ => new CalendarReuseState());
        _calendarFeedSlots = reuse.Slots;
        _calendarCacheLock = reuse.Gate;
        _calendarCache = reuse.Cache;
        _calendarCacheLru = reuse.Lru;
        _calendarPublications = reuse.Publications;
    }

    public async Task<SimklPinCodeResult> RequestPinCodeAsync(string clientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new SimklPinCodeResult(false, Error: "SIMKL client ID is missing.");
        }

        var path = $"oauth/pin?client_id={Uri.EscapeDataString(clientId.Trim())}";
        var (body, _) = await SendPublicTextAsync(HttpMethod.Get, path, cancellationToken);
        if (body is null)
        {
            return new SimklPinCodeResult(false, Error: "Could not request a SIMKL PIN.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var result = GetString(root, "result");
            var userCode = GetString(root, "user_code");
            if (!string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(userCode))
            {
                return new SimklPinCodeResult(
                    false,
                    Error: GetString(root, "message") ?? "SIMKL did not return a PIN code.");
            }

            return new SimklPinCodeResult(
                true,
                UserCode: userCode,
                VerificationUrl: SimklPinPage(GetString(root, "verification_url")),
                ExpiresInSeconds: GetInt32(root, "expires_in", 0),
                IntervalSeconds: Math.Max(1, GetInt32(root, "interval", 5)));
        }
        catch (JsonException)
        {
            return new SimklPinCodeResult(false, Error: "SIMKL PIN response was not valid JSON.");
        }
    }

    public async Task<SimklPinStatusResult> CheckPinCodeAsync(string userCode, string clientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            return new SimklPinStatusResult(SimklPinStatus.Failed, Message: "SIMKL PIN code is missing.");
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new SimklPinStatusResult(SimklPinStatus.Disabled, Message: "SIMKL client ID is missing.");
        }

        var path = $"oauth/pin/{Uri.EscapeDataString(userCode.Trim())}?client_id={Uri.EscapeDataString(clientId.Trim())}";
        var (body, isTemporary) = await SendPublicTextAsync(HttpMethod.Get, path, cancellationToken);
        if (body is null)
        {
            // A timeout or a busy SIMKL says nothing about the code, so it stays valid and the page checks again.
            return isTemporary
                ? new SimklPinStatusResult(SimklPinStatus.Pending, Message: "SIMKL is not available right now. The code is checked again.")
                : new SimklPinStatusResult(SimklPinStatus.Failed, Message: "SIMKL refused the code. Connect SIMKL again.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var result = GetString(root, "result");
            var message = GetString(root, "message");
            var accessToken = GetString(root, "access_token");

            if (string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(accessToken)
                    ? new SimklPinStatusResult(SimklPinStatus.Failed, Message: "SIMKL did not return an access token.")
                    : new SimklPinStatusResult(SimklPinStatus.Authorized, accessToken);
            }

            if (message?.Contains("pending", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new SimklPinStatusResult(SimklPinStatus.Pending, Message: message);
            }

            if (message?.Contains("slow", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new SimklPinStatusResult(SimklPinStatus.SlowDown, Message: message);
            }

            return new SimklPinStatusResult(SimklPinStatus.Failed, Message: message ?? "SIMKL authorization failed.");
        }
        catch (JsonException)
        {
            return new SimklPinStatusResult(SimklPinStatus.Failed, Message: "SIMKL authorization response was not valid JSON.");
        }
    }

    public async Task<SimklSyncResult> SyncLibraryAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        if (!IsConfigured(settings))
        {
            return new SimklSyncResult(SimklSyncStatus.Disabled);
        }

        var state = await _stateStore.GetAsync(cancellationToken);
        var nowUtc = DateTimeOffset.UtcNow;
        var minimumCheckAge = TimeSpan.FromMinutes(Math.Max(0, settings.MinimumActivityCheckMinutes ?? _options.MinimumActivityCheckMinutes));
        if (!forceRefresh
            && minimumCheckAge > TimeSpan.Zero
            && state.LastCheckedUtc is { } lastCheckedUtc
            && nowUtc - lastCheckedUtc < minimumCheckAge)
        {
            return new SimklSyncResult(SimklSyncStatus.Throttled, state.LastActivitiesAllUtc);
        }

        var activitiesJson = await SendTextWithRetryAsync(HttpMethod.Post, "sync/activities", settings, cancellationToken);
        if (activitiesJson is null)
        {
            await _stateStore.SaveAsync(state with { LastCheckedUtc = nowUtc }, cancellationToken);
            return new SimklSyncResult(SimklSyncStatus.Failed, state.LastActivitiesAllUtc, "Could not fetch Simkl activities.");
        }

        var activitiesAllUtc = ExtractActivitiesAllUtc(activitiesJson);
        if (string.IsNullOrWhiteSpace(activitiesAllUtc))
        {
            await _stateStore.SaveAsync(state with { LastCheckedUtc = nowUtc }, cancellationToken);
            return new SimklSyncResult(SimklSyncStatus.Failed, state.LastActivitiesAllUtc, "Simkl activities response did not include an all timestamp.");
        }

        if (state.InitialSyncCompleted
            && string.Equals(state.LastActivitiesAllUtc, activitiesAllUtc, StringComparison.Ordinal)
            && !forceRefresh)
        {
            await _stateStore.SaveAsync(state with { LastCheckedUtc = nowUtc, LastActivitiesJson = activitiesJson }, cancellationToken);
            return new SimklSyncResult(SimklSyncStatus.Unchanged, activitiesAllUtc);
        }

        if (!state.InitialSyncCompleted || string.IsNullOrWhiteSpace(state.LastActivitiesAllUtc))
        {
            var initialSucceeded = await FetchInitialLibrariesSequentiallyAsync(settings, cancellationToken);
            if (!initialSucceeded)
            {
                await _stateStore.SaveAsync(state with { LastCheckedUtc = nowUtc }, cancellationToken);
                return new SimklSyncResult(SimklSyncStatus.Failed, state.LastActivitiesAllUtc, "Initial Simkl sync failed.");
            }

            await _stateStore.SaveAsync(
                new SimklSyncState(activitiesAllUtc, activitiesJson, InitialSyncCompleted: true, LastCheckedUtc: nowUtc),
                cancellationToken);
            return new SimklSyncResult(SimklSyncStatus.InitialSyncCompleted, activitiesAllUtc);
        }

        var deltaPath = $"sync/all-items/?date_from={Uri.EscapeDataString(state.LastActivitiesAllUtc)}";
        if (!await PullLibraryAsync(deltaPath, settings, cancellationToken))
        {
            await _stateStore.SaveAsync(state with { LastCheckedUtc = nowUtc }, cancellationToken);
            return new SimklSyncResult(SimklSyncStatus.Failed, state.LastActivitiesAllUtc, "Simkl delta sync failed.");
        }

        await _stateStore.SaveAsync(
            new SimklSyncState(activitiesAllUtc, activitiesJson, InitialSyncCompleted: true, LastCheckedUtc: nowUtc),
            cancellationToken);
        return new SimklSyncResult(SimklSyncStatus.DeltaSyncCompleted, activitiesAllUtc);
    }

    public Task<IReadOnlyList<SimklCalendarItem>> GetCalendarAsync(
        DateOnly start,
        DateOnly end,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
        => GetCalendarAsync(start, end, true, true, cancellationToken, forceRefresh);

    public async Task<IReadOnlyList<SimklCalendarItem>> GetCalendarAsync(
        DateOnly start,
        DateOnly end,
        bool includeSeries,
        bool includeMovies,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var items = new List<SimklCalendarItem>();
        await foreach (var batch in StreamCalendarAsync(start, end, includeSeries, includeMovies, forceRefresh, cancellationToken))
        {
            items.AddRange(batch);
        }
        return items;
    }

    public async IAsyncEnumerable<IReadOnlyList<SimklCalendarItem>> StreamCalendarAsync(
        DateOnly start,
        DateOnly end,
        bool includeSeries,
        bool includeMovies,
        bool forceRefresh = false,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!includeSeries && !includeMovies) yield break;
        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        if (!IsCalendarConfigured(settings))
        {
            yield break;
        }

        var feeds = CalendarPaths(start, end)
            .Where(feed => feed.Type == SimklCalendarItemType.Tv ? includeSeries : includeMovies)
            .ToArray();
        using var feedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = feeds.Select(feed => FetchCalendarFeedAsync(
            feed.Path, feed.Type, settings, start, end, feedCancellation.Token, forceRefresh)).ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<Exception>();
        var remaining = Enumerable.Range(0, feeds.Length).ToList();
        try
        {
            while (remaining.Count > 0)
            {
                // A slow TV feed must not hide completed movies. Keep current-before-archive
                // precedence within each media type so duplicate selection stays deterministic.
                var heads = remaining.GroupBy(index => feeds[index].Type).Select(group => group.First()).ToArray();
                var completed = await Task.WhenAny(heads.Select(index => pending[index])).WaitAsync(cancellationToken);
                var index = heads.First(index => ReferenceEquals(pending[index], completed));
                remaining.Remove(index);
                var result = await pending[index];
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Error is { } error)
                {
                    // Keep successful feeds available to streaming callers, but never report a partial calendar as complete.
                    failures.Add(error);
                    continue;
                }

                var batch = result.Items.Where(item => seen.Add(CalendarItemKey(item))).ToArray();
                if (batch.Length > 0) yield return batch;
            }
            if (failures.Count == 1) throw failures[0];
            if (failures.Count > 1) throw new AggregateException("One or more SIMKL calendar feeds failed.", failures);
        }
        finally
        {
            // Also release requests when a consumer stops enumerating after its first batch.
            // Observe cleanup faults without replacing the primary failure or caller cancellation.
            try { await feedCancellation.CancelAsync(); }
            catch (Exception) { RecordCleanupFailure(); }
            try { await Task.WhenAll(pending); }
            catch (Exception) { RecordCleanupFailure(); }
        }

        void RecordCleanupFailure() => _telemetry?.RecordDiagnostic("simkl.calendar.feed", details: new PerformanceDiagnosticDetails
        {
            Provider = "simkl", Stage = "calendar_cleanup", Outcome = "failed"
        });
    }

    private async Task<CalendarFeedResult> FetchCalendarFeedAsync(
        string path,
        SimklCalendarItemType type,
        SimklSourceSettings settings,
        DateOnly start,
        DateOnly end,
        CancellationToken cancellationToken,
        bool forceRefresh)
    {
        try
        {
            await _calendarFeedSlots.WaitAsync(cancellationToken);
            try
            {
                return new CalendarFeedResult(await GetCalendarFileAsync(path, type, settings, start, end, cancellationToken, forceRefresh), null);
            }
            finally
            {
                _calendarFeedSlots.Release();
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException or IOException or TimeoutException or OperationCanceledException)
        {
            return new CalendarFeedResult([], exception);
        }
    }

    private async Task<bool> FetchInitialLibrariesSequentiallyAsync(
        SimklSourceSettings settings,
        CancellationToken cancellationToken)
    {
        foreach (var path in new[] { "sync/shows", "sync/movies", "sync/anime" })
        {
            if (!await PullLibraryAsync(path, settings, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IReadOnlyList<SimklCalendarItem>> GetCalendarFileAsync(
        string path,
        SimklCalendarItemType type,
        SimklSourceSettings settings,
        DateOnly start,
        DateOnly end,
        CancellationToken cancellationToken,
        bool forceRefresh)
    {
        var uri = BuildCalendarUri(path, settings);
        var cacheKey = $"{type}:{uri.AbsoluteUri}";
        var feedCode = (path.Count(character => character == '/') == 1 ? "current_" : "archive_")
            + (type == SimklCalendarItemType.Tv ? "tv" : "movie");
        if (!forceRefresh && TryGetCachedCalendar(cacheKey, out var cached))
        {
            _telemetry?.RecordDiagnostic("simkl.calendar.feed", details: new PerformanceDiagnosticDetails
            {
                Provider = "simkl", Stage = "calendar_feed", Reason = feedCode, Outcome = "success", FromCache = true, Count = cached.Count
            });
            return FilterCalendar(cached, start, end);
        }

        var publication = BeginCalendarPublication(cacheKey, forceRefresh);
        var entered = false;
        try
        {
            if (!forceRefresh)
            {
                await publication.State.NormalGate.WaitAsync(cancellationToken);
                entered = true;
                if (TryGetCachedCalendar(cacheKey, out cached)) return FilterCalendar(cached, start, end);
            }
            var failures = new ProviderFailureCache(_failureCache, "simkl-calendar", uri, settings.ClientId.Trim());
            if (failures.Get(DateTimeOffset.UtcNow) is { } deferred)
            {
                RecordCalendarFailure(deferred);
                throw new ProviderRequestException("simkl", deferred);
            }
            var items = await StreamCalendarItemsAsync(uri, feedCode, type, cancellationToken, failures);

            lock (_calendarCacheLock)
            {
                if (publication.State.Generation == publication.Generation)
                {
                    SetCachedCalendar(cacheKey, items);
                    if (forceRefresh) publication.State.Generation++;
                }
            }
            return FilterCalendar(items, start, end);
        }
        finally
        {
            if (entered) publication.State.NormalGate.Release();
            lock (_calendarCacheLock)
            {
                if (--publication.State.References == 0)
                {
                    _calendarPublications.Remove(cacheKey);
                    publication.State.NormalGate.Dispose();
                }
            }
        }
    }

    private static IReadOnlyList<SimklCalendarItem> FilterCalendar(IReadOnlyList<SimklCalendarItem> items, DateOnly start, DateOnly end)
        => items.Where(item => CalendarItemDate(item) is var date && date >= start && date <= end).ToArray();

    private (CalendarPublicationState State, long Generation) BeginCalendarPublication(string key, bool forceRefresh)
    {
        lock (_calendarCacheLock)
        {
            if (!_calendarPublications.TryGetValue(key, out var state))
                _calendarPublications[key] = state = new CalendarPublicationState();
            state.References++;
            if (forceRefresh) state.Generation++;
            return (state, state.Generation);
        }
    }

    private async Task<IReadOnlyList<SimklCalendarItem>> StreamCalendarItemsAsync(
        Uri uri,
        string feedCode,
        SimklCalendarItemType type,
        CancellationToken cancellationToken,
        ProviderFailureCache failures)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(_options.RequestTimeoutSeconds, 5, 120));
        if (_httpClient.Timeout != Timeout.InfiniteTimeSpan && _httpClient.Timeout < timeout) timeout = _httpClient.Timeout;
        requestCancellation.CancelAfter(timeout);
        var started = Stopwatch.GetTimestamp();
        var stage = "calendar_headers";
        int? statusCode = null;
        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellation.Token);
            statusCode = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var failure = ProviderFailure.FromResponse(response, DateTimeOffset.UtcNow);
                failures.Remember(failure, DateTimeOffset.UtcNow);
                throw new ProviderRequestException("simkl", failure);
            }
            if (response.StatusCode == HttpStatusCode.NotFound && IsMonthFeed(uri))
            {
                // SIMKL keeps no file for a month that is long ago or that has no titles yet.
                RecordFeed("absent", 0);
                return [];
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException("SIMKL calendar feed returned an unsuccessful response.", null, response.StatusCode);
            }

            RecordFeed("success");
            stage = "calendar_body";
            started = Stopwatch.GetTimestamp();
            var items = new List<SimklCalendarItem>();
            await using var stream = await response.Content.ReadAsStreamAsync(requestCancellation.Token);
            await foreach (var rawItem in JsonSerializer.DeserializeAsyncEnumerable<SimklCalendarPayloadItem>(
                stream,
                JsonOptions,
                requestCancellation.Token))
            {
                if (rawItem is null || ToCalendarItem(type, rawItem) is not { } item)
                {
                    continue;
                }

                items.Add(item);
            }
            RecordFeed("success", items.Count);
            return items;
        }
        catch (JsonException)
        {
            RecordFeed("invalid_json");
            throw new InvalidDataException("SIMKL calendar feed did not contain valid calendar JSON.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            RecordFeed("timeout");
            throw new TimeoutException("SIMKL calendar feed timed out.");
        }
        catch (OperationCanceledException)
        {
            RecordFeed("canceled");
            throw;
        }
        catch (ProviderRequestException exception)
        {
            RecordFeed(exception.Failure.Reason);
            RecordCalendarFailure(exception.Failure);
            throw;
        }
        catch (HttpRequestException exception) when (exception is ProviderCircuitOpenException or ProviderRetryAfterException)
        {
            RecordFeed(exception is ProviderCircuitOpenException ? "circuit_open" : "retry_after");
            var failure = ProviderFailure.FromException(exception);
            if (failure.StatusCode is 401 or 403)
            {
                failures.Remember(failure, DateTimeOffset.UtcNow);
                RecordCalendarFailure(failure);
                throw new ProviderRequestException("simkl", failure);
            }
            throw;
        }
        catch (HttpRequestException)
        {
            RecordFeed("http_error");
            throw new HttpRequestException("SIMKL calendar feed request failed.", null,
                statusCode is { } value ? (HttpStatusCode)value : null);
        }
        catch (IOException)
        {
            RecordFeed("io_error");
            throw new IOException("SIMKL calendar feed could not be read.");
        }

        void RecordFeed(string outcome, int? count = null)
            => _telemetry?.RecordDiagnostic("simkl.calendar.feed", details: new PerformanceDiagnosticDetails
            {
                Provider = "simkl", Stage = stage, Reason = feedCode, Outcome = outcome,
                StatusCode = statusCode, Count = count, DurationMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
    }

    private void RecordCalendarFailure(ProviderFailure failure)
        => _telemetry?.RecordDiagnostic("provider.outcome", _telemetry.CaptureDiagnosticContext(), new()
        {
            Provider = "simkl", Stage = "calendar_feed", Outcome = "failed", Reason = failure.Reason,
            StatusCode = failure.StatusCode, RetryAtUtc = failure.RetryAtUtc, FromCache = failure.IsLocal
        });

    private bool TryGetCachedCalendar(string cacheKey, out IReadOnlyList<SimklCalendarItem> items)
    {
        lock (_calendarCacheLock)
        {
            if (!_calendarCache.TryGetValue(cacheKey, out var node))
            {
                items = [];
                return false;
            }

            if (node.Value.ExpiresUtc <= DateTimeOffset.UtcNow)
            {
                _calendarCache.Remove(cacheKey);
                _calendarCacheLru.Remove(node);
                items = [];
                return false;
            }

            _calendarCacheLru.Remove(node);
            _calendarCacheLru.AddFirst(node);
            items = node.Value.Items;
            return true;
        }
    }

    private void SetCachedCalendar(string cacheKey, IReadOnlyList<SimklCalendarItem> items)
    {
        lock (_calendarCacheLock)
        {
            if (_calendarCache.Remove(cacheKey, out var existing))
            {
                _calendarCacheLru.Remove(existing);
            }

            var entry = new CalendarCacheEntry(cacheKey, items, DateTimeOffset.UtcNow + CalendarCacheDuration);
            var node = _calendarCacheLru.AddFirst(entry);
            _calendarCache[cacheKey] = node;

            while (_calendarCache.Count > MaxCalendarCacheEntries && _calendarCacheLru.Last is { } oldest)
            {
                _calendarCache.Remove(oldest.Value.Key);
                _calendarCacheLru.RemoveLast();
            }
        }
    }

    internal int CalendarCacheEntryCount
    {
        get
        {
            lock (_calendarCacheLock)
            {
                return _calendarCache.Count;
            }
        }
    }

    private IEnumerable<(string Path, SimklCalendarItemType Type)> CalendarPaths(DateOnly start, DateOnly end)
    {
        yield return ("calendar/tv.json", SimklCalendarItemType.Tv);
        yield return ("calendar/movie_release.json", SimklCalendarItemType.MovieRelease);

        var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
        if (start >= todayUtc.AddDays(-1) && end <= todayUtc.AddDays(33))
        {
            yield break;
        }

        var cursor = new DateOnly(start.Year, start.Month, 1);
        var lastMonth = new DateOnly(end.Year, end.Month, 1);
        while (cursor <= lastMonth)
        {
            yield return ($"calendar/{cursor.Year.ToString(CultureInfo.InvariantCulture)}/{cursor.Month.ToString(CultureInfo.InvariantCulture)}/tv.json", SimklCalendarItemType.Tv);
            yield return ($"calendar/{cursor.Year.ToString(CultureInfo.InvariantCulture)}/{cursor.Month.ToString(CultureInfo.InvariantCulture)}/movie_release.json", SimklCalendarItemType.MovieRelease);
            cursor = cursor.AddMonths(1);
        }
    }

    // calendar/2026/12/tv.json, not calendar/tv.json
    private static bool IsMonthFeed(Uri uri)
        => uri.Segments.Length > 3 && int.TryParse(uri.Segments[^3].TrimEnd('/'), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private Uri BuildCalendarUri(string path, SimklSourceSettings settings)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_options.CalendarBaseUrl)
            ? "https://data.simkl.in/"
            : _options.CalendarBaseUrl.Trim();
        if (!baseUrl.EndsWith("/", StringComparison.Ordinal))
        {
            baseUrl += "/";
        }

        var uri = new Uri(new Uri(baseUrl), path);
        var query = string.Join(
            "&",
            $"client_id={Uri.EscapeDataString(settings.ClientId.Trim())}",
            $"app-name={Uri.EscapeDataString(AppParameter(_options.AppName, "premiere-calendar"))}",
            $"app-version={Uri.EscapeDataString(AppParameter(_options.AppVersion, "1.0"))}");
        return new Uri($"{uri}?{query}");
    }

    private static SimklCalendarItem? ToCalendarItem(SimklCalendarItemType type, SimklCalendarPayloadItem item)
    {
        if (!TryParseCalendarDate(item.Date, item.ReleaseDate, out var date))
        {
            return null;
        }

        return new SimklCalendarItem(
            type,
            item.Title,
            date,
            TryParseDateOnly(item.ReleaseDate),
            NormalizeSimklUrl(item.Url),
            new SimklCalendarIds(
                JsonElementToInt(item.Ids?.SimklId),
                JsonElementToString(item.Ids?.Tmdb),
                JsonElementToString(item.Ids?.Imdb),
                JsonElementToString(item.Ids?.Tvdb)),
            new SimklCalendarRatings(ToRating(item.Ratings?.Imdb)),
            item.Episode is null
                ? null
                : new SimklCalendarEpisode(
                    JsonElementToInt(item.Episode.Season),
                    JsonElementToInt(item.Episode.Episode),
                    NormalizeSimklUrl(item.Episode.Url)));
    }

    private static SimklRating? ToRating(SimklPayloadRating? rating)
    {
        if (rating is null)
        {
            return null;
        }

        var value = JsonElementToDouble(rating.Rating);
        var votes = JsonElementToInt(rating.Votes);
        return value is null && votes is null ? null : new SimklRating(value, votes);
    }

    private static bool TryParseCalendarDate(string? value, string? fallbackDate, out DateTimeOffset date)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date))
        {
            return true;
        }

        var releaseDate = TryParseDateOnly(fallbackDate);
        if (releaseDate is { } parsed)
        {
            date = new DateTimeOffset(parsed.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            return true;
        }

        date = default;
        return false;
    }

    private static DateOnly? TryParseDateOnly(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : null;
    }

    private static DateOnly CalendarItemDate(SimklCalendarItem item)
    {
        return DateOnly.FromDateTime(item.Date.DateTime);
    }

    private static string CalendarItemKey(SimklCalendarItem item)
    {
        var date = CalendarItemDate(item);
        return $"{item.Type}:{date:yyyyMMdd}:{item.Ids.SimklId}:{item.Ids.Tmdb}:{item.Ids.Imdb}:{item.Episode?.Season}:{item.Episode?.Episode}:{item.Title}";
    }

    // The address becomes a link on the Settings page, so only SIMKL itself can be opened from it.
    private static string SimklPinPage(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && (url.Host.Equals("simkl.com", StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith(".simkl.com", StringComparison.OrdinalIgnoreCase))
            ? url.AbsoluteUri
            : "https://simkl.com/pin/";

    private static string? NormalizeSimklUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            return absolute.ToString();
        }

        return trimmed.StartsWith("/", StringComparison.Ordinal)
            ? $"https://simkl.com{trimmed}"
            : null;
    }

    private static string AppParameter(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static string? JsonElementToString(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return element.Value.ValueKind == JsonValueKind.String
            ? element.Value.GetString()
            : element.Value.GetRawText();
    }

    private static int? JsonElementToInt(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return element.Value.ValueKind switch
        {
            JsonValueKind.Number when element.Value.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(element.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
    }

    private static double? JsonElementToDouble(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return element.Value.ValueKind switch
        {
            JsonValueKind.Number when element.Value.TryGetDouble(out var value) => value,
            JsonValueKind.String when double.TryParse(element.Value.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
    }

    /// <summary>The answer, or no text and whether asking again later can help.</summary>
    private async Task<(string? Text, bool IsTemporary)> SendPublicTextAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode
                ? (await response.Content.ReadAsStringAsync(cancellationToken), false)
                : (null, IsTemporary(response.StatusCode));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (null, true); }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex) { return (null, ex.StatusCode is not { } status || IsTemporary(status)); }

        static bool IsTemporary(HttpStatusCode status) => (int)status is 408 or 429 or >= 500;
    }

    /// <summary>
    /// Pulls a whole library (<c>sync/shows|movies|anime</c> or the all-items delta). Only success matters, so the body is
    /// drained instead of buffered as a string, and the request raises the decoded size limit because a large library
    /// can legitimately exceed the 16 MiB default.
    /// </summary>
    private async Task<bool> PullLibraryAsync(string path, SimklSourceSettings settings, CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, path, settings);
        request.Options.Set(ProviderRequestOptions.MaxResponseBytes, ProviderResponseLimits.LibraryPullMaxBytes);
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;
            await response.Content.CopyToAsync(Stream.Null, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return false; }
    }

    private static HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, string path, SimklSourceSettings settings)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AccessToken.Trim());
        request.Headers.Add("simkl-api-key", settings.ClientId.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<string?> SendTextWithRetryAsync(
        HttpMethod method,
        string path,
        SimklSourceSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(method, path, settings);
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancellationToken) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return null; }
    }

    private static string? GetString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int GetInt32(JsonElement root, string propertyName, int fallback)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
            _ => fallback
        };
    }

    private async ValueTask<SimklSourceSettings> GetEffectiveSettingsAsync(CancellationToken cancellationToken)
    {
        return _settingsStore is null
            ? new SimklSourceSettings
            {
                Enabled = _options.Enabled,
                ClientId = _options.ClientId ?? "",
                ClientSecret = _options.ClientSecret ?? "",
                AccessToken = _options.AccessToken ?? "",
                MinimumActivityCheckMinutes = _options.MinimumActivityCheckMinutes
            }
            : (await _settingsStore.GetAsync(cancellationToken)).Sources.Simkl;
    }

    private static bool IsConfigured(SimklSourceSettings settings)
    {
        return settings.Enabled
            && !string.IsNullOrWhiteSpace(settings.ClientId)
            && !string.IsNullOrWhiteSpace(settings.AccessToken);
    }

    private static bool IsCalendarConfigured(SimklSourceSettings settings)
    {
        return settings.Enabled && !string.IsNullOrWhiteSpace(settings.ClientId);
    }

    private static string? ExtractActivitiesAllUtc(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("all", out var all)
                && all.ValueKind == JsonValueKind.String
                    ? all.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TimeSpan? RetryAfterDelay(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta < ProviderFailure.MaximumPause ? delta : ProviderFailure.MaximumPause;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            return delay > ProviderFailure.MaximumPause ? ProviderFailure.MaximumPause : delay > TimeSpan.Zero ? delay : null;
        }

        return null;
    }

    private sealed record SimklCalendarPayloadItem
    {
        public string? Title { get; init; }
        public string? Date { get; init; }

        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; init; }

        public string? Url { get; init; }
        public SimklPayloadIds? Ids { get; init; }
        public SimklPayloadRatings? Ratings { get; init; }
        public SimklPayloadEpisode? Episode { get; init; }
    }

    private sealed record SimklPayloadIds
    {
        [JsonPropertyName("simkl_id")]
        public JsonElement? SimklId { get; init; }

        public JsonElement? Tmdb { get; init; }
        public JsonElement? Imdb { get; init; }
        public JsonElement? Tvdb { get; init; }
    }

    private sealed record SimklPayloadRatings
    {
        public SimklPayloadRating? Imdb { get; init; }
    }

    private sealed record SimklPayloadRating
    {
        public JsonElement? Rating { get; init; }
        public JsonElement? Votes { get; init; }
    }

    private sealed record SimklPayloadEpisode
    {
        public JsonElement? Season { get; init; }
        public JsonElement? Episode { get; init; }
        public string? Url { get; init; }
    }

    private sealed record CalendarCacheEntry(
        string Key,
        IReadOnlyList<SimklCalendarItem> Items,
        DateTimeOffset ExpiresUtc);

    private sealed class CalendarPublicationState
    {
        public SemaphoreSlim NormalGate { get; } = new(1, 1);
        public long Generation;
        public int References;
    }

    private sealed record CalendarFeedResult(IReadOnlyList<SimklCalendarItem> Items, Exception? Error);
}
