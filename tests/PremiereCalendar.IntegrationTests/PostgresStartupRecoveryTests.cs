using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PremiereCalendar.Services;

namespace PremiereCalendar.IntegrationTests;

public sealed partial class PostgresPersistenceTests
{
    [Fact]
    public async Task PostgreSqlStartupRecoversAfterConnectionRefusalAndStopsRetryingAfterSuccess()
    {
        // Schema is created by the recovery attempt itself, once the connection works again.
        using var database = await PostgresTestDatabase.CreateAsync(initializeSchema: false);
        var options = database.Options;
        var reachableConnectionString = options.Value.ConnectionString;
        options.Value.ConnectionString = new NpgsqlConnectionStringBuilder(reachableConnectionString)
        {
            Host = "127.0.0.1", Port = 1, Pooling = false
        }.ConnectionString;
        options.Value.RecoveryRetrySeconds = 1;
        options.Value.RecoveryMaximumRetrySeconds = 1;
        var recovery = new DatabaseRecoveryState();
        var postgres = new PostgresDatabaseInitializer(options, recovery, TimeProvider.System,
            NullLogger<PostgresDatabaseInitializer>.Instance, new PremiereTelemetry());
        using var hosted = new DatabaseInitializerHostedService(options, postgres);
        await hosted.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.False(recovery.Snapshot.IsHealthy);
            Assert.True(postgres.RetryPending);
            options.Value.ConnectionString = reachableConnectionString;
            await recovery.WaitUntilHealthyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(postgres.RetryPending);
            Assert.Equal(DatabaseSchema.CurrentVersion, recovery.Snapshot.CurrentVersion);
        }
        finally { await hosted.StopAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task PostgreSqlConnectionThatIsLostDuringAMigrationIsTriedAgain()
    {
        using var database = await PostgresTestDatabase.CreateAsync(initializeSchema: false);
        await using var connection = await database.OpenAsync(TestContext.Current.CancellationToken);
        // The history table exists once the migrations start, so the first statement of a migration ends its own connection.
        await using var fault = new NpgsqlCommand("""
            CREATE FUNCTION lose_connection() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF to_regclass('schemamigrations') IS NOT NULL THEN PERFORM pg_terminate_backend(pg_backend_pid()); END IF;
            END $$;
            CREATE EVENT TRIGGER lose_connection ON ddl_command_start EXECUTE FUNCTION lose_connection();
            """, connection);
        await fault.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var recovery = new DatabaseRecoveryState();
        var postgres = new PostgresDatabaseInitializer(database.Options, recovery, TimeProvider.System,
            NullLogger<PostgresDatabaseInitializer>.Instance, new PremiereTelemetry());

        await postgres.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.True(postgres.RetryPending);
        Assert.False(recovery.Snapshot.IsHealthy);

        fault.CommandText = "DROP EVENT TRIGGER lose_connection";
        await fault.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await postgres.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.False(postgres.RetryPending);
        Assert.True(recovery.Snapshot.IsHealthy, recovery.Snapshot.Message);
    }

    [Fact]
    public async Task PostgreSqlUnsupportedSchemaFailsWithoutBeingClassifiedAsTransient()
    {
        await using var connection = await _database.OpenAsync(TestContext.Current.CancellationToken);
        await using var newer = new NpgsqlCommand("INSERT INTO SchemaMigrations (Version,Name,Checksum,AppliedUtc) VALUES (@version,'unsupported','unsupported','2026-11-05T00:00:00Z')", connection);
        newer.Parameters.AddWithValue("version", DatabaseSchema.CurrentVersion + 1);
        await newer.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var recovery = new DatabaseRecoveryState();
        var postgres = new PostgresDatabaseInitializer(_database.Options, recovery, TimeProvider.System,
            NullLogger<PostgresDatabaseInitializer>.Instance, new PremiereTelemetry());
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.InitializeAsync(TestContext.Current.CancellationToken));
        Assert.False(postgres.RetryPending);
        Assert.False(recovery.Snapshot.IsHealthy);
    }

    [Fact]
    public async Task PostgreSqlCorruptMigrationHistoryFailsWithoutRetry()
    {
        await using var connection = await _database.OpenAsync(TestContext.Current.CancellationToken);
        await using var corrupt = new NpgsqlCommand("UPDATE SchemaMigrations SET Checksum='invalid' WHERE Version=1", connection);
        await corrupt.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var postgres = new PostgresDatabaseInitializer(_database.Options, new DatabaseRecoveryState(), TimeProvider.System,
            NullLogger<PostgresDatabaseInitializer>.Instance, new PremiereTelemetry());
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.InitializeAsync(TestContext.Current.CancellationToken));
        Assert.False(postgres.RetryPending);
    }

    [Fact]
    public async Task PostgreSqlMissingRequiredColumnFailsWithoutRetry()
    {
        await using var connection = await _database.OpenAsync(TestContext.Current.CancellationToken);
        await using var corrupt = new NpgsqlCommand("ALTER TABLE ProviderWorkJobs DROP COLUMN ProgressJson", connection);
        await corrupt.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var postgres = new PostgresDatabaseInitializer(_database.Options, new DatabaseRecoveryState(), TimeProvider.System,
            NullLogger<PostgresDatabaseInitializer>.Instance, new PremiereTelemetry());
        var error = await Assert.ThrowsAsync<PostgresException>(() => postgres.InitializeAsync(TestContext.Current.CancellationToken));
        Assert.Equal("42703", error.SqlState);
        Assert.False(postgres.RetryPending);
    }
}
