using System.Diagnostics;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class CurrentWeekCalendarWarmupRunner
{
    private readonly IPremiereService _premiereService;
    private readonly ICalendarFilterUsageStore _usageStore;
    private readonly CalendarLoadCoordinator _loadCoordinator;
    private readonly CalendarWarmupOptions _options;
    private readonly CalendarCacheOptions _cacheOptions;
    private readonly ICalendarCacheMaintenance? _cacheMaintenance;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CurrentWeekCalendarWarmupRunner> _logger;
    private readonly IPremiereLoadPipeline? _loadPipeline;
    private readonly CalendarWarmupAttempts _attempts;

    public CurrentWeekCalendarWarmupRunner(
        IPremiereService premiereService,
        ICalendarFilterUsageStore usageStore,
        CalendarLoadCoordinator loadCoordinator,
        IOptions<CalendarWarmupOptions> options,
        TimeProvider timeProvider,
        ILogger<CurrentWeekCalendarWarmupRunner> logger,
        IOptions<CalendarCacheOptions>? cacheOptions = null,
        ICalendarCacheMaintenance? cacheMaintenance = null,
        IPremiereLoadPipeline? loadPipeline = null,
        CalendarWarmupAttempts? attempts = null)
    {
        _premiereService = premiereService;
        _usageStore = usageStore;
        _loadCoordinator = loadCoordinator;
        _options = options.Value;
        _cacheOptions = cacheOptions?.Value ?? new CalendarCacheOptions();
        _cacheMaintenance = cacheMaintenance;
        _timeProvider = timeProvider;
        _logger = logger;
        _loadPipeline = loadPipeline;
        _attempts = attempts ?? new CalendarWarmupAttempts();
    }

    public async Task RunOnceAsync(
        CancellationToken cancellationToken,
        ProviderWorkResumeState? resumeState = null)
    {
        await RunOnceWithResultAsync(cancellationToken, resumeState);
    }

    public async Task<CalendarWarmupRunResult> RunOnceWithResultAsync(
        CancellationToken cancellationToken,
        ProviderWorkResumeState? resumeState = null)
    {
        if (!_options.Enabled)
        {
            return new CalendarWarmupRunResult(Skipped: true, WarmedProfiles: 0, FailedProfiles: 0);
        }

        using var loadLease = await _loadCoordinator.TryBeginBackgroundLoadAsync(
            _options.SkipWhenForegroundLoadActive,
            cancellationToken);
        if (loadLease is null)
        {
            _logger.LogDebug("Skipping current-week calendar warmup because another calendar load is active.");
            return new CalendarWarmupRunResult(Skipped: true, WarmedProfiles: 0, FailedProfiles: 0);
        }

        try
        {
            return await WarmProfilesAsync(loadLease.Token, resumeState);
        }
        catch (OperationCanceledException) when (loadLease.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Somebody opened the calendar. That is no failure of this job; the next wake continues.
            return new CalendarWarmupRunResult(Skipped: true, WarmedProfiles: 0, FailedProfiles: 0);
        }
    }

    private async Task<CalendarWarmupRunResult> WarmProfilesAsync(CancellationToken runToken, ProviderWorkResumeState? resumeState)
    {
        var cycleBudget = TimeSpan.FromSeconds(Math.Max(1, _options.CycleBudgetSeconds));
        var cycleStartedAt = Stopwatch.GetTimestamp();
        var nowUtc = _timeProvider.GetUtcNow();
        var today = CurrentLocalDate(nowUtc);
        var windows = BuildWarmupWindows(today);
        var retention = TimeSpan.FromDays(Math.Max(1, _options.CleanupRetentionDays));
        var topProfiles = await _usageStore.GetTopProfilesAsync(
            Math.Max(0, _options.TopFilterProfileCount),
            nowUtc,
            retention,
            runToken);

        var profiles = new List<WarmupProfile>();
        foreach (var defaultProfile in DefaultProfiles())
        {
            var storedProfile = await _usageStore.GetProfileAsync(defaultProfile.ProfileKey, runToken);
            profiles.Add(defaultProfile with { LastWarmedUtc = storedProfile?.LastWarmedUtc });
        }

        profiles.AddRange(topProfiles.Select(profile => new WarmupProfile(
            profile.ProfileKey,
            profile.PageMode,
            profile.Filters,
            profile.LastWarmedUtc,
            IsDefault: false)));

        var maximumProfiles = Math.Max(1, _options.MaximumProfilesPerWake);
        var maximumRemoteWindows = Math.Max(1, _options.MaximumRemoteWindowsPerWake);
        var minimumRefreshAge = TimeSpan.FromMinutes(Math.Max(1, _options.MinimumRemoteRefreshMinutes));
        var warmedProfiles = 0;
        var failedProfiles = 0;
        var remoteWindowsStarted = 0;

        foreach (var profile in profiles
            .GroupBy(profile => profile.ProfileKey, StringComparer.Ordinal)
            .Select(group => group.First()))
        {
            runToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(cycleStartedAt) >= cycleBudget)
            {
                _logger.LogDebug(
                    "Stopping current-week calendar warmup because the configured {BudgetSeconds}s cycle budget was reached.",
                    _options.CycleBudgetSeconds);
                break;
            }

            if (warmedProfiles >= maximumProfiles)
            {
                break;
            }

            if (profile.LastWarmedUtc is { } lastWarmed
                && nowUtc - lastWarmed < minimumRefreshAge)
            {
                continue;
            }

            var totalItemCount = 0;
            var failures = new List<string>();
            CalendarFilters? lastFilters = null;
            var completedAllWindows = true;
            var windowsStartedBefore = remoteWindowsStarted;

            foreach (var window in windows)
            {
                if (Stopwatch.GetElapsedTime(cycleStartedAt) >= cycleBudget)
                {
                    failures.Add($"cycle budget exceeded after {Math.Max(1, _options.CycleBudgetSeconds)}s");
                    completedAllWindows = false;
                    break;
                }

                var filters = RehydrateFilters(profile.Filters, profile.PageMode, window.Start, window.PriorityDate);
                lastFilters = filters;
                var state = await GetWindowStateAsync(window, filters, nowUtc, minimumRefreshAge, runToken);
                if (state == WarmupWindowState.Fresh)
                {
                    // Another load may have done the work, so the failures before it no longer count.
                    _attempts.Record(profile.ProfileKey, window, nowUtc, completed: true);
                    continue;
                }

                if (state == WarmupWindowState.RecentlyIncomplete || _attempts.MustWait(profile.ProfileKey, window, nowUtc, minimumRefreshAge))
                {
                    // A source that keeps failing must not use up every wake; the later windows get their turn first.
                    completedAllWindows = false;
                    continue;
                }

                if (remoteWindowsStarted >= maximumRemoteWindows)
                {
                    completedAllWindows = false;
                    _logger.LogDebug(
                        "Stopping current-week calendar warmup because the configured {MaximumRemoteWindowsPerWake} missing/stale window limit was reached.",
                        _options.MaximumRemoteWindowsPerWake);
                    break;
                }

                remoteWindowsStarted++;
                var failuresBefore = failures.Count;
                var windowBudget = TimeSpan.FromSeconds(Math.Max(1, _options.WindowBudgetSeconds));
                using var windowTimeout = new CancellationTokenSource(windowBudget);
                using var windowCancellation = CancellationTokenSource.CreateLinkedTokenSource(runToken, windowTimeout.Token);
                try
                {
                    var (items, incomplete) = await LoadWindowAsync(window, filters, windowCancellation.Token, resumeState);
                    totalItemCount += items.Count;
                    if (incomplete is not null)
                    {
                        // A preempted load ends incomplete; that says nothing about the sources.
                        runToken.ThrowIfCancellationRequested();
                        _logger.LogInformation(
                            "Calendar warmup is incomplete for profile {ProfileKey} and window {StartDate} through {EndDate}: {Reason}.",
                            profile.ProfileKey,
                            window.Start,
                            window.End,
                            incomplete);
                        failures.Add($"{window.Start:yyyy-MM-dd}-{window.End:yyyy-MM-dd}: {incomplete}");
                    }
                }
                catch (OperationCanceledException) when (runToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (windowTimeout.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Calendar warmup timed out for profile {ProfileKey} and window {StartDate} through {EndDate} after {TimeoutSeconds}s.",
                        profile.ProfileKey,
                        window.Start,
                        window.End,
                        _options.WindowBudgetSeconds);
                    failures.Add($"{window.Start:yyyy-MM-dd}-{window.End:yyyy-MM-dd}: timeout after {Math.Max(1, _options.WindowBudgetSeconds)}s");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Calendar warmup failed for profile {ProfileKey} and window {StartDate} through {EndDate}.",
                        profile.ProfileKey,
                        window.Start,
                        window.End);
                    failures.Add($"{window.Start:yyyy-MM-dd}-{window.End:yyyy-MM-dd}: {ex.Message}");
                }

                _attempts.Record(profile.ProfileKey, window, nowUtc, completed: failures.Count == failuresBefore);
            }

            var trackingFilters = lastFilters ?? RehydrateFilters(profile.Filters, profile.PageMode, today, today);
            if (completedAllWindows && failures.Count == 0)
            {
                await _usageStore.MarkWarmedAsync(
                    profile.ProfileKey,
                    profile.PageMode,
                    trackingFilters,
                    profile.IsDefault,
                    totalItemCount,
                    nowUtc,
                    runToken);
            }

            if (failures.Count > 0)
            {
                failedProfiles++;
                await _usageStore.MarkWarmFailedAsync(
                    profile.ProfileKey,
                    profile.PageMode,
                    trackingFilters,
                    profile.IsDefault,
                    string.Join("; ", failures),
                    nowUtc,
                    runToken);
            }

            // A profile that only waits for its next turn does not take the place of a profile that has work.
            if (completedAllWindows || failures.Count > 0 || remoteWindowsStarted > windowsStartedBefore) warmedProfiles++;
        }

        return new CalendarWarmupRunResult(Skipped: false, warmedProfiles, failedProfiles);
    }

    private async Task<(IReadOnlyList<PremiereItem> Items, string? Incomplete)> LoadWindowAsync(
        CalendarWarmupWindow window,
        CalendarFilters filters,
        CancellationToken cancellationToken,
        ProviderWorkResumeState? resumeState)
    {
        if (_loadPipeline is null)
        {
            return (await _premiereService.GetPremieresAsync(
                window.Start,
                window.End,
                cancellationToken,
                forceRefresh: !_options.StaleOnlyRemoteRefresh,
                filters: filters), null);
        }

        PremiereLoadProgress? final = null;
        // Warmup windows have independent cache keys. Preserve only the scheduler's
        // cache publication guard; source checkpoints from one window cannot resume another.
        var windowResumeState = resumeState is null
            ? null
            : new ProviderWorkResumeState(
                new Dictionary<string, IReadOnlyList<PremiereItem>>(StringComparer.Ordinal),
                LatestProgress: null)
            {
                PublishCacheAsync = resumeState.PublishCacheAsync
            };
        await foreach (var progress in _loadPipeline.StreamCoreAsync(
                           window.Start,
                           window.End,
                           !_options.StaleOnlyRemoteRefresh,
                           filters,
                           windowResumeState,
                           cancellationToken).WithCancellation(cancellationToken))
        {
            if (progress.IsFinal) final = progress;
        }

        if (final is null) return ([], "the load ended without a final result");
        if (!final.HasSourceErrors)
        {
            // When every source fails, the load answers with the old saved week and without source errors.
            return (final.Items, final.IsStaleCache ? "only an older saved result was available" : null);
        }

        return (final.Items, final.FailedSourceNames.Count > 0
            ? $"not every source answered ({string.Join(", ", final.FailedSourceNames)})"
            : "not every source answered");
    }

    private enum WarmupWindowState { Fresh, RecentlyIncomplete, Due }

    private async Task<WarmupWindowState> GetWindowStateAsync(
        CalendarWarmupWindow window,
        CalendarFilters filters,
        DateTimeOffset nowUtc,
        TimeSpan minimumRefreshAge,
        CancellationToken cancellationToken)
    {
        if (_cacheMaintenance is null)
        {
            return WarmupWindowState.Due;
        }

        var criteria = PremiereDiscoveryCriteria.FromFilters(filters);
        var cacheKeys = ShouldUseSharedMediaCache(criteria)
            ? new[]
            {
                PremiereDiscoveryCriteria.FromFilters(FiltersForPageMode(filters, CalendarPageMode.Series)).CacheKey(),
                PremiereDiscoveryCriteria.FromFilters(FiltersForPageMode(filters, CalendarPageMode.Movies)).CacheKey()
            }
            : [criteria.CacheKey()];

        var state = WarmupWindowState.Fresh;
        foreach (var cacheKey in cacheKeys)
        {
            var metadata = await _cacheMaintenance.GetWeekMetadataAsync(
                window.Start,
                window.End,
                cacheKey,
                cancellationToken);
            if (metadata is null || nowUtc - metadata.CachedAtUtc > TimeSpan.FromHours(Math.Max(1, _cacheOptions.WeekCacheHours)))
            {
                return WarmupWindowState.Due;
            }

            if (metadata.Completeness != CalendarCacheCompleteness.Complete)
            {
                if (nowUtc - metadata.CachedAtUtc >= minimumRefreshAge) return WarmupWindowState.Due;
                state = WarmupWindowState.RecentlyIncomplete;
            }
        }

        return state;
    }

    public static IReadOnlyList<CalendarWarmupWindow> BuildWarmupWindows(DateOnly today)
    {
        var windows = new List<CalendarWarmupWindow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var weekStart = CalendarFilters.StartOfWeek(today);
        var weekEnd = weekStart.AddDays(6);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);

        AddSpan(today, today);
        AddSpan(today.AddDays(1), today.AddDays(1));
        AddSpan(today.AddDays(-1), today.AddDays(-1));
        AddSpan(today.AddDays(1), weekEnd);
        AddSpan(weekEnd.AddDays(1), monthEnd);
        AddSpan(monthStart, weekStart.AddDays(-1));
        AddMonth(1);

        return windows;

        void AddMonth(int offset)
        {
            var target = monthStart.AddMonths(offset);
            AddSpan(target, target.AddMonths(1).AddDays(-1));
        }

        void AddSpan(DateOnly start, DateOnly end)
        {
            start = Max(start, monthStart);
            end = Min(end, monthStart.AddMonths(2).AddDays(-1));
            if (end < start)
            {
                return;
            }

            for (var currentWeekStart = CalendarFilters.StartOfWeek(start);
                 currentWeekStart <= end;
                 currentWeekStart = currentWeekStart.AddDays(7))
            {
                var currentWeekEnd = currentWeekStart.AddDays(6);
                var priorityStart = Max(start, currentWeekStart);
                var priorityEnd = Min(end, currentWeekEnd);
                AddWindowWithPriority(currentWeekStart, currentWeekEnd, PriorityDateForWindow(today, priorityStart, priorityEnd));
            }
        }

        void AddWindowWithPriority(DateOnly start, DateOnly end, DateOnly priorityDate)
        {
            if (end < start)
            {
                return;
            }

            var key = $"{start:yyyyMMdd}:{end:yyyyMMdd}";
            if (!seen.Add(key))
            {
                return;
            }

            windows.Add(new CalendarWarmupWindow(start, end, priorityDate));
        }
    }

    public sealed record CalendarWarmupRunResult(bool Skipped, int WarmedProfiles, int FailedProfiles);

    private static DateOnly Max(DateOnly left, DateOnly right)
    {
        return left >= right ? left : right;
    }

    private static DateOnly Min(DateOnly left, DateOnly right)
    {
        return left <= right ? left : right;
    }

    private DateOnly CurrentLocalDate(DateTimeOffset nowUtc)
    {
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, _timeProvider.LocalTimeZone);
        return DateOnly.FromDateTime(localNow.DateTime);
    }

    private static CalendarFilters RehydrateFilters(
        CalendarFilters template,
        CalendarPageMode pageMode,
        DateOnly rangeStart,
        DateOnly priorityDate)
    {
        var filters = CalendarFilterState.Clone(template);
        filters.WeekStart = rangeStart;
        filters.PriorityDate = priorityDate;
        CalendarFilterState.ApplyPageMode(filters, pageMode);
        CalendarFilterState.NormalizeForCalendar(filters);
        return filters;
    }

    private static DateOnly PriorityDateForWindow(DateOnly today, DateOnly start, DateOnly end)
    {
        if (today < start)
        {
            return start;
        }

        return today > end ? end : today;
    }

    internal static bool ShouldUseSharedMediaCache(PremiereDiscoveryCriteria criteria)
    {
        return criteria.IncludeSeries && criteria.IncludeMovies;
    }

    internal static CalendarFilters FiltersForPageMode(CalendarFilters? filters, CalendarPageMode pageMode)
    {
        var pageFilters = filters is null
            ? CalendarFilters.CreateDefault()
            : CalendarFilterState.Clone(filters);
        pageFilters.WeekStart = filters?.WeekStart ?? pageFilters.WeekStart;
        CalendarFilterState.ApplyPageMode(pageFilters, pageMode);
        CalendarFilterState.Normalize(pageFilters);
        return pageFilters;
    }

    private static IReadOnlyList<WarmupProfile> DefaultProfiles()
    {
        return
        [
            new WarmupProfile(
                "default:series",
                CalendarPageMode.Series,
                DefaultProfileFilters(CalendarPageMode.Series),
                LastWarmedUtc: null,
                IsDefault: true),
            new WarmupProfile(
                "default:movies",
                CalendarPageMode.Movies,
                DefaultProfileFilters(CalendarPageMode.Movies),
                LastWarmedUtc: null,
                IsDefault: true)
        ];
    }

    private static CalendarFilters DefaultProfileFilters(CalendarPageMode pageMode)
    {
        var filters = CalendarFilters.CreateDefault();
        CalendarFilterState.ApplyPageMode(filters, pageMode);
        return filters;
    }

    private sealed record WarmupProfile(
        string ProfileKey,
        CalendarPageMode PageMode,
        CalendarFilters Filters,
        DateTimeOffset? LastWarmedUtc,
        bool IsDefault);
}

public sealed record CalendarWarmupWindow(
    DateOnly Start,
    DateOnly End,
    DateOnly PriorityDate);
