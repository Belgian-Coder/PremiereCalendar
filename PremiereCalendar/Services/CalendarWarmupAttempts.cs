using System.Collections.Concurrent;

namespace PremiereCalendar.Services;

/// <summary>
/// Remembers which warm-up windows did not finish. While a source keeps failing, each failed window waits longer, so
/// the windows and profiles after it get their turn as well.
/// </summary>
public sealed class CalendarWarmupAttempts
{
    private const int LongestWaitFactor = 4;
    private readonly ConcurrentDictionary<(string Profile, DateOnly Start, DateOnly End), (DateTimeOffset At, int Count)> _failed = new();

    public bool MustWait(string profileKey, CalendarWarmupWindow window, DateTimeOffset nowUtc, TimeSpan wait) =>
        _failed.TryGetValue((profileKey, window.Start, window.End), out var last)
        && nowUtc - last.At < wait * Math.Min(last.Count, LongestWaitFactor);

    public void Record(string profileKey, CalendarWarmupWindow window, DateTimeOffset nowUtc, bool completed)
    {
        var key = (profileKey, window.Start, window.End);
        if (completed) _failed.TryRemove(key, out _);
        else _failed.AddOrUpdate(key, (nowUtc, 1), (_, last) => (nowUtc, IsOld(last.At) ? 1 : last.Count + 1));

        foreach (var (old, last) in _failed)
        {
            if (IsOld(last.At)) _failed.TryRemove(old, out _);
        }

        bool IsOld(DateTimeOffset at) => nowUtc - at > TimeSpan.FromDays(1);
    }
}
