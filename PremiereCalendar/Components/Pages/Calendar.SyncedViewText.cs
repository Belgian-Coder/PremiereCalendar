using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.Components.Pages;

public partial class Calendar
{
    /// <summary>
    /// One readable line for a synced calendar address, for example "Week of 10 Aug · language EN, NL".
    /// Reads the address with the calendar's own parser, so both always understand it the same way.
    /// </summary>
    internal static string DescribeSyncedView(NavigationManager navigation, string relativeUrl)
    {
        var uri = navigation.ToAbsoluteUri(relativeUrl);
        // Never rendered: only holds the state the parser fills.
        var reader = new Calendar { Navigation = navigation, _pageMode = CalendarQueryCodec.ResolvePageMode(uri) };
        reader.ApplyQueryParameters(relativeUrl);

        var query = QueryHelpers.ParseQuery(uri.Query);
        var week = query.ContainsKey("week") || query.ContainsKey("day")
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
        return string.Join(" · ", filters
            .Select(filter => mediaPrefix is not null && filter.StartsWith(mediaPrefix, StringComparison.Ordinal)
                ? filter[mediaPrefix.Length..]
                : filter)
            .Prepend(week));
    }
}
