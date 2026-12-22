using System.Text.Json;
using System.Text.Json.Nodes;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>Puts the edits of one open Settings page on top of settings that may have changed since the page loaded them.</summary>
internal static class IntegrationSettingsMerge
{
    /// <summary>Takes from <paramref name="page"/> only what differs from <paramref name="loaded"/>; the rest is what is stored now.</summary>
    public static IntegrationSettings Apply(IntegrationSettings page, IntegrationSettings loaded, IntegrationSettings stored) =>
        Merge(ToNode(page), ToNode(loaded), ToNode(stored)).Deserialize<IntegrationSettings>()!;

    public static bool Same<T>(T left, T right) => JsonNode.DeepEquals(ToNode(left), ToNode(right));

    private static JsonNode ToNode<T>(T value) => JsonSerializer.SerializeToNode(value)!;

    private static JsonNode Merge(JsonNode page, JsonNode loaded, JsonNode stored)
    {
        var result = stored.DeepClone().AsObject();
        foreach (var (name, value) in page.AsObject())
        {
            if (JsonNode.DeepEquals(value, loaded[name])) continue;
            result[name] = value is JsonObject && loaded[name] is JsonObject before && stored[name] is JsonObject now
                ? Merge(value, before, now)
                : value?.DeepClone();
        }

        return result;
    }
}
