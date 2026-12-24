using System.Data.Common;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class AdaptiveProviderPolicy(
    ProviderAdaptiveStateStore store,
    TimeProvider timeProvider,
    PremiereTelemetry telemetry,
    IOptions<ProviderSchedulerOptions>? schedulerOptions = null,
    IOptions<TvmazeOptions>? tvmazeOptions = null,
    ILogger<AdaptiveProviderPolicy>? logger = null)
{
    private readonly ConcurrentDictionary<string, ProviderRuntimeState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProviderSchedulerOptions _schedulerOptions = schedulerOptions?.Value ?? new ProviderSchedulerOptions();
    private readonly ProviderPacingLimiter _tvmazePacing = new(timeProvider, tvmazeOptions?.Value.MinimumRequestIntervalMilliseconds ?? 510);

    /// <summary>
    /// An oversized response surfaces to callers as a generic <see cref="HttpRequestException"/>, so the cap being hit
    /// is logged here: provider, URL path (never the query string, which can carry credentials) and the limit.
    /// </summary>
    internal void LogResponseTooLarge(string provider, string path, long limitBytes)
        => logger?.LogWarning(
            "The {Provider} response for {Path} exceeded the decoded size limit of {LimitBytes} bytes and was rejected.",
            provider, path, limitBytes);

    internal Task PaceAsync(string provider, CancellationToken cancellationToken)
        => provider.Equals("tvmaze", StringComparison.OrdinalIgnoreCase) ? _tvmazePacing.WaitAsync(cancellationToken) : Task.CompletedTask;

    public async Task<ProviderExecutionLease> AcquireAsync(
        string provider,
        int maximumConcurrency,
        CancellationToken cancellationToken)
        => await AcquireAsync(provider, maximumConcurrency, cancellationToken, null);

    internal async Task<ProviderExecutionLease> AcquireAsync(
        string provider,
        int maximumConcurrency,
        CancellationToken cancellationToken,
        ProviderAttemptDiagnostics? diagnostics,
        TimeSpan? cooldownWaitBudget = null,
        CancellationToken callerCancellationToken = default)
    {
        var acquisitionStarted = timeProvider.GetTimestamp();
        var priority = ProviderExecutionContext.CapturePriorityAccessor();
        var state = _states.GetOrAdd(provider, key => new ProviderRuntimeState(key, Math.Max(1, maximumConcurrency)));
        await state.EnsureLoadedAsync(store, cancellationToken);
        ProviderAdmissionQueue<byte>.Entry waiter;
        lock (state.Gate) waiter = state.Admissions.Enqueue(0, priority, cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task waitTask;
                var waitStage = "cooldown";
                lock (state.Gate)
                {
                    var now = timeProvider.GetUtcNow();
                    if (state.CircuitState == ProviderCircuitState.Closed && state.CooldownUntilUtc is { } retryAfter && retryAfter > now)
                    {
                        var remaining = retryAfter - now;
                        var exceedsRequestBudget = cooldownWaitBudget is { } budget
                            && remaining >= budget - timeProvider.GetElapsedTime(acquisitionStarted);
                        if (exceedsRequestBudget) callerCancellationToken.ThrowIfCancellationRequested();
                        if (ExceedsInlineWaitLimit(state, retryAfter, remaining) || exceedsRequestBudget)
                        {
                            throw new ProviderRetryAfterException(provider, retryAfter);
                        }
                        waitTask = state.GetOrStartCooldownWait(retryAfter, remaining, timeProvider);
                    }
                    else
                    {
                        if (state.CircuitState == ProviderCircuitState.Closed && state.CooldownUntilUtc is { } closedCooldown && closedCooldown <= now)
                        {
                            state.CooldownUntilUtc = null;
                            state.ClearCooldownWait();
                        }

                        if (state.CircuitState == ProviderCircuitState.Open)
                        {
                            if (state.CooldownUntilUtc is { } cooldown && cooldown > now)
                            {
                                var remaining = cooldown - now;
                                var exceedsRequestBudget = cooldownWaitBudget is { } budget
                                    && remaining >= budget - timeProvider.GetElapsedTime(acquisitionStarted);
                                if (exceedsRequestBudget) callerCancellationToken.ThrowIfCancellationRequested();
                                if (remaining > MaximumInlineWait() || exceedsRequestBudget)
                                {
                                    throw new ProviderCircuitOpenException(provider, cooldown, state.AccessDenialStatusCode);
                                }
                                waitTask = state.GetOrStartCooldownWait(cooldown, remaining, timeProvider);
                            }
                            else
                            {
                                state.CircuitState = ProviderCircuitState.HalfOpen;
                                state.CurrentConcurrency = 1;
                                state.ClearCooldownWait();
                                waitTask = Task.CompletedTask;
                            }
                        }
                        else
                        {
                            waitTask = Task.CompletedTask;
                        }

                        if (waitTask.IsCompleted)
                        {
                            var allowed = state.CircuitState == ProviderCircuitState.HalfOpen ? 1 : state.CurrentConcurrency;
                            if (state.ActiveRequests < allowed)
                            {
                                var next = state.Admissions.PeekNext();
                                if (ReferenceEquals(next, waiter))
                                {
                                    state.Admissions.Admit(waiter);
                                    state.ActiveRequests++;
                                    // Other queued callers may use the remaining capacity.
                                    state.Pulse();
                                    telemetry.SetProviderConcurrency(provider, state.CurrentConcurrency, state.ActiveRequests, state.CircuitState.ToString());
                                    diagnostics?.Record("provider.acquire.completed", new()
                                    {
                                        Stage = "acquire", Outcome = "acquired",
                                        DurationMilliseconds = timeProvider.GetElapsedTime(acquisitionStarted).TotalMilliseconds,
                                        Active = state.ActiveRequests, Limit = allowed
                                    });
                                    return new ProviderExecutionLease(this, state, timeProvider.GetTimestamp());
                                }
                                // Promotion can change the selected caller between
                                // wakeups. Ensure it runs even if every prior wakeup
                                // has already been observed and no request is active.
                                next?.Pulse();
                            }

                            waitTask = waiter.WaitTask;
                            waitStage = "concurrency";
                        }
                    }
                }
                var waitStarted = timeProvider.GetTimestamp();
                var waitOutcome = "completed";
                try { await waitTask.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { waitOutcome = "cancelled"; throw; }
                finally
                {
                    diagnostics?.Record($"provider.{waitStage}.wait.completed", new()
                    {
                        Stage = waitStage, Outcome = waitOutcome,
                        WaitMilliseconds = timeProvider.GetElapsedTime(waitStarted).TotalMilliseconds
                    });
                }
            }
        }
        finally
        {
            lock (state.Gate)
            {
                // Cancellation or a deferred cooldown must not block the next caller.
                if (state.Admissions.Remove(waiter)) state.Pulse();
            }
        }
    }

    internal async Task ReleaseAsync(
        ProviderRuntimeState state,
        long startedTimestamp,
        ProviderExecutionResult result,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken,
        int? statusCode = null)
    {
        ProviderAdaptiveSnapshot snapshot;
        var elapsed = timeProvider.GetElapsedTime(startedTimestamp);
        ProviderCircuitState previousCircuitState;
        lock (state.Gate)
        {
            previousCircuitState = state.CircuitState;
            state.ActiveRequests = Math.Max(0, state.ActiveRequests - 1);
            var now = timeProvider.GetUtcNow();

            if (result == ProviderExecutionResult.Cancelled)
            {
                // Caller cancellation says nothing about provider health or latency.
            }
            else if (result == ProviderExecutionResult.Success)
            {
                state.EwmaLatencyMilliseconds = state.EwmaLatencyMilliseconds is null
                    ? elapsed.TotalMilliseconds
                    : (state.EwmaLatencyMilliseconds.Value * 0.8) + (elapsed.TotalMilliseconds * 0.2);
                state.ConsecutiveFailures = 0;
                state.WindowFailureCount = 0;
                state.FailureWindowStartedUtc = null;
                state.ConsecutiveSuccesses++;
                if (state.CircuitState == ProviderCircuitState.HalfOpen)
                {
                    state.CircuitState = ProviderCircuitState.Closed;
                    state.AccessDenialStatusCode = null;
                    state.CooldownUntilUtc = null;
                    state.ClearCooldownWait();
                }
                if (state.ConsecutiveSuccesses >= 20
                    && state.CurrentConcurrency < state.MaximumConcurrency
                    && state.EwmaLatencyMilliseconds <= Math.Clamp(_schedulerOptions.AcceptableLatencyMilliseconds, 100, 30_000))
                {
                    state.CurrentConcurrency++;
                    state.ConsecutiveSuccesses = 0;
                }
            }
            else
            {
                state.EwmaLatencyMilliseconds = state.EwmaLatencyMilliseconds is null
                    ? elapsed.TotalMilliseconds
                    : (state.EwmaLatencyMilliseconds.Value * 0.8) + (elapsed.TotalMilliseconds * 0.2);
                state.ConsecutiveSuccesses = 0;
                state.ConsecutiveFailures++;
                if (state.FailureWindowStartedUtc is null || now - state.FailureWindowStartedUtc > TimeSpan.FromMinutes(2))
                {
                    state.FailureWindowStartedUtc = now;
                    state.WindowFailureCount = 0;
                }
                state.WindowFailureCount++;
                if (state.CircuitState == ProviderCircuitState.HalfOpen && result != ProviderExecutionResult.AccessDenied)
                    state.AccessDenialStatusCode = null;
                if (result == ProviderExecutionResult.AccessDenied)
                {
                    state.CurrentConcurrency = 1;
                    state.CircuitState = ProviderCircuitState.Open;
                    state.AccessDenialStatusCode = statusCode is 401 or 403 ? statusCode : state.AccessDenialStatusCode;
                    var deniedUntil = AddDelay(now, TimeSpan.FromMinutes(15));
                    state.CooldownUntilUtc = state.CooldownUntilUtc is { } existing && existing > deniedUntil ? existing : deniedUntil;
                    state.ClearCooldownWait();
                }
                else if (result == ProviderExecutionResult.Throttled)
                {
                    state.CurrentConcurrency = Math.Max(1, state.CurrentConcurrency / 2);
                    state.LastThrottledUtc = now;
                    var throttledUntil = AddDelay(now, GetThrottleDelay(retryAfter));
                    state.CooldownUntilUtc = state.CooldownUntilUtc is { } existing && existing > throttledUntil ? existing : throttledUntil;
                    state.ClearCooldownWait();
                }
                else if (state.ConsecutiveFailures >= 2)
                {
                    state.CurrentConcurrency = Math.Max(1, state.CurrentConcurrency / 2);
                }
                if (state.WindowFailureCount >= 5 || state.CircuitState == ProviderCircuitState.HalfOpen)
                {
                    state.CurrentConcurrency = Math.Max(1, state.CurrentConcurrency / 2);
                    state.CircuitState = ProviderCircuitState.Open;
                    var circuitCooldown = AddDelay(now, TimeSpan.FromSeconds(60));
                    state.CooldownUntilUtc = state.CooldownUntilUtc is { } existingCooldown && existingCooldown > circuitCooldown
                        ? existingCooldown
                        : circuitCooldown;
                    state.ClearCooldownWait();
                }
            }

            // A coarse or adjusted clock must not let an older asynchronous save
            // share the version of a later state transition.
            state.UpdatedUtc = now > state.UpdatedUtc ? now : state.UpdatedUtc.AddTicks(1);
            snapshot = state.ToSnapshot(now);
            state.Pulse();
        }

        telemetry.RecordProviderRequest(state.Provider, result.ToString(), elapsed, snapshot.CurrentConcurrency, snapshot.CircuitState);
        telemetry.SetProviderConcurrency(state.Provider, snapshot.CurrentConcurrency, snapshot.ActiveRequests, snapshot.CircuitState.ToString());
        if (previousCircuitState != snapshot.CircuitState)
        {
            telemetry.RecordProviderCircuitEvent(state.Provider, snapshot.CircuitState.ToString());
        }
        await state.SaveLatestAsync(store, timeProvider, logger).WaitAsync(cancellationToken);
    }

    /// <summary>Ends the pause after a refused key, for when another key is used.</summary>
    internal async Task ClearAccessDenialAsync(string provider)
    {
        var state = _states.GetOrAdd(provider, key => new ProviderRuntimeState(key, 1));
        // The pause can be from before a restart.
        await state.EnsureLoadedAsync(store, CancellationToken.None);
        lock (state.Gate)
        {
            if (state.AccessDenialStatusCode is null) return;
            var now = timeProvider.GetUtcNow();
            state.CircuitState = ProviderCircuitState.Closed;
            state.CooldownUntilUtc = null;
            state.AccessDenialStatusCode = null;
            state.ConsecutiveFailures = 0;
            state.WindowFailureCount = 0;
            state.ClearCooldownWait();
            state.UpdatedUtc = now > state.UpdatedUtc ? now : state.UpdatedUtc.AddTicks(1);
            state.Pulse();
        }

        await state.SaveLatestAsync(store, timeProvider, logger);
    }

    public IReadOnlyList<ProviderAdaptiveSnapshot> GetSnapshots()
        => _states.Values.Select(state => state.ToSnapshot(timeProvider.GetUtcNow())).OrderBy(state => state.Provider).ToArray();

    internal DateTimeOffset GetUtcNow() => timeProvider.GetUtcNow();
    internal long GetTimestamp() => timeProvider.GetTimestamp();
    internal TimeSpan? RemainingRequestBudget(long started, TimeSpan? timeout)
        => timeout is null || timeout == Timeout.InfiniteTimeSpan ? null : timeout - timeProvider.GetElapsedTime(started);
    internal DateTimeOffset? GetCooldownUntilUtc(string provider)
    {
        if (!_states.TryGetValue(provider, out var state)) return null;
        lock (state.Gate) return state.CooldownUntilUtc;
    }
    internal double ElapsedMilliseconds(long started) => timeProvider.GetElapsedTime(started).TotalMilliseconds;
    internal ProviderRequestDiagnostics StartRequestDiagnostics(string provider)
        => new(this, telemetry, provider);
    internal PerformanceDiagnosticContext? CaptureDiagnosticContext() => telemetry.CaptureDiagnosticContext();

    internal CancellationTokenSource? CreateRequestTimeoutSource(TimeSpan? requestTimeout)
    {
        if (requestTimeout is null || requestTimeout == Timeout.InfiniteTimeSpan) return null;
        if (requestTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        return new CancellationTokenSource(requestTimeout.Value, timeProvider);
    }

    internal async Task DelayBeforeRetryAsync(string provider, int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken,
        ProviderAttemptDiagnostics? diagnostics = null, string reason = "transient", HttpStatusCode? responseStatusCode = null)
    {
        telemetry.RecordProviderRetry(provider, retryAfter is null ? "transient" : "retry_after");
        var maximum = MaximumInlineWait();
        var delay = retryAfter is { } declared
            ? NormalizeRetryAfter(declared)
            : TimeSpan.FromMilliseconds(
                Math.Clamp(_schedulerOptions.RetryBaseMilliseconds, 50, 30_000)
                * Math.Pow(2, Math.Max(0, attempt - 1))
                * (0.75 + (Random.Shared.NextDouble() * 0.5)));
        if (delay >= maximum)
        {
            if (retryAfter is not null)
            {
                diagnostics?.Record("provider.retry.scheduled", new()
                {
                    Stage = "retry", Outcome = "deferred", Reason = "retry_after", WaitMilliseconds = delay.TotalMilliseconds
                });
                throw new ProviderRetryAfterException(provider, AddDelay(timeProvider.GetUtcNow(), delay), responseStatusCode);
            }
            delay = maximum;
        }
        diagnostics?.Record("provider.retry.scheduled", new()
        {
            Stage = "retry", Outcome = "inline", Reason = retryAfter is null ? reason : "retry_after",
            WaitMilliseconds = delay.TotalMilliseconds
        });
        var started = timeProvider.GetTimestamp();
        var outcome = "completed";
        try { await Task.Delay(delay, timeProvider, cancellationToken); }
        catch (OperationCanceledException) { outcome = "cancelled"; throw; }
        finally
        {
            diagnostics?.Record("provider.retry.wait.completed", new()
            {
                Stage = "retry", Outcome = outcome, WaitMilliseconds = timeProvider.GetElapsedTime(started).TotalMilliseconds
            });
        }
    }

    private TimeSpan MaximumInlineWait()
        => TimeSpan.FromSeconds(Math.Clamp(_schedulerOptions.RetryMaximumSeconds, 1, 300));

    private bool ExceedsInlineWaitLimit(ProviderRuntimeState state, DateTimeOffset deadlineUtc, TimeSpan remaining)
    {
        var maximum = MaximumInlineWait();
        if (remaining > maximum) return true;
        return state.LastThrottledUtc is { } throttledUtc
            && deadlineUtc >= throttledUtc
            && deadlineUtc - throttledUtc >= maximum;
    }

    private TimeSpan GetThrottleDelay(TimeSpan? retryAfter)
    {
        if (retryAfter is { } declared) return NormalizeRetryAfter(declared);
        var baseMilliseconds = Math.Clamp(_schedulerOptions.RetryBaseMilliseconds, 50, 30_000);
        return TimeSpan.FromMilliseconds(baseMilliseconds * (0.75 + (Random.Shared.NextDouble() * 0.5)));
    }

    private static TimeSpan NormalizeRetryAfter(TimeSpan retryAfter)
        => retryAfter < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50)
            : retryAfter > ProviderFailure.MaximumPause ? ProviderFailure.MaximumPause : retryAfter;

    private static DateTimeOffset AddDelay(DateTimeOffset now, TimeSpan delay)
        => delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;

    internal sealed class ProviderRuntimeState(string provider, int maximumConcurrency)
    {
        private Task? _loadTask;
        private DateTimeOffset? _cooldownWaitUntilUtc;
        private Task? _cooldownWaitTask;
        private Task _runningSave = Task.CompletedTask;
        private Task? _nextSave;
        public object Gate { get; } = new();
        public string Provider { get; } = provider;
        public int MaximumConcurrency { get; } = maximumConcurrency;
        public int CurrentConcurrency { get; set; } = maximumConcurrency;
        public int ActiveRequests { get; set; }
        public int ConsecutiveSuccesses { get; set; }
        public int ConsecutiveFailures { get; set; }
        public int WindowFailureCount { get; set; }
        public DateTimeOffset? FailureWindowStartedUtc { get; set; }
        public double? EwmaLatencyMilliseconds { get; set; }
        public ProviderCircuitState CircuitState { get; set; }
        public int? AccessDenialStatusCode { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset? CooldownUntilUtc { get; set; }
        public DateTimeOffset? LastThrottledUtc { get; set; }
        public ProviderAdmissionQueue<byte> Admissions { get; } = new();

        public async Task EnsureLoadedAsync(ProviderAdaptiveStateStore store, CancellationToken cancellationToken)
        {
            Task loadTask;
            TaskCompletionSource? startLoad = null;
            lock (Gate)
            {
                if (_loadTask is null)
                {
                    startLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _loadTask = startLoad.Task;
                }
                loadTask = _loadTask;
            }

            if (startLoad is not null) _ = LoadAsync(store, startLoad);
            await loadTask.WaitAsync(cancellationToken);
        }

        private async Task LoadAsync(ProviderAdaptiveStateStore store, TaskCompletionSource completion)
        {
            try
            {
                var persisted = await store.GetAsync(Provider, CancellationToken.None);
                if (persisted is not null)
                {
                    lock (Gate)
                    {
                        CurrentConcurrency = Math.Clamp(persisted.CurrentConcurrency, 1, MaximumConcurrency);
                        ConsecutiveSuccesses = persisted.ConsecutiveSuccesses;
                        ConsecutiveFailures = persisted.ConsecutiveFailures;
                        WindowFailureCount = persisted.WindowFailureCount;
                        FailureWindowStartedUtc = persisted.FailureWindowStartedUtc;
                        EwmaLatencyMilliseconds = persisted.EwmaLatencyMilliseconds;
                        CircuitState = persisted.CircuitState;
                        AccessDenialStatusCode = persisted.AccessDenialStatusCode;
                        UpdatedUtc = persisted.UpdatedUtc;
                        CooldownUntilUtc = persisted.CooldownUntilUtc is { } until
                            && until - persisted.UpdatedUtc > ProviderFailure.MaximumPause
                                ? persisted.UpdatedUtc + ProviderFailure.MaximumPause : persisted.CooldownUntilUtc;
                        LastThrottledUtc = persisted.LastThrottledUtc;
                    }
                }
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_loadTask, completion.Task)) _loadTask = null;
                }
                completion.TrySetException(exception);
            }
        }

        /// <summary>
        /// Completes when a state at least as new as the current one was offered to the database. One save runs at a time;
        /// requests that finish during it share the next one. Otherwise each of them waits for the same row on its own connection.
        /// </summary>
        public Task SaveLatestAsync(ProviderAdaptiveStateStore store, TimeProvider timeProvider, ILogger? logger)
        {
            lock (Gate) return _nextSave ??= SaveAfterAsync(_runningSave, store, timeProvider, logger);
        }

        private async Task SaveAfterAsync(Task running, ProviderAdaptiveStateStore store, TimeProvider timeProvider, ILogger? logger)
        {
            // Yields first, so the lock of the caller is released and _nextSave is set. A failed save never stops the next one.
            await running.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing);
            ProviderAdaptiveSnapshot snapshot;
            lock (Gate)
            {
                (_runningSave, _nextSave) = (_nextSave!, null);
                snapshot = ToSnapshot(timeProvider.GetUtcNow());
            }

            try { await store.SaveAsync(snapshot, CancellationToken.None); }
            catch (Exception ex) when (ex is DbException or IOException) { }
            catch (Exception ex)
            {
                // For example a database host name that does not resolve. The request itself went well, so it does not fail for this.
                logger?.LogWarning(ex, "The request limits of {Provider} could not be saved.", Provider);
            }
        }

        public Task GetOrStartCooldownWait(DateTimeOffset untilUtc, TimeSpan remaining, TimeProvider timeProvider)
        {
            if (_cooldownWaitTask is { IsCompleted: false } existing && _cooldownWaitUntilUtc == untilUtc)
            {
                return existing;
            }

            _cooldownWaitUntilUtc = untilUtc;
            _cooldownWaitTask = Task.Delay(remaining, timeProvider, CancellationToken.None);
            return _cooldownWaitTask;
        }

        public void ClearCooldownWait()
        {
            _cooldownWaitUntilUtc = null;
            _cooldownWaitTask = null;
        }

        public void Pulse() => Admissions.PulseAll();

        public ProviderAdaptiveSnapshot ToSnapshot(DateTimeOffset now)
        {
            lock (Gate)
            {
                return new ProviderAdaptiveSnapshot(
                    Provider,
                    CurrentConcurrency,
                    ActiveRequests,
                    ConsecutiveSuccesses,
                    ConsecutiveFailures,
                    WindowFailureCount,
                    FailureWindowStartedUtc,
                    EwmaLatencyMilliseconds,
                    CircuitState,
                    CooldownUntilUtc,
                    LastThrottledUtc,
                    UpdatedUtc == DateTimeOffset.MinValue ? now : UpdatedUtc)
                { AccessDenialStatusCode = this.AccessDenialStatusCode };
            }
        }

    }
}

