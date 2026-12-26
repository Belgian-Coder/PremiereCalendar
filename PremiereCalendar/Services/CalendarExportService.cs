using System.Globalization;
using System.Text;
using System.Text.Json;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

/// <summary>Deterministic, side-effect-free exports for the currently visible calendar items.</summary>
public static class CalendarExportService
{
    public static string ToIcs(
        IEnumerable<PremiereItem> items,
        string calendarName = "Premiere Calendar",
        DateTimeOffset? generatedAtUtc = null,
        TimeSpan? refreshInterval = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var stamp = (generatedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nCALSCALE:GREGORIAN\r\nMETHOD:PUBLISH\r\nPRODID:-//PremiereCalendar//Export//EN\r\n");
        sb.Append("X-WR-CALNAME:").Append(IcsEscape(calendarName)).Append("\r\n");
        if (refreshInterval is { } interval)
        {
            // How often a subscribed calendar should ask again.
            var duration = string.Create(CultureInfo.InvariantCulture, $"PT{(int)interval.TotalHours}H");
            sb.Append("REFRESH-INTERVAL;VALUE=DURATION:").Append(duration).Append("\r\nX-PUBLISHED-TTL:").Append(duration).Append("\r\n");
        }
        foreach (var item in items)
        {
            var uid = string.IsNullOrWhiteSpace(item.CanonicalId) ? $"{item.MediaType}:{item.TmdbId}:{item.PremiereDate:yyyyMMdd}" : item.CanonicalId;
            sb.Append("BEGIN:VEVENT\r\nUID:").Append(IcsEscape($"{uid}@premiere-calendar")).Append("\r\nDTSTAMP:")
                .Append(stamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\nDTSTART;VALUE=DATE:")
                .Append(item.PremiereDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\nDTEND;VALUE=DATE:")
                .Append(item.PremiereDate.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\nSUMMARY:")
                .Append(IcsEscape(EventName(item))).Append("\r\nDESCRIPTION:").Append(IcsEscape(Description(item))).Append("\r\nEND:VEVENT\r\n");
        }
        return FoldLines(sb.Append("END:VCALENDAR\r\n").ToString());
    }

    public static string ToCsv(IEnumerable<PremiereItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        // Excel reads a CSV file as UTF-8 only when it starts with this mark; without it "Amélie" becomes "AmÃ©lie".
        var sb = new StringBuilder("\uFEFFid,title,date,type,mediaType,tmdbId,url\r\n");
        foreach (var item in items)
            sb.AppendJoin(',', Csv(item.CanonicalId), Csv(item.Title), item.PremiereDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Csv(item.Type.ToString()), Csv(item.MediaType.ToString()), item.TmdbId.ToString(CultureInfo.InvariantCulture), Csv(item.TmdbUrl ?? item.ExternalUrl ?? "")).Append("\r\n");
        return sb.ToString();
    }

    public static string ToJson(IEnumerable<PremiereItem> items, JsonSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        return JsonSerializer.Serialize(items, options ?? JsonSerializerOptions.Web);
    }

    // RFC 5545 allows 75 bytes per line; a longer line goes on after a line break and a space. A letter is never cut in two.
    private static string FoldLines(string text)
    {
        const int maxBytes = 75;
        var result = new StringBuilder(text.Length + text.Length / 30);
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '\r' or '\n')
            {
                bytes = 0;
            }
            else if ((bytes += rune.Utf8SequenceLength) > maxBytes)
            {
                result.Append("\r\n ");
                bytes = 1 + rune.Utf8SequenceLength;
            }

            result.Append(rune.ToString());
        }

        return result.ToString();
    }

    // A phone calendar shows only the name, so it says what premieres.
    private static string EventName(PremiereItem item) => item.Type switch
    {
        // An unmatched release can be a later season that is new in this calendar.
        PremiereItemType.SeriesPremiere when item.SeasonNumber > 1
            => string.Create(CultureInfo.InvariantCulture, $"{item.Title} (season {item.SeasonNumber} premiere)"),
        PremiereItemType.SeriesPremiere => $"{item.Title} (series premiere)",
        PremiereItemType.SeriesEpisode when item.SeasonNumber is > 0 && item.EpisodeNumber is > 0
            => string.Create(CultureInfo.InvariantCulture, $"{item.Title} S{item.SeasonNumber:00}E{item.EpisodeNumber:00}"),
        PremiereItemType.SeriesEpisode => $"{item.Title} (new episode)",
        _ => item.Title
    };

    private static string Description(PremiereItem item) => string.Join("\n", new[]
    {
        item.SourceNames.Length > 0 ? $"Source: {string.Join(", ", item.SourceNames)}" : null,
        item.Overview,
        item.TmdbUrl ?? item.ExternalUrl
    }.Where(static x => !string.IsNullOrWhiteSpace(x)));
    private static string Csv(string value)
    {
        var safeValue = NeutralizeFormulas(value);
        return safeValue.AsSpan().ContainsAny(",;\t")
            || safeValue.Contains('"')
            || safeValue.Contains('\r')
            || safeValue.Contains('\n')
                ? $"\"{safeValue.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
                : safeValue;
    }

    // Spreadsheets with regional settings also split on semicolons, tabs and line breaks, even inside a quoted
    // field that does not start their cell, so a formula after any of them is neutralized like one at the start.
    private static string NeutralizeFormulas(string value)
    {
        var result = new StringBuilder(value.Length + 1);
        var atCellStart = true;
        foreach (var ch in value)
        {
            if (ch is ';' or '\t' or '\r' or '\n')
            {
                atCellStart = true;
            }
            else if (atCellStart && ch != '"' && !char.IsWhiteSpace(ch) && !char.IsControl(ch))
            {
                if (ch is '=' or '+' or '-' or '@')
                {
                    result.Append('\'');
                }

                atCellStart = false;
            }

            result.Append(ch);
        }

        return result.ToString();
    }

    private static string IcsEscape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(";", "\\;", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal).Replace("\r\n", "\\n", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\n", StringComparison.Ordinal);
}
