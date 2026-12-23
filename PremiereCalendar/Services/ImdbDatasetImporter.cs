using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class ImdbDatasetImporter : IImdbDatasetImporter
{
    private const int DownloadBufferSize = 64 * 1024;
    private static readonly TimeSpan StaleDownloadAge = TimeSpan.FromHours(24);
    private const string DownloadFilePrefix = "imdb-ratings-";
    private const string DownloadFileSuffix = ".tmp";

    private readonly HttpClient _httpClient;
    private readonly IImdbRatingsStore _ratingsStore;
    private readonly ImdbDatasetOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ImdbDatasetImporter> _logger;
    private readonly string _downloadDirectory;

    public ImdbDatasetImporter(
        HttpClient httpClient,
        IImdbRatingsStore ratingsStore,
        IOptions<ImdbDatasetOptions> options,
        TimeProvider timeProvider,
        ILogger<ImdbDatasetImporter> logger,
        IWebHostEnvironment? environment = null)
    {
        _httpClient = httpClient;
        _ratingsStore = ratingsStore;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _downloadDirectory = ResolveDownloadDirectory(_options.DownloadDirectory, environment);
    }

    public async Task<int> ImportRatingsAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return 0;
        }

        var importedAtUtc = _timeProvider.GetUtcNow();
        try
        {
            if (_options.MaxDownloadBytes <= 0)
            {
                throw new InvalidOperationException("IMDb dataset MaxDownloadBytes must be greater than zero.");
            }

            RemoveStaleDownloadFiles(cancellationToken);
            await using var compressedDataset = CreateCompressedDatasetFile();
            await DownloadCompressedDatasetAsync(compressedDataset, _options.MaxDownloadBytes, cancellationToken);

            // The HTTP response owns the adaptive provider lease and its total deadline.
            // It is disposed after the compressed file reaches EOF, before slower database imports begin.
            await EnsureCompleteAsync(compressedDataset, cancellationToken);
            compressedDataset.Position = 0;
            using var gzip = new GZipStream(compressedDataset, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(gzip);
            var savedCount = await _ratingsStore.CountAsync(cancellationToken);
            var count = await _ratingsStore.ReplaceAllStreamingAsync(
                ReadRatingsAsync(reader, importedAtUtc, savedCount, cancellationToken),
                importedAtUtc,
                cancellationToken);
            _logger.LogInformation("Imported {Count} IMDb title ratings.", count);
            return count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "IMDb ratings dataset import failed.");
            try
            {
                var state = await _ratingsStore.GetStateAsync(CancellationToken.None);
                await _ratingsStore.SaveStateAsync(
                    state with { LastError = ex.Message },
                    CancellationToken.None);
            }
            catch (Exception stateException)
            {
                _logger.LogWarning(stateException, "Could not save IMDb dataset import failure state.");
            }

            throw;
        }
    }

    private async Task DownloadCompressedDatasetAsync(
        FileStream destination,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            _options.RatingsUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maximumBytes)
        {
            throw new InvalidDataException(
                $"IMDb dataset download exceeded the configured {maximumBytes} byte limit.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);
        try
        {
            long bytesCopied = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, DownloadBufferSize), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (bytesCopied > maximumBytes - read)
                {
                    throw new InvalidDataException(
                        $"IMDb dataset download exceeded the configured {maximumBytes} byte limit.");
                }

                bytesCopied += read;
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            await destination.FlushAsync(cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private FileStream CreateCompressedDatasetFile()
    {
        Directory.CreateDirectory(_downloadDirectory);
        var path = Path.Combine(_downloadDirectory, $"{DownloadFilePrefix}{Guid.NewGuid():N}{DownloadFileSuffix}");
        return new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            DownloadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
    }

    private void RemoveStaleDownloadFiles(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_downloadDirectory))
        {
            return;
        }

        var cutoffUtc = (_timeProvider.GetUtcNow() - StaleDownloadAge).UtcDateTime;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_downloadDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsOwnedDownloadFile(path))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoffUtc)
                    {
                        File.Delete(path);
                    }
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Could not remove stale IMDb dataset scratch file {Path}.", path);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogDebug(ex, "Could not remove stale IMDb dataset scratch file {Path}.", path);
                }
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Could not enumerate IMDb dataset scratch files in {Directory}.", _downloadDirectory);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "Could not enumerate IMDb dataset scratch files in {Directory}.", _downloadDirectory);
        }
    }

    private static bool IsOwnedDownloadFile(string path)
    {
        var fileName = Path.GetFileName(path);
        if (fileName.Length != DownloadFilePrefix.Length + 32 + DownloadFileSuffix.Length
            || !fileName.StartsWith(DownloadFilePrefix, StringComparison.Ordinal)
            || !fileName.EndsWith(DownloadFileSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var id = fileName.Substring(DownloadFilePrefix.Length, 32);
        return Guid.TryParseExact(id, "N", out _);
    }

    private static string ResolveDownloadDirectory(string? configuredPath, IWebHostEnvironment? environment)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath) ? "App_Data/tmp/imdb" : configuredPath;
        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        var root = string.IsNullOrWhiteSpace(environment?.ContentRootPath)
            ? Path.Combine(Path.GetTempPath(), "PremiereCalendar")
            : environment.ContentRootPath;
        return Path.GetFullPath(Path.Combine(root, path));
    }

    /// <summary>
    /// Parses one tab-separated <c>tconst averageRating numVotes</c> row without splitting the line.
    /// Rows with fewer than three fields, a blank id, or an unparsable rating or vote count are rejected;
    /// extra trailing fields are ignored and the id is trimmed.
    /// </summary>
    internal static bool TryParseRating(
        ReadOnlySpan<char> line,
        DateTimeOffset importedAtUtc,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ImdbRatingRecord? record)
    {
        record = null;
        var idEnd = line.IndexOf('\t');
        if (idEnd < 0)
        {
            return false;
        }

        var remaining = line[(idEnd + 1)..];
        var ratingEnd = remaining.IndexOf('\t');
        if (ratingEnd < 0)
        {
            return false;
        }

        var id = line[..idEnd];
        var rating = remaining[..ratingEnd];
        var votes = remaining[(ratingEnd + 1)..];
        var votesEnd = votes.IndexOf('\t');
        if (votesEnd >= 0)
        {
            votes = votes[..votesEnd];
        }

        if (id.IsWhiteSpace()
            || !double.TryParse(rating, NumberStyles.Float, CultureInfo.InvariantCulture, out var averageRating)
            || !int.TryParse(votes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var voteCount))
        {
            return false;
        }

        record = new ImdbRatingRecord(new string(id.Trim()), averageRating, voteCount, importedAtUtc);
        return true;
    }

    /// <summary>
    /// A gzip file ends with the size of its content. The unpacker accepts a file whose end is missing, so that size is
    /// compared here, before any saved rating is replaced.
    /// </summary>
    private static async Task EnsureCompleteAsync(Stream compressed, CancellationToken cancellationToken)
    {
        var expected = new byte[4];
        if (compressed.Length > expected.Length)
        {
            compressed.Position = compressed.Length - expected.Length;
            await compressed.ReadExactlyAsync(expected, cancellationToken);
        }

        compressed.Position = 0;
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        var buffer = new byte[81920];
        uint size = 0;
        int read;
        while ((read = await gzip.ReadAsync(buffer, cancellationToken)) > 0) size = unchecked(size + (uint)read);

        if (size != BinaryPrimitives.ReadUInt32LittleEndian(expected))
            throw new InvalidDataException("IMDb ratings dataset is incomplete. The saved ratings are kept.");
    }

    private static async IAsyncEnumerable<ImdbRatingRecord> ReadRatingsAsync(
        StreamReader reader,
        DateTimeOffset importedAtUtc,
        int savedCount,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Another IMDb file (names, episodes) must not replace the ratings, however many rows it has.
        if (await reader.ReadLineAsync(cancellationToken) is not { } header
            || !header.Trim().Equals("tconst\taverageRating\tnumVotes", StringComparison.Ordinal))
            throw new InvalidDataException("IMDb ratings dataset has no ratings header, so no usable ratings. The saved ratings are kept.");

        var count = 0;
        // One bit for each title number (16 MB), so a repeated row does not hide a missing one.
        var seen = new BitArray(1 << 27);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!TryParseRating(line, importedAtUtc, out var record)
                || !record.ImdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (int.TryParse(record.ImdbId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number < seen.Length && !seen[number])
            {
                seen[number] = true;
                count++;
            }

            yield return record;
        }

        // The import replaces every saved rating, so an empty, cut-off or changed dataset must fail instead of removing them.
        // IMDb adds titles every day; a dataset that lost more than 2% of them is not complete.
        if (count == 0 || count < savedCount * 0.98)
            throw new InvalidDataException($"IMDb ratings dataset contained only {count} usable ratings; {savedCount} are saved.");
    }
}
