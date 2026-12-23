using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace TayOs.Data;

internal sealed class PostgresOwnedRowLockStore : IOwnedRowLockStore
{
    internal static PostgresOwnedRowLockStore Instance { get; } = new();

    public Task<TEntity?> FindForUpdateAsync<TEntity, TKey>(TayOsDbContextBase db, TKey id, CancellationToken ct)
        where TEntity : class, IOwnedEntity
    {
        if (db.CurrentOwnerId is not Guid ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required to lock a row.");
        }

        var entity = db.Model.FindEntityType(typeof(TEntity));
        if (entity?.GetTableName() is not { } table || entity.FindPrimaryKey() is not { } primaryKey
            || entity.FindProperty(nameof(IOwnedEntity.OwnerId)) is not { } owner
            || primaryKey.Properties.Where(property => property != owner).ToArray() is not [var key]
            || key.ClrType != typeof(TKey))
        {
            throw new InvalidOperationException($"{typeof(TEntity).Name} must map to a table with a single key besides the owner.");
        }

        var schema = entity.GetSchema();
        var mapping = StoreObjectIdentifier.Table(table, schema);
        var identifiers = db.GetService<ISqlGenerationHelper>();
        string Identifier(string name, string? qualifier = null) =>
            identifiers.DelimitIdentifier(name, qualifier).Replace("{", "{{").Replace("}", "}}");
        var ownerColumn = Identifier(owner.GetColumnName(mapping)!);
        var keyColumn = Identifier(key.GetColumnName(mapping)!);
        // PostgreSQL's system columns aren't included in SELECT *, but EF needs the original row version.
        var projection = entity.GetProperties().Any(property => property.GetColumnName(mapping) == "xmin")
            ? "locked.*, locked.xmin"
            : "locked.*";
        var sql = $"SELECT {projection} FROM {Identifier(table, schema)} AS locked " +
            $"WHERE locked.{ownerColumn} = {{0}} AND locked.{keyColumn} = {{1}} FOR UPDATE";
        return db.Set<TEntity>().FromSql(FormattableStringFactory.Create(sql, ownerId, id))
            .AsTracking().SingleOrDefaultAsync(ct);
    }
}
