using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TayOs.Data;

internal sealed class PostgresPlatformOperations : IPlatformDatabaseOperations
{
    internal static PostgresPlatformOperations Instance { get; } = new();

    public IJobDatabaseOperations Jobs => PostgresJobOperations.Instance;
    public IOwnedRowLockStore RowLocks => PostgresOwnedRowLockStore.Instance;
    public ICopilotSessionDatabaseOperations CopilotSessions => PostgresCopilotSessionOperations.Instance;

    public async Task LockOwnerAsync(TayOsDbContext db, CancellationToken ct)
    {
        if (db.CurrentOwnerId is not Guid ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }

        var owners = await db.Database
            .SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM owners WHERE "Id" = {ownerId} FOR UPDATE""")
            .ToListAsync(ct);
        if (owners.Count == 0)
        {
            throw new OwnerMissingException();
        }
    }

    public bool IsUniqueViolation(DbUpdateException exception, string constraintName) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } failure
        && failure.ConstraintName == constraintName;

    public Task LockTokenRefreshAsync(TayOsDbContext db, string connectionId, CancellationToken ct)
    {
        if (db.CurrentOwnerId is not Guid ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }

        var key = $"taylor-os:token-refresh:{ownerId:N}:{connectionId}";
        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    public int StoreDataProtectionKey(TayOsDbContext db, string friendlyName, string xml) =>
        db.Database.ExecuteSql(
            $"INSERT INTO data_protection_keys (\"FriendlyName\", \"Xml\") VALUES ({friendlyName}, {xml}) ON CONFLICT (\"FriendlyName\") DO NOTHING");

    public Task<int> StoreImageHandleKeyAsync(TayOsDbContext db, ImageHandleKeyRecord key, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"INSERT INTO image_handle_keys (\"Id\", \"CreatedAtUtc\", \"ProtectedKey\") VALUES ({key.Id}, {key.CreatedAtUtc}, {key.ProtectedKey}) ON CONFLICT (\"Id\") DO NOTHING",
            ct);
}
