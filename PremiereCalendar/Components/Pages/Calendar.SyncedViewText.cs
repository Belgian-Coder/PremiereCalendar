using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public partial class Calendar
{
    private const int MaximumViewLineLength = 160;

    /// <summary>
    /// One readable line for a synced calendar address, for example "Week of 10 Aug · language EN, NL".
    /// Reads the address with the calendar's own parser, so both always understand it the same way.
    /// </summary>
    internal static string DescribeSyncedView(NavigationManager navigation, string relativeUrl)
    {
        // A stored row is shown only when the calendar would follow it.
        if (!ViewSyncUrlPolicy.TryNormalize(relativeUrl, out var normalized) || normalized is null)
        {
            return "This view cannot be read";
        }

        var uri = navigation.ToAbsoluteUri(normalized);
        // Never rendered: only holds the state the parser fills.
        var reader = new Calendar { Navigation = navigation, _pageMode = CalendarQueryCodec.ResolvePageMode(uri) };
        reader.ApplyQueryParameters(normalized);

        var query = QueryHelpers.ParseQuery(uri.Query);
        var week = new[] { "week", "day" }.Any(key => TryGet(query, key, out var value)
                && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            ? $"Week of {reader._filters.WeekStart.ToString("d MMM", CultureInfo.InvariantCulture)}"
            : "Current week";

        // An address that names no filter must not list the built-in defaults the parser starts from.
        IReadOnlyList<string> filters = FilterStorageQueryComposer.HasMeaningfulFilterQuery(uri.Query)
            ? CalendarFilterSummary.Describe(reader._filters, reader._pageMode)
            : [];
        if (filters.Count == 0)
        {
            return $"{week}, no filters";
        }

        // The row label already says Movies or Series.
        var mediaPrefix = reader._pageMode switch
        {
            CalendarPageMode.Movies => "Movie ",
            CalendarPageMode.Series => "Series ",
            _ => null
        };
        var line = string.Join(" · ", filters
            .Select(filter => mediaPrefix is not null && filter.StartsWith(mediaPrefix, StringComparison.Ordinal)
                ? filter[mediaPrefix.Length..]
                : filter)
            .Prepend(week));
        // A long search text must not fill the Settings page.
        if (line.Length <= MaximumViewLineLength) return line;
        // Never keep half of an emoji.
        var cut = char.IsHighSurrogate(line[MaximumViewLineLength - 1]) ? MaximumViewLineLength - 1 : MaximumViewLineLength;
        return string.Concat(line.AsSpan(0, cut), "…");
    }
}
