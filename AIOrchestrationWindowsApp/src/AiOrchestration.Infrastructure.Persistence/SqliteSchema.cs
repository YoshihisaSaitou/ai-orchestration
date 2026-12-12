using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed record SqliteSchemaHealth(
    string JournalMode,
    bool ForeignKeysEnabled,
    int SynchronousMode,
    int UserVersion,
    string IntegrityResult);

public static class SqliteSchema
{
    public const int BusyTimeoutMilliseconds = 5_000;

    public static string CreateDefaultConnectionString()
    {
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApplicationData))
        {
            throw new InvalidOperationException("The current-user local application data directory is unavailable.");
        }

        return CreateConnectionString(Path.Combine(
            localApplicationData,
            "AiOrchestration",
            "data",
            "ai-orchestration.db"));
    }

    public static string CreateConnectionString(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The database path must include a parent directory.", nameof(databasePath));
        Directory.CreateDirectory(directory);

        return new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = BusyTimeoutMilliseconds / 1_000,
        }.ToString();
    }

    public static async Task<SqliteSchemaHealth> InitializeAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await ConfigureConnectionAsync(connection, cancellationToken);

        var assembly = typeof(SqliteSchema).Assembly;
        await using var transaction = connection.BeginTransaction(deferred: false);
        var migrationResources = assembly.GetManifestResourceNames()
            .Where(name => name.Contains(".Migrations.", StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (migrationResources.Length == 0)
        {
            throw new InvalidOperationException("No embedded SQLite migration resources were found.");
        }

        foreach (var resourceName in migrationResources)
        {
            var migrationId = resourceName[(resourceName.LastIndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..^4];
            if (await IsMigrationAppliedAsync(connection, transaction, migrationId, cancellationToken))
            {
                continue;
            }

            await using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"The SQLite migration resource '{resourceName}' is missing.");
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            if (migrationId == "015_chat_workspace")
            {
                command.Parameters.AddWithValue("@standalone", Domain.Common.EntityIds.New("prj"));
                command.Parameters.AddWithValue("@created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            }
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(CancellationToken.None);
        return await InspectAsync(connection, cancellationToken);
    }

    private static async Task<bool> IsMigrationAppliedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string migrationId,
        CancellationToken cancellationToken)
    {
        await using var tableCommand = connection.CreateCommand();
        tableCommand.Transaction = transaction;
        tableCommand.CommandText = "select count(*) from sqlite_master where type = 'table' and name = 'app_schema_migrations';";
        if (Convert.ToInt32(await tableCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
        {
            return false;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select count(*) from app_schema_migrations where migration_id = @migration_id;";
        command.Parameters.AddWithValue("@migration_id", migrationId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    public static async Task<SqliteSchemaHealth> InspectAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await ConfigureConnectionAsync(connection, cancellationToken);
        return await InspectAsync(connection, cancellationToken);
    }

    internal static async Task ConfigureConnectionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await ExecutePragmaAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
        await ExecutePragmaAsync(
            connection,
            $"PRAGMA busy_timeout = {BusyTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture)};",
            cancellationToken);
        await ExecutePragmaAsync(connection, "PRAGMA synchronous = FULL;", cancellationToken);

        await using var walCommand = connection.CreateCommand();
        walCommand.CommandText = "PRAGMA journal_mode = WAL;";
        var journalMode = Convert.ToString(await walCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("SQLite WAL mode could not be enabled.");
        }
    }

    private static async Task ExecutePragmaAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<SqliteSchemaHealth> InspectAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var journalMode = await ReadScalarStringAsync(connection, "PRAGMA journal_mode;", cancellationToken);
        var foreignKeys = await ReadScalarInt32Async(connection, "PRAGMA foreign_keys;", cancellationToken) == 1;
        var synchronous = await ReadScalarInt32Async(connection, "PRAGMA synchronous;", cancellationToken);
        var userVersion = await ReadScalarInt32Async(connection, "PRAGMA user_version;", cancellationToken);
        var integrity = await ReadScalarStringAsync(connection, "PRAGMA quick_check;", cancellationToken);
        return new SqliteSchemaHealth(journalMode, foreignKeys, synchronous, userVersion, integrity);
    }

    private static async Task<string> ReadScalarStringAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture)
            ?? string.Empty;
    }

    private static async Task<int> ReadScalarInt32Async(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }
}
