using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PremiereCalendar.Options;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class ImdbDatasetRefreshServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(20d, 4)]     // until a day after the last import
    [InlineData(23.75, 0.25)]
    [InlineData(48d, 1)]     // overdue or failing: not sooner than an hour
    [InlineData(-48d, 24)]   // clock moved back: not later than the interval
    [InlineData(null, 24)]  // never imported, and not asked to import at the start
    [InlineData(null, 1, true)] // the first import, at the start, failed
    [InlineData(null, 1, false, "Download failed with 404.")]
    public async Task WaitsUntilTheNextImportIsDue(double? ageHours, double expectedHours, bool refreshOnStartup = false, string? lastError = null)
    {
        var clock = new RecordingClock();
        var service = Service(ageHours, new CountingImporter(), clock, refreshOnStartup, lastError);

        await service.StartAsync(CancellationToken.None);
        var wait = await clock.FirstWait.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromHours(expectedHours), wait);
    }

    [Theory]
    [InlineData(23, 0)]
    [InlineData(25, 1)]
    [InlineData(-48, 1)]
    public async Task ImportsWhenDueAndWhenTheLastImportIsInTheFuture(int ageHours, int expectedImports)
    {
        var importer = new CountingImporter();

        await Service(ageHours, importer, new RecordingClock()).ImportIfDueAsync(CancellationToken.None);

        Assert.Equal(expectedImports, importer.Count);
    }

    [Fact]
    public async Task AFailedImportFailsTheJob()
    {
        var service = Service(48, new FailingImporter(), new RecordingClock());

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportIfDueAsync(CancellationToken.None));
    }

    private sealed class FailingImporter : IImdbDatasetImporter
    {
        public Task<int> ImportRatingsAsync(CancellationToken cancellationToken) => throw new InvalidDataException("broken");
    }

    private static ImdbDatasetRefreshService Service(double? ageHours, IImdbDatasetImporter importer, TimeProvider clock, bool refreshOnStartup = false, string? lastError = null)
        => new(importer, new StateStore(ageHours is { } age ? Now.AddHours(-age) : null, lastError),
            new Monitor(new() { RefreshOnStartup = refreshOnStartup, StartupDelaySeconds = 0 }), clock, NullLogger<ImdbDatasetRefreshService>.Instance);

    private sealed class RecordingClock : TimeProvider
    {
        public TaskCompletionSource<TimeSpan> FirstWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FirstWait.TrySetResult(dueTime);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }

    private sealed class CountingImporter : IImdbDatasetImporter
    {
        public int Count { get; private set; }
        public Task<int> ImportRatingsAsync(CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(0);
        }
    }

    private sealed class StateStore(DateTimeOffset? lastImportedUtc, string? lastError) : IImdbRatingsStore
    {
        public Task<ImdbDatasetState> GetStateAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ImdbDatasetState(lastImportedUtc, 1, lastError));
        public Task<ImdbRatingRecord?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ReplaceAllAsync(IEnumerable<ImdbRatingRecord> ratings, DateTimeOffset importedAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SaveStateAsync(ImdbDatasetState state, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Monitor(ImdbDatasetOptions value) : IOptionsMonitor<ImdbDatasetOptions>
    {
        public ImdbDatasetOptions CurrentValue => value;
        public ImdbDatasetOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<ImdbDatasetOptions, string?> listener) => null;
    }
}
