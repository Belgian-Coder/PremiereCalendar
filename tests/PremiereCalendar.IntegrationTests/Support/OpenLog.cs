using System.Text;

namespace PremiereCalendar.IntegrationTests.Support;

internal static class OpenLog
{
    /// <summary>Reads a log that the application still has open; File.ReadLines refuses that on Windows.</summary>
    public static IEnumerable<string> Lines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line) yield return line;
    }
}
