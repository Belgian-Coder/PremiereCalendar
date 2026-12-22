using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using PremiereCalendar.Options;

namespace PremiereCalendar.Services;

public sealed class ImdbRatingsStore : IImdbRatingsStore
{
    private const string LastImportedUtcKey = "LastImportedUtc";
    private const string RatingCountKey = "RatingCount";
    private const string LastErrorKey = "LastError";

    private readonly AppDatabaseOptions _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private volatile bool _initialized;

    public ImdbRatingsStore(
        IOptions<AppDatabaseOptions> options)
    {
        _options = options.Value;
    }

    public async Task<ImdbRatingRecord?> GetByImdbIdAsync(string imdbId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return null;
        }

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ImdbId, AverageRating, VoteCount, ImportedAtUtc
            FROM ImdbRatings
            WHERE ImdbId = @imdbId
            """;
        DatabaseParameters.Add(command, "@imdbId", NormalizeImdbId(imdbId));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRating(reader) : null;
    }

    public async Task<IReadOnlyDictionary<string, ImdbRatingRecord>> GetByImdbIdsAsync(
        IReadOnlyCollection<string> imdbIds,
        CancellationToken cancellationToken)
    {
        var normalizedIds = imdbIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(NormalizeImdbId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedIds.Length == 0)
        {
            return new Dictionary<string, ImdbRatingRecord>(StringComparer.OrdinalIgnoreCase);
        }

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Every batch must see the same committed dataset if an import publishes
        // between queries.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var ratings = new Dictionary<string, ImdbRatingRecord>(normalizedIds.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var batch in normalizedIds.Chunk(400))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var parameterNames = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                parameterNames[index] = $"@id{index}";
                DatabaseParameters.Add(command, parameterNames[index], batch[index]);
            }

            command.CommandText = $"""
                SELECT ImdbId, AverageRating, VoteCount, ImportedAtUtc
                FROM ImdbRatings
                WHERE ImdbId IN ({string.Join(", ", parameterNames)})
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var rating = ReadRating(reader);
                ratings[rating.ImdbId] = rating;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return ratings;
    }

    public async Task ReplaceAllAsync(
        IEnumerable<ImdbRatingRecord> ratings,
        DateTimeOffset importedAtUtc,
        CancellationToken cancellationToken)
    {
        await ReplaceAllStreamingAsync(ToAsyncEnumerable(ratings, cancellationToken), importedAtUtc, cancellationToken);
    }

    public async Task<int> ReplaceAllStreamingAsync(
        IAsyncEnumerable<ImdbRatingRecord> ratings,
        DateTimeOffset importedAtUtc,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureInitializedAsync(cancellationToken);
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var count = await ReplacePostgresRatingsAsync(connection, transaction, ratings, importedAtUtc, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            await UpsertStateAsync(connection, transaction, LastImportedUtcKey, importedAtUtc.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
            await UpsertStateAsync(connection, transaction, RatingCountKey, count.ToString(CultureInfo.InvariantCulture), cancellationToken);
            await UpsertStateAsync(connection, transaction, LastErrorKey, "", cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return count;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<int> ReplacePostgresRatingsAsync(
        NpgsqlConnection connection,
        DbTransaction transaction,
        IAsyncEnumerable<ImdbRatingRecord> ratings,
        DateTimeOffset importedAtUtc,
        CancellationToken cancellationToken)
    {
        await using (var staging = connection.CreateCommand())
        {
            staging.Transaction = (NpgsqlTransaction)transaction;
            staging.CommandText = """
                CREATE TEMP TABLE ImdbRatingsImport (
                    Sequence INTEGER NOT NULL,
                    ImdbId TEXT NOT NULL,
                    AverageRating DOUBLE PRECISION NOT NULL,
                    VoteCount INTEGER NOT NULL
                ) ON COMMIT DROP
                """;
            await staging.ExecuteNonQueryAsync(cancellationToken);
        }

        // COPY streams through Npgsql's bounded buffer without a round trip per
        // rating. Keep the live tables untouched until the complete input is valid.
        var sequence = 0;
        await using (var copy = await connection.BeginBinaryImportAsync(
            "COPY ImdbRatingsImport (Sequence, ImdbId, AverageRating, VoteCount) FROM STDIN (FORMAT BINARY)", cancellationToken))
        {
            await foreach (var rating in ratings.WithCancellation(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rating.ImdbId)) continue;
                await copy.StartRowAsync(cancellationToken);
                await copy.WriteAsync(sequence, NpgsqlDbType.Integer, cancellationToken);
                await copy.WriteAsync(NormalizeImdbId(rating.ImdbId), NpgsqlDbType.Text, cancellationToken);
                await copy.WriteAsync(rating.AverageRating, NpgsqlDbType.Double, cancellationToken);
                await copy.WriteAsync(rating.VoteCount, NpgsqlDbType.Integer, cancellationToken);
                sequence++;
            }
            await copy.CompleteAsync(cancellationToken);
        }

        await using var publish = connection.CreateCommand();
        publish.Transaction = (NpgsqlTransaction)transaction;
        // A complete dataset publication can exceed the ordinary 30-second
        // lookup timeout. Keep it bounded while honoring caller cancellation.
        publish.CommandTimeout = 600;
        // DELETE preserves MVCC snapshots; TRUNCATE would block readers. The last
        // occurrence of a normalized ID wins.
        publish.CommandText = "DELETE FROM ImdbRatings";
        await publish.ExecuteNonQueryAsync(cancellationToken);
        publish.CommandText = """
            INSERT INTO ImdbRatings (ImdbId, AverageRating, VoteCount, ImportedAtUtc)
            SELECT DISTINCT ON (ImdbId) ImdbId, AverageRating, VoteCount, @importedAtUtc
            FROM ImdbRatingsImport
            ORDER BY ImdbId, Sequence DESC
            """;
        DatabaseParameters.Add(publish, "@importedAtUtc", importedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        // The number of saved ratings, without repeated rows: the next import is compared with it.
        return await publish.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ImdbRatingRecord ReadRating(DbDataReader reader)
    {
        return new ImdbRatingRecord(
            reader.GetString(0),
            ReadAverageRating(reader, 1),
            reader.GetInt32(2),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    // ImdbRatings.AverageRating is a PostgreSQL REAL (4-byte float). Widening it
    // directly turns a stored 7.6 into 7.599999904632568, so a ">= 7.6" score
    // filter would miss it. Read the float and widen its shortest round-trip
    // decimal form instead: every value the dataset holds (one decimal for IMDb,
    // and anything else a float can represent) comes back as the double it was
    // written from. Schema version 4 keeps the column type unchanged.
    internal static double ReadAverageRating(DbDataReader reader, int ordinal)
    {
        return WidenStoredRating(reader.GetFieldValue<float>(ordinal));
    }

    internal static double WidenStoredRating(float value)
    {
        if (!float.IsFinite(value)) return value;
        Span<char> buffer = stackalloc char[32];
        return value.TryFormat(buffer, out var written, "R", CultureInfo.InvariantCulture)
            ? double.Parse(buffer[..written], NumberStyles.Float, CultureInfo.InvariantCulture)
            : value;
    }

    private static async IAsyncEnumerable<ImdbRatingRecord> ToAsyncEnumerable(
        IEnumerable<ImdbRatingRecord> ratings,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var rating in ratings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return rating;
        }

        await Task.CompletedTask;
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 600;
        command.CommandText = "SELECT COUNT(*) FROM ImdbRatings";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<ImdbDatasetState> GetStateAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key, Value FROM ImdbDatasetState";

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return new ImdbDatasetState(
            GetDateTimeOffset(values, LastImportedUtcKey),
            GetInt(values, RatingCountKey),
            GetString(values, LastErrorKey));
    }

    public async Task SaveStateAsync(ImdbDatasetState state, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureInitializedAsync(cancellationToken);
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (DbTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await UpsertStateAsync(
                connection,
                transaction,
                LastImportedUtcKey,
                state.LastImportedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                cancellationToken);
            await UpsertStateAsync(
                connection,
                transaction,
                RatingCountKey,
                state.RatingCount.ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            await UpsertStateAsync(connection, transaction, LastErrorKey, state.LastError ?? "", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await DatabaseSchema.AssertCurrentAsync(connection, cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private static async Task UpsertStateAsync(
        DbConnection connection,
        DbTransaction transaction,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ImdbDatasetState (Key, Value, UpdatedUtc)
            VALUES (@key, @value, @updatedUtc)
            ON CONFLICT(Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedUtc = excluded.UpdatedUtc
            """;
        DatabaseParameters.Add(command, "@key", key);
        DatabaseParameters.Add(command, "@value", value);
        DatabaseParameters.Add(command, "@updatedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlConnection CreateConnection()
    {
        return DatabaseConnectionFactory.Create(_options);
    }

    private static string NormalizeImdbId(string imdbId)
    {
        return imdbId.Trim().ToLowerInvariant();
    }

    private static string? GetString(IReadOnlyDictionary<string, string> values, string key)
    {
        return values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    private static int GetInt(IReadOnlyDictionary<string, string> values, string key)
    {
        return values.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : 0;
    }

    private static DateTimeOffset? GetDateTimeOffset(IReadOnlyDictionary<string, string> values, string key)
    {
        return values.TryGetValue(key, out var value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var result)
                ? result
                : null;
    }
}