public sealed class ProviderExecutionLease : IAsyncDisposable
{
    private readonly AdaptiveProviderPolicy _policy;
    private readonly AdaptiveProviderPolicy.ProviderRuntimeState _state;
    private readonly long _startedTimestamp;
    private int _released;

    internal ProviderExecutionLease(
        AdaptiveProviderPolicy policy,
        AdaptiveProviderPolicy.ProviderRuntimeState state,
        long startedTimestamp)
    {
        _policy = policy;
        _state = state;
        _startedTimestamp = startedTimestamp;
    }

    public Task CompleteAsync(
        ProviderExecutionResult result,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken,
        int? statusCode = null)
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return Task.CompletedTask;
        return _policy.ReleaseAsync(_state, _startedTimestamp, result, retryAfter, cancellationToken, statusCode);
    }

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync(ProviderExecutionResult.Failed, null, CancellationToken.None);
    }
}

public enum ProviderExecutionResult { Success, Failed, Throttled, Cancelled, AccessDenied }
public enum ProviderCircuitState { Closed, Open, HalfOpen }

public sealed record ProviderAdaptiveSnapshot(
    string Provider,
    int CurrentConcurrency,
    int ActiveRequests,
    int ConsecutiveSuccesses,
    int ConsecutiveFailures,
    int WindowFailureCount,
    DateTimeOffset? FailureWindowStartedUtc,
    double? EwmaLatencyMilliseconds,
    ProviderCircuitState CircuitState,
    DateTimeOffset? CooldownUntilUtc,
    DateTimeOffset? LastThrottledUtc,
    DateTimeOffset UpdatedUtc)
{
    public int? AccessDenialStatusCode { get; init; }
}

