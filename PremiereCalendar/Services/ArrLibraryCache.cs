using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>Keeps the title lists of Sonarr and Radarr for a short while, so a page load does not read them each time.</summary>
public sealed class ArrLibraryCache(TimeProvider clock)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);
    private readonly Slot _sonarr = new();
    private readonly Slot _radarr = new();

    /// <summary><paramref name="read"/> answers null when the server could not be read: the last list stays.</summary>
    internal async Task<ArrTitles> GetAsync(ArrIntegrationTarget target, (string Url, string ApiKey) server, Func<Task<ArrTitles?>> read)
    {
        var slot = SlotFor(target);
        await slot.Gate.WaitAsync();
        try
        {
            if (slot.Server != server)
            {
                slot.Server = server;
                slot.Titles = ArrTitles.Empty;
                slot.ValidUntil = default;
            }

            var version = Volatile.Read(ref slot.Version);
            if (slot.ReadVersion == version && clock.GetUtcNow() < slot.ValidUntil) return slot.Titles;

            var titles = await read();
            if (titles is not null) slot.Titles = titles;
            // The version from before the read: after an add during the read, the next call reads again.
            slot.ReadVersion = version;
            slot.ValidUntil = clock.GetUtcNow() + (titles is null ? RetryAfterFailure : Fresh);
            return slot.Titles;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    internal void Expire(ArrIntegrationTarget target) => Interlocked.Increment(ref SlotFor(target).Version);

    private Slot SlotFor(ArrIntegrationTarget target) => target == ArrIntegrationTarget.Radarr ? _radarr : _sonarr;

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public (string Url, string ApiKey) Server;
        public ArrTitles Titles = ArrTitles.Empty;
        public DateTimeOffset ValidUntil;
        public int Version;
        public int ReadVersion;
    }
}
