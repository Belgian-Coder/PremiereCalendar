using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PremiereCalendar.Models;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public interface ISimklLibrary
{
    /// <summary>The stored marks, without a request to SIMKL. Never throws except on cancellation.</summary>
    Task<SimklMarks> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Syncs when due and returns the current marks: the same instance while nothing changed.</summary>
    Task<SimklMarks> RefreshAsync();

    /// <summary>How the syncs of the saved account went, or null before the first try. Never throws except on cancellation.</summary>
    Task<SimklSyncStatus?> ReadStatusAsync(CancellationToken cancellationToken);
}

public sealed record SimklSyncStatus(bool Failed, DateTimeOffset? LastSyncedUtc);

/// <summary>Which titles are on the user's SIMKL list. Immutable: a changed list is a new instance.</summary>
public sealed class SimklMarks
{
    public static SimklMarks Empty { get; } = new([]);

    private readonly Dictionary<(bool Movie, int Tmdb), string> _byTmdb = [];
    private readonly Dictionary<(bool Movie, string Imdb), string> _byImdb = [];

    internal SimklMarks(IEnumerable<SimklEntry> entries)
    {
        // One title can be listed more than once (anime per season): the most active status counts.
        foreach (var entry in entries.OrderBy(entry => Rank(entry.Status)))
        {
            if (Label(entry.Status) is not { } label) continue;
            if (entry.TmdbId is > 0) _byTmdb.TryAdd((entry.Movie, entry.TmdbId.Value), label);
            if (!string.IsNullOrWhiteSpace(entry.ImdbId)) _byImdb.TryAdd((entry.Movie, entry.ImdbId.ToLowerInvariant()), label);
        }
    }

    public string? For(PremiereItem item)
    {
        var movie = item.MediaType == PremiereMediaType.Movie;
        if (item.TmdbId > 0 && _byTmdb.TryGetValue((movie, item.TmdbId), out var label)) return label;
        return !string.IsNullOrWhiteSpace(item.ImdbId) && _byImdb.TryGetValue((movie, item.ImdbId.ToLowerInvariant()), out label)
            ? label : null;
    }

    private static int Rank(string? status) => status switch
    {
        "watching" => 0, "hold" => 1, "plantowatch" => 2, "completed" => 3, _ => 4
    };

    private static string? Label(string? status) => status switch
    {
        "watching" => "Watching",
        "hold" => "On hold",
        "plantowatch" => "Plan to watch",
        "completed" => "Completed",
        "dropped" => "Dropped",
        _ => null
    };
}

internal sealed record SimklEntry(string List, long SimklId, int? TmdbId, string? ImdbId, bool Movie, string? Status);

// One stored value, so the entries and the activity times they belong to are always saved together.
internal sealed record SimklLibraryState(
    string Owner,
    DateTimeOffset? CheckedUtc = null,
    int Failures = 0,
    string? ActivitiesAll = null,
    string? Removed = null,
    SimklEntry[]? Entries = null,
    DateTimeOffset? SyncedUtc = null);