public sealed class ProviderCircuitOpenException(string provider, DateTimeOffset retryUtc, int? denialStatusCode = null)
    : HttpRequestException($"{provider} provider circuit is open until {retryUtc:O}.", null,
        denialStatusCode is 401 or 403 ? (HttpStatusCode)denialStatusCode.Value : null)
{
    public DateTimeOffset RetryAtUtc { get; } = retryUtc;
}

public sealed class ProviderRetryAfterException(string provider, DateTimeOffset retryUtc, HttpStatusCode? responseStatusCode = null)
    : HttpRequestException($"{provider} provider is deferred until {retryUtc:O}.", null, responseStatusCode ?? HttpStatusCode.TooManyRequests)
{
    public DateTimeOffset RetryAtUtc { get; } = retryUtc;
    public bool ResponseObserved { get; } = responseStatusCode is not null;
}

public sealed class AdaptiveProviderHandler(
    string provider,
    int maximumConcurrency,
    AdaptiveProviderPolicy policy,
    TimeSpan? requestTimeout = null,
    bool deferFinalThrottle = false,
    bool isolateHosts = false) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var diagnostics = policy.StartRequestDiagnostics(provider);
        // Unrelated hosts behind one client each get their own limits and pauses.
        var stateKey = isolateHosts && request.RequestUri is { IsAbsoluteUri: true } uri ? $"{provider}:{uri.Host}" : provider;
        var requestStarted = policy.GetTimestamp();
        var timeoutSource = policy.CreateRequestTimeoutSource(requestTimeout);
        var timeoutLink = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource?.Token ?? default);
        var requestToken = timeoutLink.Token;
        var responseOwnsDeadline = false;
        using var activity = PremiereTelemetry.ActivitySource.StartActivity("provider.request", ActivityKind.Client);
        activity?.SetTag("provider", provider);
        activity?.SetTag("operation", request.Method.Method);
        var canRetry = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        var maximumAttempts = canRetry ? 3 : 1;
        try
        {
            for (var attempt = 1; attempt <= maximumAttempts; attempt++)
            {
                var attemptDiagnostics = diagnostics.StartAttempt(attempt);
                ProviderExecutionLease? lease = null;
                var responseOwnsLease = false;
                try
                {
                    lease = await policy.AcquireAsync(stateKey, maximumConcurrency, requestToken, attemptDiagnostics,
                        policy.RemainingRequestBudget(requestStarted, requestTimeout), cancellationToken);
                    HttpResponseMessage response;
                    var requestSent = false;
                    var sendStarted = policy.GetTimestamp();
                    try
                    {
                        using var retryRequest = attempt == 1 ? null : await CloneAsync(request, requestToken);
                        requestToken.ThrowIfCancellationRequested();
                        var pacingStarted = policy.GetTimestamp();
                        await policy.PaceAsync(provider, requestToken);
                        if (provider.Equals("tvmaze", StringComparison.OrdinalIgnoreCase))
                            attemptDiagnostics.Record("provider.pacing.wait.completed", new()
                            { Stage = "rate", Outcome = "admitted", WaitMilliseconds = policy.ElapsedMilliseconds(pacingStarted) });
                        requestSent = true;
                        sendStarted = policy.GetTimestamp();
                        response = await base.SendAsync(retryRequest ?? request, requestToken);
                        attemptDiagnostics.HeadersCompleted(sendStarted, (int)response.StatusCode, "completed");
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        attemptDiagnostics.HeadersCompleted(sendStarted, null, "cancelled");
                        await lease.CompleteAsync(ProviderExecutionResult.Cancelled, null, CancellationToken.None);
                        throw;
                    }
                    catch (Exception exception) when (timeoutSource?.IsCancellationRequested == true)
                    {
                        attemptDiagnostics.HeadersCompleted(sendStarted, null, "timeout");
                        await lease.CompleteAsync(
                            requestSent ? ProviderExecutionResult.Failed : ProviderExecutionResult.Cancelled,
                            null,
                            CancellationToken.None);
                        if (requestSent)
                        {
                            throw DeadlineProviderContent.TimeoutException(provider, requestTimeout, exception, requestToken);
                        }
                        throw;
                    }
                    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or TimeoutException)
                    {
                        attemptDiagnostics.HeadersCompleted(sendStarted, null, "failed");
                        await lease.CompleteAsync(ProviderExecutionResult.Failed, null, CancellationToken.None);
                        if (attempt == maximumAttempts) throw;
                        attemptDiagnostics.Complete(ProviderExecutionResult.Failed, "transport_error", false);
                        await policy.DelayBeforeRetryAsync(provider, attempt, null, requestToken, attemptDiagnostics, "transport_error");
                        continue;
                    }

                    var mayRefreshAuthentication = response.StatusCode == HttpStatusCode.Unauthorized
                        && request.Options.TryGetValue(ProviderRequestOptions.AllowAuthenticationRefresh, out var allowRefresh) && allowRefresh;
                    var result = response.StatusCode == HttpStatusCode.TooManyRequests
                        ? ProviderExecutionResult.Throttled
                        : response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && !isolateHosts
                            // Without an account (isolateHosts, the picture hosts) a refusal concerns that one file.
                            ? mayRefreshAuthentication ? ProviderExecutionResult.Failed : ProviderExecutionResult.AccessDenied
                        : (int)response.StatusCode >= 500
                            ? ProviderExecutionResult.Failed
                            : ProviderExecutionResult.Success;
                    var retryAfter = RetryAfter(response, policy.GetUtcNow());
                    // Retryable HTTP failures are known at headers; a successful transport
                    // remains active until its body has been consumed or abandoned.
                    if (result != ProviderExecutionResult.Success)
                    {
                        await lease.CompleteAsync(result, retryAfter, CancellationToken.None, (int)response.StatusCode);
                    }
                    if (deferFinalThrottle && result == ProviderExecutionResult.Throttled && attempt == maximumAttempts)
                    {
                        // Preserve provider recovery information for the durable scheduler even
                        // after the last HTTP attempt, including methods that cannot be retried.
                        response.Dispose();
                        attemptDiagnostics.BodyAbandonedForRetry(result, "retry_exhausted", true);
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new ProviderRetryAfterException(provider, policy.GetCooldownUntilUtc(stateKey) ?? policy.GetUtcNow(), response.StatusCode);
                    }
                    if (attempt == maximumAttempts || mayRefreshAuthentication || result is ProviderExecutionResult.Success or ProviderExecutionResult.AccessDenied)
                    {
                        if (request.Method == HttpMethod.Head
                            || response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified
                            || response.Content.Headers.ContentLength == 0)
                        {
                            await lease.CompleteAsync(result, retryAfter, CancellationToken.None);
                            attemptDiagnostics.BodyCompleted(result, "empty", result);
                        }
                        else
                        {
                            var responseLimit = request.Options.TryGetValue(ProviderRequestOptions.MaxResponseBytes, out var maxResponseBytes)
                                ? maxResponseBytes : ProviderResponseLimits.Unlimited;
                            // Captured now: the request may be disposed by the caller before the body finishes.
                            var requestPath = PathWithoutQuery(request.RequestUri);
                            response.Content = new DeadlineProviderContent(
                                response.Content, provider, requestTimeout, timeoutSource, timeoutLink,
                                cancellationToken, result == ProviderExecutionResult.Success ? lease : null,
                                (bodyResult, reason) =>
                                {
                                    attemptDiagnostics.BodyCompleted(bodyResult, reason, result);
                                    if (reason == "oversize") policy.LogResponseTooLarge(provider, requestPath, responseLimit);
                                },
                                responseLimit);
                            responseOwnsDeadline = true;
                            responseOwnsLease = result == ProviderExecutionResult.Success;
                        }
                        return response;
                    }
                    response.Dispose();
                    attemptDiagnostics.BodyAbandonedForRetry(result);
                    if (result == ProviderExecutionResult.Throttled)
                    {
                        attemptDiagnostics.Record("provider.retry.scheduled", new()
                        {
                            Stage = "retry", Outcome = "shared_cooldown", Reason = "http429",
                            WaitMilliseconds = retryAfter?.TotalMilliseconds
                        });
                    }
                    if (result != ProviderExecutionResult.Throttled)
                    {
                        await policy.DelayBeforeRetryAsync(provider, attempt, retryAfter, requestToken, attemptDiagnostics, "http5xx", response.StatusCode);
                    }
                }
                catch (Exception exception)
                {
                    var result = cancellationToken.IsCancellationRequested ? ProviderExecutionResult.Cancelled : ProviderExecutionResult.Failed;
                    var failure = ProviderFailure.FromException(exception);
                    if (failure.IsLocal) attemptDiagnostics.Record("provider.admission.deferred", new()
                    {
                        Stage = "acquire", Outcome = "deferred",
                        Reason = failure.Reason, RetryAtUtc = failure.RetryAtUtc, StatusCode = failure.StatusCode
                    });
                    attemptDiagnostics.Complete(result, failure.IsLocal ? failure.Reason : timeoutSource?.IsCancellationRequested == true ? "timeout" : "failed", true);
                    throw;
                }
                finally
                {
                    if (!responseOwnsLease && lease is not null) await lease.DisposeAsync();
                }
            }
            throw new UnreachableException();
        }
        catch (Exception)
        {
            diagnostics.Complete(cancellationToken.IsCancellationRequested ? ProviderExecutionResult.Cancelled : ProviderExecutionResult.Failed,
                timeoutSource?.IsCancellationRequested == true ? "timeout" : "failed");
            throw;
        }
        finally
        {
            if (!responseOwnsDeadline)
            {
                timeoutLink.Dispose();
                timeoutSource?.Dispose();
            }
        }
    }

    private static string PathWithoutQuery(Uri? uri)
        => uri is null ? "" : uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?', '#')[0];

    private static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var remaining = date - now;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
        return null;
    }

    private static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage source, CancellationToken cancellationToken)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy
        };
        foreach (var header in source.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (source.Content is not null)
        {
            var bytes = await source.Content.ReadAsByteArrayAsync(cancellationToken);
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in source.Content.Headers) clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }
}

