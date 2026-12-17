using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

public static class EnsureCreatedDatabaseUpgrader
{
    private sealed record ColumnDefinition(string DataType, int? MaximumLength, bool IsNullable);

    private static readonly IReadOnlyDictionary<string, Dictionary<string, ColumnDefinition>> LegacyColumns =
        new Dictionary<string, Dictionary<string, ColumnDefinition>>(StringComparer.Ordinal)
        {
            ["mailbox_accounts"] = new(StringComparer.Ordinal)
            {
                ["Alias"] = new("character varying", 64, false),
                ["Provider"] = new("character varying", 32, false),
                ["DisplayName"] = new("character varying", 256, true),
                ["CreatedAtUtc"] = new("timestamp with time zone", null, false),
                ["LastUsedAtUtc"] = new("timestamp with time zone", null, true),
                ["IsSelected"] = new("boolean", null, false)
            },
            ["prepared_mailbox_operations"] = new(StringComparer.Ordinal)
            {
                ["OperationId"] = new("character varying", 64, false),
                ["Type"] = new("character varying", 32, false),
                ["MailboxAlias"] = new("character varying", 64, false),
                ["Folder"] = new("character varying", 256, false),
                ["MessageIds"] = new("text", null, false),
                ["DestinationFolderId"] = new("text", null, true),
                ["TargetFolderId"] = new("text", null, true),
                ["ExpiresAtUtc"] = new("timestamp with time zone", null, false),
                ["Summary"] = new("character varying", 1024, false),
                ["Status"] = new("character varying", 32, false),
                ["CreatedAtUtc"] = new("timestamp with time zone", null, false)
            }
        };

    public static async Task ResetUnownedEnsureCreatedSchemaAsync(
        TayOsDbContext db,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = db.Database.GetDbConnection();
            var schema = await ReadCurrentSchemaAsync(connection, cancellationToken);
            if (await TableExistsAsync(connection, schema, "__EFMigrationsHistory", cancellationToken))
            {
                return;
            }

            var existingTables = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tableName in LegacyColumns.Keys)
            {
                if (await TableExistsAsync(connection, schema, tableName, cancellationToken))
                {
                    existingTables.Add(tableName);
                }
            }

            if (existingTables.Count == 0)
            {
                return;
            }

            if (existingTables.Count != LegacyColumns.Count)
            {
                throw new InvalidOperationException(
                    "The database has a partial EnsureCreated schema without migration history; refusing to alter it.");
            }

            foreach (var (tableName, expectedColumns) in LegacyColumns)
            {
                var actualColumns = await ReadColumnsAsync(connection, schema, tableName, cancellationToken);
                if (!MatchesExpectedColumns(actualColumns, expectedColumns))
                {
                    throw new InvalidOperationException(
                        $"The legacy table '{tableName}' does not match the reviewed EnsureCreated baseline; refusing to alter it.");
                }
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    DROP TABLE "prepared_mailbox_operations";
                    DROP TABLE "mailbox_accounts";
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            logger.LogWarning(
                "Reset the known EnsureCreated baseline. Legacy mailbox selections and prepared approvals were discarded because they have no owner and must not be adopted.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<string> ReadCurrentSchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_schema()";
        return (string)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The database did not resolve a current schema."));
    }

    private static async Task<bool> TableExistsAsync(
        DbConnection connection,
        string schema,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema AND table_name = @table
            )
            """;
        AddParameter(command, "@schema", schema);
        AddParameter(command, "@table", tableName);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Could not inspect table '{tableName}'."));
    }

    private static async Task<Dictionary<string, ColumnDefinition>> ReadColumnsAsync(
        DbConnection connection,
        string schema,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT column_name, data_type, character_maximum_length, is_nullable
            FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table
            """;
        AddParameter(command, "@schema", schema);
        AddParameter(command, "@table", tableName);

        var columns = new Dictionary<string, ColumnDefinition>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(
                reader.GetString(0),
                new ColumnDefinition(
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.GetString(3) == "YES"));
        }

        return columns;
    }

    private static bool MatchesExpectedColumns(
        IReadOnlyDictionary<string, ColumnDefinition> actualColumns,
        IReadOnlyDictionary<string, ColumnDefinition> expectedColumns)
    {
        return actualColumns.Count == expectedColumns.Count
            && expectedColumns.All(pair =>
                actualColumns.TryGetValue(pair.Key, out var actual)
                && actual == pair.Value);
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
