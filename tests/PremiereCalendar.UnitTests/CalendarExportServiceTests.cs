using PremiereCalendar.Models;
using PremiereCalendar.Services;

namespace PremiereCalendar.UnitTests;

public sealed class CalendarExportServiceTests
{
    private static PremiereItem Item(string title = "A, Film") => new() { CanonicalId = "movie:1", MediaType = PremiereMediaType.Movie, TmdbId = 1, Title = title, PremiereDate = new DateOnly(2026, 8, 11), Overview = "line 1\nline 2" };

    [Fact]
    public void IcsUsesAllDayDatesAndEscapesText()
    {
        var ics = CalendarExportService.ToIcs([Item()], generatedAtUtc: new DateTimeOffset(2026, 8, 11, 12, 0, 0, TimeSpan.Zero));
        Assert.Contains("DTSTART;VALUE=DATE:20260811", ics);
        Assert.Contains("DTEND;VALUE=DATE:20260812", ics);
        Assert.Contains("DTSTAMP:20260811T120000Z", ics);
        Assert.Contains("SUMMARY:A\\, Film", ics);
        Assert.Contains("DESCRIPTION:line 1\\nline 2", ics);
    }

    [Theory]
    [InlineData(PremiereItemType.MovieFirstRelease, null, null, "SUMMARY:Show")]
    [InlineData(PremiereItemType.SeriesPremiere, 1, 1, "SUMMARY:Show (series premiere)")]
    [InlineData(PremiereItemType.SeriesPremiere, 3, null, "SUMMARY:Show (season 3 premiere)")]
    [InlineData(PremiereItemType.SeriesEpisode, 2, 1, "SUMMARY:Show S02E01")]
    [InlineData(PremiereItemType.SeriesEpisode, null, null, "SUMMARY:Show (new episode)")]
    public void IcsNamesWhatPremieresAndWhere(PremiereItemType type, int? season, int? episode, string summary)
    {
        var item = Item("Show") with { Type = type, SeasonNumber = season, EpisodeNumber = episode, SourceNames = ["Netflix", "HBO"] };
        var ics = CalendarExportService.ToIcs([item]);

        Assert.Contains(summary + "\r\n", ics);
        Assert.Contains("DESCRIPTION:Source: Netflix\\, HBO\\nline 1", ics);
    }

    [Fact]
    public void IcsBreaksLongLinesWithoutCuttingALetter()
    {
        var item = Item() with { Title = "Amélie", Overview = string.Concat(Enumerable.Repeat("Één café 日本 😀, ", 20)) };
        var ics = CalendarExportService.ToIcs([item]);

        Assert.All(ics.Split("\r\n"), line => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(line), 0, 75));
        Assert.DoesNotContain('\uFFFD', ics);
        Assert.Contains("DESCRIPTION:" + item.Overview.Replace(",", "\\,", StringComparison.Ordinal), ics.Replace("\r\n ", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void CsvStartsWithTheMarkThatExcelNeedsForAccents()
        => Assert.StartsWith("\uFEFFid,title,", CalendarExportService.ToCsv([Item("Amélie")]), StringComparison.Ordinal);

    [Fact]
    public void CsvQuotesCommasAndNewlines()
    {
        var csv = CalendarExportService.ToCsv([Item()]);
        Assert.Contains("\"A, Film\"", csv);
        Assert.Contains("movie:1", csv);
    }

    [Theory]
    [InlineData("Example;=1+1;End", "Example;'=1+1;End")]
    [InlineData("Example; =1+1", "Example; '=1+1")]
    [InlineData("Example\r\n=1+1;End", "Example\r\n'=1+1;End")]
    [InlineData("\r\n-1+2", "\r\n'-1+2")]
    [InlineData("Example\t@formula", "Example\t'@formula")]
    [InlineData("\t=cmd", "\t'=cmd")]
    [InlineData("\t +SUM(A1:A2)", "\t '+SUM(A1:A2)")]
    [InlineData("Movie; Part 2", "Movie; Part 2")]
    public void CsvNeutralizesFormulasAfterRegionalDelimiters(string title, string expected)
    {
        Assert.Contains($",\"{expected}\",", CalendarExportService.ToCsv([Item(title)]));
    }

    [Fact]
    public void JsonContainsCanonicalIdentity()
    {
        Assert.Contains("movie:1", CalendarExportService.ToJson([Item()]));
    }

    [Theory]
    [InlineData("=cmd")]
    [InlineData("+SUM(A1:A2)")]
    [InlineData("-1+2")]
    [InlineData("@formula")]
    public void CsvNeutralizesSpreadsheetFormulas(string title)
    {
        var csv = CalendarExportService.ToCsv([Item(title)]);
        Assert.Contains($"'{title}", csv);
    }

    [Theory]
    [InlineData(" =cmd", " '=cmd")]
    [InlineData("\u0000@formula", "\u0000'@formula")]
    public void CsvNeutralizesFormulasAfterLeadingBlanks(string title, string expected)
    {
        Assert.Contains($",{expected},", CalendarExportService.ToCsv([Item(title)]));
    }

    [Fact]
    public void CsvLeavesWhitespaceOnlyAndSafeTitlesUnprefixed()
    {
        var csv = CalendarExportService.ToCsv([Item("  Normal - Title")]);
        Assert.Contains(",  Normal - Title,", csv);
        Assert.DoesNotContain("'  Normal - Title", csv);
    }
}