internal sealed class ProviderRequestDiagnostics
{
    private readonly AdaptiveProviderPolicy _policy;
    private readonly PremiereTelemetry _telemetry;
    private readonly string _provider;
    private readonly PerformanceDiagnosticContext _context;
    private readonly long _started;
    private int _completed;

    internal ProviderRequestDiagnostics(AdaptiveProviderPolicy policy, PremiereTelemetry telemetry, string provider)
    {
        _policy = policy;
        _telemetry = telemetry;
        _provider = provider;
        _context = (policy.CaptureDiagnosticContext() ?? new()) with { RequestId = Guid.NewGuid().ToString("N") };
        _started = policy.GetTimestamp();
        Record("provider.request.started", new() { Stage = "request" });
    }

    internal ProviderAttemptDiagnostics StartAttempt(int attempt) => new(_policy, this, attempt);
    internal void Record(string name, PerformanceDiagnosticDetails details)
        => _telemetry.RecordDiagnostic(name, _context, details with { Provider = _provider });
    internal void Complete(ProviderExecutionResult result, string reason)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        Record("provider.request.completed", new()
        {
            Stage = "request", Outcome = result.ToString().ToLowerInvariant(), Reason = reason,
            DurationMilliseconds = _policy.ElapsedMilliseconds(_started), IsFinal = true
        });
    }
}

