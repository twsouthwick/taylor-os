using System.Data.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace TayOs.Data;

/// <summary>
/// Seals payloads saved before <c>ProtectDashboardCacheAndRetainHistory</c>. It walks each table once in primary-key
/// order, writes each page with one statement, then deletes the pending marker so later startups skip it. An
/// interrupted run resumes safely because sealed values no longer carry the legacy prefix.
/// </summary>
internal static class ProtectedCacheUpgrade
{
    internal const string MarkerName = "protect-dashboard-cache";
    // The migration marks every pre-existing value, even if a provider's original text starts with this prefix.
    private const string LegacyPrefix = "legacy:";
    private const int PageSize = 256;

    public static async Task SealAsync(TayOsDbContext db, IDataProtectionProvider? protection, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using (var pending = new NpgsqlCommand(
            """SELECT EXISTS (SELECT 1 FROM pending_payload_backfills WHERE "Name" = @name)""", connection))
        {
            pending.Parameters.AddWithValue("name", MarkerName);
            if (!(bool)(await pending.ExecuteScalarAsync(ct))!)
            {
                return;
            }
        }

        if (protection is null)
        {
            throw new InvalidOperationException("Saved dashboard payloads need the app's Data Protection key ring before they can be upgraded.");
        }

        var cache = new ProtectedCache(protection);
        // Runs under the schema bootstrap lock, before workers or web requests can see any unsealed rows.
        await SealMessagesAsync(connection, cache, ct);
        await SealCursorsAsync(connection, cache, ct);
        await SealJobResultsAsync(connection, cache, ct);
        await using var done = new NpgsqlCommand("""DELETE FROM pending_payload_backfills WHERE "Name" = @name""", connection);
        done.Parameters.AddWithValue("name", MarkerName);
        await done.ExecuteNonQueryAsync(ct);
    }

