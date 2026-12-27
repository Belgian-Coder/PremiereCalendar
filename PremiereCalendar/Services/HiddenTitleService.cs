using System.Text.Json;
using System.Text.Json.Serialization;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>A movie or series the household does not want to see in the calendar.</summary>
public sealed record HiddenTitle(string Key, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateKey = null);

public sealed class HiddenTitleService(IAppStateStore store)
{
    public const string StorageKey = "Calendar.HiddenTitles";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The list changed; pages that are open on other devices read it again.</summary>
    public event Action? Changed;

    // An unverified series can already have a series-level TVDB ID.
    public static string KeyFor(PremiereItem item) => item.TmdbId > 0
        ? PremiereIdentity.CanonicalId(item.MediaType, item.TmdbId)
        : SeriesTvdbKey(item) ?? item.CanonicalId;

    private static string? SeriesTvdbKey(PremiereItem item)
        => item.MediaType == PremiereMediaType.Series && item.TvdbId is > 0 ? $"tvdb-series:{item.TvdbId}" : null;

    /// <summary>An unverified title gets another id once TMDb has it; its candidate key stays.</summary>
    public static HashSet<string> Keys(IEnumerable<HiddenTitle> titles)
        => titles.SelectMany(title => new[] { title.Key, title.CandidateKey }).OfType<string>().ToHashSet(StringComparer.Ordinal);

    public static bool IsHidden(PremiereItem item, IReadOnlySet<string> keys)
        => keys.Contains(KeyFor(item))
            || SeriesTvdbKey(item) is { } tvdbKey && keys.Contains(tvdbKey)
            || item.ExternalCandidateKey is { Length: > 0 } candidate && keys.Contains(candidate);

    public async Task<IReadOnlyList<HiddenTitle>> GetAsync(CancellationToken cancellationToken)
        => Read(await store.GetValueAsync(StorageKey, cancellationToken)) ?? [];

    public Task<IReadOnlyList<HiddenTitle>> HideAsync(PremiereItem item, CancellationToken cancellationToken)
    {
        var key = KeyFor(item);
        return ChangeAsync(titles => titles.Where(title => title.Key != key).Append(new HiddenTitle(key, item.Title, item.TmdbId > 0 ? null : item.ExternalCandidateKey)), cancellationToken);
    }

    public Task<IReadOnlyList<HiddenTitle>> ShowAsync(string key, CancellationToken cancellationToken)
        => ChangeAsync(titles => titles.Where(title => title.Key != key), cancellationToken);

    /// <summary>Runs a change of the stored list made elsewhere, with no title hidden or shown in between.</summary>
    internal async Task RunExclusiveAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await change(); }
        finally { _gate.Release(); }
        Changed?.Invoke();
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
        HiddenTitle[] changed;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await store.GetValueAsync(StorageKey, cancellationToken);
            var titles = Read(stored);
            // Keep a list that cannot be read; saving would otherwise destroy it.
            if (titles is null) await store.SetValueAsync("Unreadable." + StorageKey, stored!, cancellationToken);
            changed = change(titles ?? []).OrderBy(title => title.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            await store.SetValueAsync(StorageKey, Write(changed), cancellationToken);
        }
        finally { _gate.Release(); }

        Changed?.Invoke();
        return changed;
    }
}