internal sealed class ProviderAttemptDiagnostics
{
    private readonly AdaptiveProviderPolicy _policy;
    private readonly ProviderRequestDiagnostics _request;
    private readonly int _attempt;
    private readonly long _started;
    private long _bodyStarted;
    private int? _statusCode;
    private int _completed;

    internal ProviderAttemptDiagnostics(AdaptiveProviderPolicy policy, ProviderRequestDiagnostics request, int attempt)
    {
        _policy = policy;
        _request = request;
        _attempt = attempt;
        _started = policy.GetTimestamp();
        Record("provider.attempt.started", new() { Stage = "attempt" });
    }
    internal void Record(string name, PerformanceDiagnosticDetails details)
        => _request.Record(name, details with { Attempt = _attempt, StatusCode = details.StatusCode ?? _statusCode });
    internal void HeadersCompleted(long sendStarted, int? statusCode, string outcome)
    {
        _statusCode = statusCode;
        _bodyStarted = _policy.GetTimestamp();
        Record("provider.headers.completed", new()
        {
            Stage = "headers", Outcome = outcome, DurationMilliseconds = _policy.ElapsedMilliseconds(sendStarted)
        });
    }
    internal void BodyAbandonedForRetry(ProviderExecutionResult result, string reason = "retry", bool isFinal = false)
    {
        Record("provider.body.completed", new()
        {
            Stage = "body", Outcome = "disposed", Reason = reason,
            DurationMilliseconds = _policy.ElapsedMilliseconds(_bodyStarted)
        });
        Complete(result, reason, isFinal);
    }
    internal void BodyCompleted(ProviderExecutionResult bodyResult, string reason, ProviderExecutionResult headerResult)
    {
        Record("provider.body.completed", new()
        {
            Stage = "body", Outcome = bodyResult.ToString().ToLowerInvariant(), Reason = reason,
            DurationMilliseconds = _policy.ElapsedMilliseconds(_bodyStarted)
        });
        Complete(bodyResult == ProviderExecutionResult.Success ? headerResult : bodyResult, reason, true);
    }
    internal void Complete(ProviderExecutionResult result, string reason, bool isFinal)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        Record("provider.attempt.completed", new()
        {
            Stage = "attempt", Outcome = result.ToString().ToLowerInvariant(), Reason = reason,
            DurationMilliseconds = _policy.ElapsedMilliseconds(_started), IsFinal = isFinal
        });
        if (isFinal) _request.Complete(result, reason);
    }
}