    private static async Task SealMessagesAsync(NpgsqlConnection connection, ProtectedCache cache, CancellationToken ct)
    {
        (Guid Owner, string Alias, string Id)? after = null;
        while (true)
        {
            var rows = new List<(Guid Owner, string Alias, string Id, string? Preview, string? Rationale)>();
            await using (var page = new NpgsqlCommand($"""
                SELECT "OwnerId", "MailboxAlias", "ProviderMessageId", "Preview", "ClassificationRationale"
                FROM inbox_messages
                WHERE {(after is null ? "true" : """("OwnerId", "MailboxAlias", "ProviderMessageId") > (@owner, @alias, @id COLLATE "C")""")}
                ORDER BY "OwnerId", "MailboxAlias", "ProviderMessageId"
                LIMIT {PageSize}
                """, connection))
            {
                if (after is { } key)
                {
                    page.Parameters.AddWithValue("owner", key.Owner);
                    page.Parameters.AddWithValue("alias", key.Alias);
                    page.Parameters.AddWithValue("id", key.Id);
                }
                await using var reader = await page.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), NullableString(reader, 3), NullableString(reader, 4)));
                }
            }
            if (rows.Count == 0)
            {
                return;
            }
            after = (rows[^1].Owner, rows[^1].Alias, rows[^1].Id);

            var legacy = rows.Where(r => IsLegacy(r.Preview) || IsLegacy(r.Rationale)).ToList();
            if (legacy.Count == 0)
            {
                continue;
            }
            await using var update = new NpgsqlCommand("""
                UPDATE inbox_messages AS m SET "Preview" = v.preview, "ClassificationRationale" = v.rationale
                FROM unnest(@owners, @aliases, @ids, @previews, @rationales) AS v(owner, alias, id, preview, rationale)
                WHERE m."OwnerId" = v.owner AND m."MailboxAlias" = v.alias AND m."ProviderMessageId" = v.id COLLATE "C"
                """, connection);
            update.Parameters.AddWithValue("owners", legacy.Select(r => r.Owner).ToArray());
            update.Parameters.AddWithValue("aliases", legacy.Select(r => r.Alias).ToArray());
            update.Parameters.AddWithValue("ids", legacy.Select(r => r.Id).ToArray());
            update.Parameters.Add(TextArray("previews", legacy.Select(r =>
                Seal(r.Preview, () => cache.ForMailbox(r.Owner, r.Alias, "preview", r.Id)))));
            update.Parameters.Add(TextArray("rationales", legacy.Select(r =>
                Seal(r.Rationale, () => cache.ForMailbox(r.Owner, r.Alias, "rationale", r.Id)))));
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task SealCursorsAsync(NpgsqlConnection connection, ProtectedCache cache, CancellationToken ct)
    {
        (Guid Owner, string Alias)? after = null;
        while (true)
        {
            var rows = new List<(Guid Owner, string Alias, string? Cursor)>();
            await using (var page = new NpgsqlCommand($"""
                SELECT "OwnerId", "MailboxAlias", "Cursor" FROM inbox_sync_states
                WHERE {(after is null ? "true" : """("OwnerId", "MailboxAlias") > (@owner, @alias)""")}
                ORDER BY "OwnerId", "MailboxAlias"
                LIMIT {PageSize}
                """, connection))
            {
                if (after is { } key)
                {
                    page.Parameters.AddWithValue("owner", key.Owner);
                    page.Parameters.AddWithValue("alias", key.Alias);
                }
                await using var reader = await page.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((reader.GetGuid(0), reader.GetString(1), NullableString(reader, 2)));
                }
            }
            if (rows.Count == 0)
            {
                return;
            }
            after = (rows[^1].Owner, rows[^1].Alias);

            var legacy = rows.Where(r => IsLegacy(r.Cursor)).ToList();
            if (legacy.Count == 0)
            {
                continue;
            }
            await using var update = new NpgsqlCommand("""
                UPDATE inbox_sync_states AS s SET "Cursor" = v.cursor
                FROM unnest(@owners, @aliases, @cursors) AS v(owner, alias, cursor)
                WHERE s."OwnerId" = v.owner AND s."MailboxAlias" = v.alias
                """, connection);
            update.Parameters.AddWithValue("owners", legacy.Select(r => r.Owner).ToArray());
            update.Parameters.AddWithValue("aliases", legacy.Select(r => r.Alias).ToArray());
            update.Parameters.Add(TextArray("cursors", legacy.Select(r => Seal(r.Cursor, () => cache.ForMailbox(r.Owner, r.Alias, "cursor")))));
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task SealJobResultsAsync(NpgsqlConnection connection, ProtectedCache cache, CancellationToken ct)
    {
        Guid? after = null;
        while (true)
        {
            // Results saved before this migration are JSON objects; sealed results are JSON strings.
            var rows = new List<(Guid Id, Guid Owner, Guid Execution, string Result)>();
            await using (var page = new NpgsqlCommand($"""
                SELECT "Id", "OwnerId", "ExecutionId", "Result"::text FROM jobs
                WHERE {(after is null ? "true" : "\"Id\" > @after")} AND jsonb_typeof("Result") = 'object'
                ORDER BY "Id"
                LIMIT {PageSize}
                """, connection))
            {
                if (after is { } key)
                {
                    page.Parameters.AddWithValue("after", key);
                }
                await using var reader = await page.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3)));
                }
            }
            if (rows.Count == 0)
            {
                return;
            }
            after = rows[^1].Id;

            await using var update = new NpgsqlCommand("""
                UPDATE jobs AS j SET "Result" = v.result::jsonb
                FROM unnest(@ids, @results) AS v(id, result)
                WHERE j."Id" = v.id
                """, connection);
            update.Parameters.AddWithValue("ids", rows.Select(r => r.Id).ToArray());
            update.Parameters.AddWithValue("results", rows.Select(r => cache.SealJobResult(r.Owner, r.Execution, r.Result)).ToArray());
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    internal static bool IsLegacy(string? value) => value?.StartsWith(LegacyPrefix, StringComparison.Ordinal) == true;

    internal static string? Seal(string? value, Func<IDataProtector> protector) =>
        IsLegacy(value) ? protector().Protect(value![LegacyPrefix.Length..]) : value;

    private static string? NullableString(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static NpgsqlParameter TextArray(string name, IEnumerable<string?> values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.Select(v => (object?)v ?? DBNull.Value).ToArray() };
}
