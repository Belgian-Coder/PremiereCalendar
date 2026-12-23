using System.Text.Json;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public sealed class CalendarPresetService
{
    public const string StorageKey = "Calendar.FilterPresets";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly IAppStateStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CalendarPresetService(IAppStateStore store, TimeProvider timeProvider)
    {
        _store = store;
        _timeProvider = timeProvider;
    }

    /// <summary>Runs a change of the stored list made elsewhere, with no preset saved or deleted in between.</summary>
    internal async Task RunExclusiveAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await change();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CalendarFilterPreset>> GetPresetsAsync(
        CalendarPageMode pageMode,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var presets = await LoadAsync(cancellationToken);
            return presets
                .Where(preset => preset.PageMode == pageMode)
                .OrderBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Saves the filters under a name. Returns null, and stores nothing, when the name is taken and
    /// <paramref name="replaceExisting"/> is false: the caller did not know about that preset.
    /// </summary>
    public async Task<CalendarFilterPreset?> SaveAsync(
        string name,
        CalendarPageMode pageMode,
        CalendarFilters filters,
        CancellationToken cancellationToken,
        bool replaceExisting = true)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var trimmedName = string.IsNullOrWhiteSpace(name) ? "Saved filters" : name.Trim();
            var presets = await LoadAsync(cancellationToken);
            var now = _timeProvider.GetUtcNow();
            var snapshot = CreatePresetSnapshot(filters, pageMode);
            var existingIndex = presets.FindIndex(preset =>
                preset.PageMode == pageMode && string.Equals(preset.Name, trimmedName, StringComparison.CurrentCultureIgnoreCase));
            if (existingIndex >= 0 && !replaceExisting) return null;
            var preset = existingIndex >= 0
                ? presets[existingIndex] with { Filters = snapshot, UpdatedUtc = now, Name = trimmedName }
                : new CalendarFilterPreset(Guid.NewGuid().ToString("N"), trimmedName, pageMode, snapshot, now, now);

            if (existingIndex >= 0)
            {
                presets[existingIndex] = preset;
            }
            else
            {
                presets.Add(preset);
            }

            await SaveAllAsync(presets, cancellationToken);
            return preset;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns the preset as it was stored, which can be newer than the one the caller shows.</summary>
    public async Task<CalendarFilterPreset?> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var presets = await LoadAsync(cancellationToken);
            var stored = presets.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.Ordinal));
            presets.RemoveAll(preset => string.Equals(preset.Id, id, StringComparison.Ordinal));
            await SaveAllAsync(presets, cancellationToken);
            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts a deleted preset back as it was. False when its name is in use again.</summary>
    public async Task<bool> RestoreAsync(CalendarFilterPreset preset, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var presets = await LoadAsync(cancellationToken);
            if (presets.Any(existing => existing.Id == preset.Id)) return true;
            if (presets.Any(existing => existing.PageMode == preset.PageMode
                && string.Equals(existing.Name, preset.Name, StringComparison.CurrentCultureIgnoreCase)))
            {
                return false;
            }

            presets.Add(preset);
            await SaveAllAsync(presets, cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static CalendarFilters CreatePresetSnapshot(CalendarFilters filters, CalendarPageMode pageMode)
    {
        var snapshot = CalendarFilterState.Clone(filters);
        snapshot.WeekStart = DateOnly.MinValue;
        snapshot.PriorityDate = null;
        CalendarFilterState.ApplyPageMode(snapshot, pageMode);
        CalendarFilterState.NormalizeForCalendar(snapshot);
        return snapshot;
    }

    private async Task<List<CalendarFilterPreset>> LoadAsync(CancellationToken cancellationToken)
    {
        var json = await _store.GetValueAsync(StorageKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CalendarFilterPreset>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Reads a stored or imported preset list; null when the text is not one.</summary>
    internal static List<CalendarFilterPreset>? TryRead(string json)
    {
        try { return JsonSerializer.Deserialize<List<CalendarFilterPreset>>(json, JsonOptions) is { } list && list.All(preset => preset is { Id: not null, Name: not null, Filters: not null }) ? list : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The name of <paramref name="preset"/>, numbered when another preset of the same page already has it.</summary>
    internal static string FreeName(CalendarFilterPreset preset, IEnumerable<CalendarFilterPreset> others)
    {
        var taken = others.Where(other => other.PageMode == preset.PageMode)
            .Select(other => other.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var name = preset.Name;
        for (var number = 2; taken.Contains(name); number++) name = $"{preset.Name} ({number})";
        return name;
    }

    internal static string Write(IEnumerable<CalendarFilterPreset> presets) => JsonSerializer.Serialize(presets, JsonOptions);

    private async Task SaveAllAsync(List<CalendarFilterPreset> presets, CancellationToken cancellationToken)
    {
        // Keep a list that cannot be read; saving would otherwise destroy it.
        if (await _store.GetValueAsync(StorageKey, cancellationToken) is { } stored
            && !string.IsNullOrWhiteSpace(stored) && TryRead(stored) is null)
            await _store.SetValueAsync("Unreadable." + StorageKey, stored, cancellationToken);

        var ordered = presets
            .OrderBy(preset => preset.PageMode)
            .ThenBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        await _store.SetValueAsync(StorageKey, JsonSerializer.Serialize(ordered, JsonOptions), cancellationToken);
    }
}