public sealed class AdaptiveProviderHandlerFactory(AdaptiveProviderPolicy policy)
{
    public DelegatingHandler Create(string provider, int maximumConcurrency, TimeSpan? requestTimeout = null, bool deferFinalThrottle = false,
        bool isolateHosts = false)
        => new AdaptiveProviderHandler(provider, Math.Max(1, maximumConcurrency), policy, requestTimeout, deferFinalThrottle, isolateHosts);
}

public sealed class ProviderAdaptiveStateStore(IOptions<AppDatabaseOptions> options)
{
    private readonly AppDatabaseOptions _options = options.Value;

    public async Task<ProviderAdaptiveSnapshot?> GetAsync(string provider, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT adaptive.CurrentConcurrency, adaptive.ConsecutiveSuccesses, adaptive.ConsecutiveFailures,
                   adaptive.WindowFailureCount, adaptive.FailureWindowStartedUtc, adaptive.EwmaLatencyMilliseconds,
                   adaptive.CircuitState, adaptive.CooldownUntilUtc, adaptive.LastThrottledUtc, adaptive.UpdatedUtc,
                   cause.MetadataJson
            FROM ProviderAdaptiveState adaptive
            LEFT JOIN ProviderCacheState cause ON cause.Provider = 'adaptive-status' AND cause.Scope = 'Global'
                AND cause.CacheKey = adaptive.Provider AND cause.LastCheckedUtc = adaptive.UpdatedUtc
            WHERE adaptive.Provider = @provider
            """;
        DatabaseParameters.Add(command, "@provider", provider);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new ProviderAdaptiveSnapshot(provider, reader.GetInt32(0), 0, reader.GetInt32(1), reader.GetInt32(2),
            reader.GetInt32(3), ReadDate(reader, 4), reader.IsDBNull(5) ? null : reader.GetDouble(5),
            Enum.Parse<ProviderCircuitState>(reader.GetString(6), true), ReadDate(reader, 7), ReadDate(reader, 8),
            ReadDate(reader, 9) ?? DateTimeOffset.MinValue)
        { AccessDenialStatusCode = reader.IsDBNull(10) ? null : ReadDenialStatus(reader.GetString(10)) };
    }

    public async Task SaveAsync(ProviderAdaptiveSnapshot state, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ProviderAdaptiveState (
                Provider, CurrentConcurrency, ConsecutiveSuccesses, ConsecutiveFailures,
                WindowFailureCount, FailureWindowStartedUtc, EwmaLatencyMilliseconds,
                CircuitState, CooldownUntilUtc, LastThrottledUtc, UpdatedUtc)
            VALUES (@provider, @concurrency, @successes, @failures, @windowFailures,
                @windowStarted, @latency, @circuit, @cooldown, @throttled, @updated)
            ON CONFLICT(Provider) DO UPDATE SET
                CurrentConcurrency = excluded.CurrentConcurrency,
                ConsecutiveSuccesses = excluded.ConsecutiveSuccesses,
                ConsecutiveFailures = excluded.ConsecutiveFailures,
                WindowFailureCount = excluded.WindowFailureCount,
                FailureWindowStartedUtc = excluded.FailureWindowStartedUtc,
                EwmaLatencyMilliseconds = excluded.EwmaLatencyMilliseconds,
                CircuitState = excluded.CircuitState,
                CooldownUntilUtc = excluded.CooldownUntilUtc,
                LastThrottledUtc = excluded.LastThrottledUtc,
                UpdatedUtc = excluded.UpdatedUtc
            WHERE excluded.UpdatedUtc >= ProviderAdaptiveState.UpdatedUtc
            """;
        DatabaseParameters.Add(command, "@provider", state.Provider);
        DatabaseParameters.Add(command, "@concurrency", state.CurrentConcurrency);
        DatabaseParameters.Add(command, "@successes", state.ConsecutiveSuccesses);
        DatabaseParameters.Add(command, "@failures", state.ConsecutiveFailures);
        DatabaseParameters.Add(command, "@windowFailures", state.WindowFailureCount);
        DatabaseParameters.Add(command, "@windowStarted", DbDate(state.FailureWindowStartedUtc));
        DatabaseParameters.Add(command, "@latency", (object?)state.EwmaLatencyMilliseconds ?? DBNull.Value);
        DatabaseParameters.Add(command, "@circuit", state.CircuitState.ToString());
        DatabaseParameters.Add(command, "@cooldown", DbDate(state.CooldownUntilUtc));
        DatabaseParameters.Add(command, "@throttled", DbDate(state.LastThrottledUtc));
        DatabaseParameters.Add(command, "@updated", state.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            // Keep the cause alongside the legacy-compatible circuit row. The shared
            // timestamp and transaction prevent a stale cause from describing a new circuit.
            await using var metadata = connection.CreateCommand();
            metadata.Transaction = transaction;
            metadata.CommandText = """
                INSERT INTO ProviderCacheState (Provider, Scope, CacheKey, LastCheckedUtc, LastChangedUtc, Watermark, ItemCount, MetadataJson)
                SELECT 'adaptive-status', 'Global', @provider, @updated, @updated, '', NULL, @metadata
                WHERE @hasCause = 1 OR EXISTS (SELECT 1 FROM ProviderCacheState
                    WHERE Provider = 'adaptive-status' AND Scope = 'Global' AND CacheKey = @provider)
                ON CONFLICT(Provider, Scope, CacheKey) DO UPDATE SET
                    LastCheckedUtc = excluded.LastCheckedUtc, LastChangedUtc = excluded.LastChangedUtc, MetadataJson = excluded.MetadataJson
                WHERE excluded.LastCheckedUtc >= ProviderCacheState.LastCheckedUtc
                """;
            DatabaseParameters.Add(metadata, "@provider", state.Provider);
            DatabaseParameters.Add(metadata, "@updated", state.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
            DatabaseParameters.Add(metadata, "@metadata", JsonSerializer.Serialize(new { denialStatusCode = state.AccessDenialStatusCode }));
            DatabaseParameters.Add(metadata, "@hasCause", state.AccessDenialStatusCode is 401 or 403 ? 1 : 0);
            await metadata.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static int? ReadDenialStatus(string metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("denialStatusCode", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var status) && status is 401 or 403 ? status : null;
        }
        catch (JsonException) { return null; }
    }

    private DbConnection CreateConnection()
    {
        return DatabaseConnectionFactory.Create(_options);
    }

    private static object DbDate(DateTimeOffset? value)
        => value is null ? DBNull.Value : value.Value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadDate(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
