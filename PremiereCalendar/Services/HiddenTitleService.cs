using System.Text.Json;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>A movie or series the household does not want to see in the calendar.</summary>
public sealed record HiddenTitle(string Key, string Name);

public sealed class HiddenTitleService(IAppStateStore store)
{
    public const string StorageKey = "Calendar.HiddenTitles";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    // A whole series is hidden, so its later episodes stay hidden. A title without a TMDb number has only its own id.
    public static string KeyFor(PremiereItem item) => item.TmdbId > 0
        ? PremiereIdentity.CanonicalId(item.MediaType, item.TmdbId)
        : item.CanonicalId;

    public async Task<IReadOnlyList<HiddenTitle>> GetAsync(CancellationToken cancellationToken)
        => Read(await store.GetValueAsync(StorageKey, cancellationToken)) ?? [];

    public Task<IReadOnlyList<HiddenTitle>> HideAsync(PremiereItem item, CancellationToken cancellationToken)
    {
        var key = KeyFor(item);
        return ChangeAsync(titles => titles.Where(title => title.Key != key).Append(new HiddenTitle(key, item.Title)), cancellationToken);
    }

    public Task<IReadOnlyList<HiddenTitle>> ShowAsync(string key, CancellationToken cancellationToken)
        => ChangeAsync(titles => titles.Where(title => title.Key != key), cancellationToken);

    /// <summary>Runs a change of the stored list made elsewhere, with no title hidden or shown in between.</summary>
    internal async Task RunExclusiveAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await change(); }
        finally { _gate.Release(); }
    }

    /// <summary>Reads a stored or imported list; null when the text is not one.</summary>
    internal static List<HiddenTitle>? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<HiddenTitle>>(json, JsonOptions) is { } list
                && list.All(title => title is { Key: not null, Name: not null }) ? list : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string Write(IEnumerable<HiddenTitle> titles) => JsonSerializer.Serialize(titles, JsonOptions);

    private async Task<IReadOnlyList<HiddenTitle>> ChangeAsync(
        Func<IEnumerable<HiddenTitle>, IEnumerable<HiddenTitle>> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await store.GetValueAsync(StorageKey, cancellationToken);
            var titles = Read(stored);
            // Keep a list that cannot be read; saving would otherwise destroy it.
            if (titles is null) await store.SetValueAsync("Unreadable." + StorageKey, stored!, cancellationToken);
            var changed = change(titles ?? []).OrderBy(title => title.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            await store.SetValueAsync(StorageKey, Write(changed), cancellationToken);
            return changed;
        }
        finally { _gate.Release(); }
    }
}