public sealed class SimklLibraryService(
    IHttpClientFactory clients,
    IIntegrationSettingsStore settingsStore,
    IAppStateStore appState,
    IOptions<SimklOptions> options,
    TimeProvider clock,
    ILogger<SimklLibraryService> logger,
    AdaptiveProviderPolicy? providerPolicy = null) : ISimklLibrary
{
    public const string HttpClientName = "simkl-account";
    internal const string StateKey = "simkl:library:v1";
    private static readonly string[] Lists = ["shows", "movies", "anime"];
    private static readonly TimeSpan MaximumPause = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot? _snapshot;

    private sealed record Snapshot(SimklLibraryState State, SimklMarks Marks);

    public async Task<SimklMarks> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await ConfiguredSettingsAsync(cancellationToken);
            if (settings is null) return SimklMarks.Empty;
            var owner = Owner(settings);
            var snapshot = _snapshot ?? await LoadAsync(owner, cancellationToken);
            return snapshot.State.Owner == owner ? snapshot.Marks : SimklMarks.Empty;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The stored SIMKL list could not be read.");
            return SimklMarks.Empty;
        }
    }

    public async Task<SimklSyncStatus?> ReadStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await ConfiguredSettingsAsync(cancellationToken);
            if (settings is null) return null;
            var owner = Owner(settings);
            var state = (_snapshot ?? await LoadAsync(owner, cancellationToken)).State;
            return state.Owner == owner && state.CheckedUtc is not null ? new(state.Failures > 0, LastSynced(state)) : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The SIMKL sync status could not be read.");
            return null;
        }
    }

    // A state saved before SyncedUtc existed: without failures, the last check was the last good sync.
    private static DateTimeOffset? LastSynced(SimklLibraryState state) =>
        state.SyncedUtc ?? (state.Failures == 0 ? state.CheckedUtc : null);

    public async Task<SimklMarks> RefreshAsync()
    {
        // Shared by every open page, so no page's cancellation ends it; the HTTP client has the deadline.
        await _gate.WaitAsync();
        string? owner = null;
        try
        {
            var settings = await ConfiguredSettingsAsync(CancellationToken.None);
            if (settings is null) return SimklMarks.Empty;
            owner = Owner(settings);
            var snapshot = _snapshot;
            if (snapshot is null || snapshot.State.Owner != owner) snapshot = await LoadAsync(owner, CancellationToken.None);
            var state = snapshot.State.Owner == owner ? snapshot.State : new SimklLibraryState(owner);
            var marks = snapshot.State.Owner == owner ? snapshot.Marks : SimklMarks.Empty;

            var now = clock.GetUtcNow();
            var minimum = TimeSpan.FromMinutes(Math.Max(0, settings.MinimumActivityCheckMinutes ?? options.Value.MinimumActivityCheckMinutes));
            var pause = state.Failures == 0 ? minimum
                : TimeSpan.FromMinutes(Math.Min(MaximumPause.TotalMinutes, 30d * Math.Pow(2, Math.Min(state.Failures - 1, 10))));
            if (state.CheckedUtc is { } checkedUtc && now >= checkedUtc && now - checkedUtc < pause) return marks;

            // A token that was never tried must not wait for the pause of the one it replaced.
            if (state.CheckedUtc is null && providerPolicy is not null)
                await providerPolicy.ClearAccessDenialAsync(HttpClientName);
            var synced = await SyncAsync(state, settings);
            var next = synced is null
                ? state with { CheckedUtc = now, Failures = state.Failures + 1, SyncedUtc = LastSynced(state) }
                : synced with { CheckedUtc = now, Failures = 0, SyncedUtc = now };
            if (synced is not null && !(synced.Entries ?? []).SequenceEqual(state.Entries ?? []))
                marks = new SimklMarks(synced.Entries ?? []);
            _snapshot = new(next, marks);
            await appState.SetValueAsync(StateKey, JsonSerializer.Serialize(next), CancellationToken.None);
            return marks;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The SIMKL list could not be synced.");
            return _snapshot is { } kept && (owner is null || kept.State.Owner == owner) ? kept.Marks : SimklMarks.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Null when anything could not be read: the stored list and its activity times then stay as they are.
    private async Task<SimklLibraryState?> SyncAsync(SimklLibraryState state, SimklSourceSettings settings)
    {
        var activities = await GetAsync("sync/activities", settings, small: true);
        if (activities is null || !TryReadActivities(activities, out var all, out var removed)) return null;
        if (state.ActivitiesAll is null)
        {
            var entries = new List<SimklEntry>();
            foreach (var list in Lists)
            {
                if (await PullAsync($"sync/all-items/{list}?extended=ids_only", list, settings) is not { } pulled) return null;
                entries.AddRange(pulled);
            }
            return state with { ActivitiesAll = all, Removed = removed, Entries = entries.ToArray() };
        }

        if (state.ActivitiesAll == all) return state;
        // The stored list can name an entry twice; the last one counts.
        var merged = new Dictionary<(string, long), SimklEntry>();
        foreach (var entry in state.Entries ?? []) merged[(entry.List, entry.SimklId)] = entry;
        var delta = await PullAsync($"sync/all-items/?date_from={Uri.EscapeDataString(state.ActivitiesAll)}&extended=ids_only", null, settings);
        if (delta is null) return null;
        foreach (var entry in delta)
        {
            var key = (entry.List, entry.SimklId);
            merged[key] = entry.Status is null && merged.TryGetValue(key, out var old) ? entry with { Status = old.Status } : entry;
        }

        // A delta never names what was removed; only the full list of ids does.
        if (state.Removed != removed)
        {
            var current = await PullAsync("sync/all-items?extended=simkl_ids_only", null, settings);
            if (current is null) return null;
            var ids = current.Select(entry => (entry.List, entry.SimklId)).ToHashSet();
            foreach (var key in merged.Keys.Where(key => !ids.Contains(key)).ToArray()) merged.Remove(key);
        }

        return state with { ActivitiesAll = all, Removed = removed, Entries = merged.Values.ToArray() };
    }

    private async Task<List<SimklEntry>?> PullAsync(string path, string? onlyList, SimklSourceSettings settings)
    {
        var json = await GetAsync(path, settings, small: false);
        var entries = json is null ? null : ParseEntries(json, onlyList);
        if (json is not null && entries is null) logger.LogWarning("SIMKL answered the list request in an unknown form.");
        return entries;
    }

    private async Task<string?> GetAsync(string path, SimklSourceSettings settings, bool small)
    {
        var parameters = $"client_id={Uri.EscapeDataString(settings.ClientId.Trim())}"
            + $"&app-name={Uri.EscapeDataString(Parameter(options.Value.AppName, "premiere-calendar"))}"
            + $"&app-version={Uri.EscapeDataString(Parameter(options.Value.AppVersion, "1.0"))}";
        using var request = new HttpRequestMessage(HttpMethod.Get, path + (path.Contains('?') ? "&" : "?") + parameters);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AccessToken.Trim());
        request.Headers.Add("simkl-api-key", settings.ClientId.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!small) request.Options.Set(ProviderRequestOptions.MaxResponseBytes, ProviderResponseLimits.LibraryPullMaxBytes);
        try
        {
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync();
            logger.LogWarning("SIMKL refused a list request with status {StatusCode}.", (int)response.StatusCode);
            return null;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "A SIMKL list request failed.");
            return null;
        }
    }

    private static bool TryReadActivities(string json, out string all, out string removed)
    {
        all = removed = "";
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "all") is not { Length: > 0 } value) return false;
            all = value;
            removed = string.Join('|', new[] { "tv_shows", "movies", "anime" }.Select(block =>
                root.TryGetProperty(block, out var element) && element.ValueKind == JsonValueKind.Object
                    ? Text(element, "removed_from_list") : null));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Null when the answer has content but not one usable entry: saving that as an empty list would lose every mark.
    internal static List<SimklEntry>? ParseEntries(string json, string? onlyList)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Null
                || root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0) return [];
            if (root.ValueKind != JsonValueKind.Object) return null;
            var entries = new List<SimklEntry>();
            var unread = false;
            foreach (var property in root.EnumerateObject())
            {
                if (!Lists.Contains(property.Name) || property.Value.ValueKind != JsonValueKind.Array) return null;
                var list = onlyList ?? property.Name;
                foreach (var element in property.Value.EnumerateArray())
                {
                    if (ParseEntry(element, list) is { } entry) entries.Add(entry);
                    else unread = true;
                }
            }
            return unread && entries.Count == 0 ? null : entries;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SimklEntry? ParseEntry(JsonElement element, string list)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var title = element.TryGetProperty("movie", out var nested) || element.TryGetProperty("show", out nested) ? nested : element;
        if (title.ValueKind != JsonValueKind.Object || !title.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Object
            || !long.TryParse(Text(ids, "simkl") ?? Text(ids, "simkl_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var simklId))
            return null;
        int? tmdb = int.TryParse(Text(ids, "tmdb"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : null;
        var animeType = list == "anime" ? Text(element, "anime_type")?.ToLowerInvariant() : null;
        var movie = list == "movies" || animeType == "movie";
        // TMDb numbers films and series apart. An OVA or special can be either, so only its IMDb ID is safe.
        if (list == "anime" && animeType is not ("movie" or "tv")) tmdb = null;
        return new(list, simklId, tmdb, Text(ids, "imdb"), movie, Text(element, "status")?.ToLowerInvariant());
    }

    // SIMKL sends ids as numbers in some places and as text in others.
    private static string? Text(JsonElement element, string name) => !element.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString()
        : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;

    private async Task<Snapshot> LoadAsync(string owner, CancellationToken cancellationToken)
    {
        SimklLibraryState? state = null;
        try
        {
            if (await appState.GetValueAsync(StateKey, cancellationToken) is { Length: > 0 } json)
                state = JsonSerializer.Deserialize<SimklLibraryState>(json);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "The stored SIMKL list is unreadable and is read again.");
        }

        var snapshot = state?.Owner == owner
            ? new Snapshot(state, new SimklMarks(state.Entries ?? []))
            : new Snapshot(new SimklLibraryState(owner), SimklMarks.Empty);
        _snapshot = snapshot;
        return snapshot;
    }

    private async Task<SimklSourceSettings?> ConfiguredSettingsAsync(CancellationToken cancellationToken)
    {
        var settings = (await settingsStore.GetAsync(cancellationToken)).Sources.Simkl;
        return settings.Enabled && !string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(settings.AccessToken)
            ? settings : null;
    }

    // Tells one account's list from another's without storing the token a second time.
    private static string Owner(SimklSourceSettings settings) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(settings.ClientId.Trim() + "\n" + settings.AccessToken.Trim())));

    private static string Parameter(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
