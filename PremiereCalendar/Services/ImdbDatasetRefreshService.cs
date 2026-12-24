using Microsoft.Extensions.Options;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class ImdbDatasetRefreshService : BackgroundService
{
    private readonly IImdbDatasetImporter _importer;
    private readonly IImdbRatingsStore _ratingsStore;
    private readonly IOptionsMonitor<ImdbDatasetOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ImdbDatasetRefreshService> _logger;
    private readonly BackgroundJobTimelineService? _timeline;
    private readonly IProviderWorkScheduler? _workScheduler;
    private readonly DatabaseRecoveryState? _databaseState;

    public ImdbDatasetRefreshService(
        IImdbDatasetImporter importer,
        IImdbRatingsStore ratingsStore,
        IOptionsMonitor<ImdbDatasetOptions> options,
        TimeProvider timeProvider,
        ILogger<ImdbDatasetRefreshService> logger,
        BackgroundJobTimelineService? timeline = null,
        IProviderWorkScheduler? workScheduler = null,
        DatabaseRecoveryState? databaseState = null)
    {
        _importer = importer;
        _ratingsStore = ratingsStore;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _timeline = timeline;
        _workScheduler = workScheduler;
        _databaseState = databaseState;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.CurrentValue.Enabled)
        {
            return;
        }

        try
        {
            if (_options.CurrentValue.RefreshOnStartup)
            {
                var delay = TimeSpan.FromSeconds(Math.Max(0, _options.CurrentValue.StartupDelaySeconds));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, stoppingToken);
                }

                await QueueOrImportAsync(stoppingToken);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(await NextDelayAsync(stoppingToken), _timeProvider, stoppingToken);
                await QueueOrImportAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Until the last import is one interval old, so that a restart does not add a whole interval.
    private async Task<TimeSpan> NextDelayAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromHours(Math.Max(1, _options.CurrentValue.RefreshIntervalHours));
        var minimum = TimeSpan.FromHours(1);
        try
        {
            var state = await _ratingsStore.GetStateAsync(cancellationToken);
            if (state.LastImportedUtc is not { } lastImported)
            {
                // Nothing was imported yet: the first import failed or still runs, or it was never asked for.
                return _options.CurrentValue.RefreshOnStartup || !string.IsNullOrWhiteSpace(state.LastError) ? minimum : interval;
            }

            var remaining = lastImported + interval - _timeProvider.GetUtcNow();
            // Overdue means that the last try failed or still runs.
            return remaining <= TimeSpan.Zero ? minimum : remaining > interval ? interval : remaining;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the last IMDb import time.");
            return minimum;
        }
    }

    private async Task QueueOrImportAsync(CancellationToken cancellationToken)
    {
        if (_databaseState is not null) await _databaseState.WaitUntilHealthyAsync(cancellationToken);
        if (_workScheduler is null)
        {
            try { await ImportIfDueAsync(cancellationToken); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { /* Recorded; the next wake tries again. */ }
            return;
        }

        var delay = TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                await _workScheduler.EnqueueAsync(new ProviderWorkRequest(
                    ProviderWorkKind.ImdbDatasetRefresh, "imdb-dataset-refresh", ProviderWorkPriority.Maintenance,
                    "{}"), cancellationToken);
                return;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // An error that escapes a background service stops the app.
                if (DatabaseConnectionFactory.IsTransient(exception))
                    _logger.LogWarning(exception, "IMDb refresh scheduling will retry after temporary database unavailability.");
                else
                    _logger.LogError(exception, "IMDb refresh scheduling failed and will try again.");
                await Task.Delay(delay, _timeProvider, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }

    internal async Task ImportIfDueAsync(CancellationToken cancellationToken)
    {
        var startedUtc = _timeProvider.GetUtcNow();
        var startedTimestamp = _timeProvider.GetTimestamp();
        try
        {
            var state = await _ratingsStore.GetStateAsync(cancellationToken);
            var interval = TimeSpan.FromHours(Math.Max(1, _options.CurrentValue.RefreshIntervalHours));
            if (state.LastImportedUtc is { } lastImported
                && _timeProvider.GetUtcNow() - lastImported is var age
                // A time in the future means the clock moved back: import again.
                && age >= TimeSpan.Zero && age < interval)
            {
                await RecordTimelineAsync(
                    BackgroundJobStatus.Skipped,
                    "IMDb ratings import is still fresh.",
                    _timeProvider.GetUtcNow(),
                    null,
                    cancellationToken);
                return;
            }

            await RecordTimelineAsync(
                BackgroundJobStatus.Started,
                "Started IMDb ratings import.",
                startedUtc,
                null,
                cancellationToken);
            await _importer.ImportRatingsAsync(cancellationToken);
            await RecordTimelineAsync(
                BackgroundJobStatus.Succeeded,
                "Finished IMDb ratings import.",
                _timeProvider.GetUtcNow(),
                _timeProvider.GetElapsedTime(startedTimestamp),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IMDb ratings refresh failed.");
            await RecordTimelineAsync(
                BackgroundJobStatus.Failed,
                ex.Message,
                _timeProvider.GetUtcNow(),
                _timeProvider.GetElapsedTime(startedTimestamp),
                CancellationToken.None);
            // The work queue must see the failure, or it shows the job as completed.
            throw;
        }
    }

    private async Task RecordTimelineAsync(
        BackgroundJobStatus status,
        string message,
        DateTimeOffset occurredUtc,
        TimeSpan? duration,
        CancellationToken cancellationToken)
    {
        if (_timeline is null)
        {
            return;
        }

        try
        {
            await _timeline.RecordAsync("IMDb ratings import", status, message, occurredUtc, duration, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not record IMDb timeline event.");
        }
    }
}
