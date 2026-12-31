using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Data;

/// <summary>
/// The shared, user-scoped database context. It owns the current owner, builds the platform model and then each registered
/// <see cref="IDbModelBuilderPlugin"/>, adds the named <see cref="OwnerFilter"/> to every <see cref="IOwnedEntity"/>, sets the
/// owner on new rows and rejects writes to other owners' rows. Plugins reach their entities through C# extension properties
/// on this type, for example <c>extension(TayOsDbContextBase db) { public DbSet&lt;T&gt; Ts =&gt; db.Set&lt;T&gt;(); }</c>.
/// </summary>
public abstract class TayOsDbContextBase : DbContext
{
    /// <summary>The name of the query filter that limits every owned entity to the current owner.</summary>
    public const string OwnerFilter = "owner";

    private readonly IReadOnlyList<IDbModelBuilderPlugin> _plugins;

    protected TayOsDbContextBase(DbContextOptions options)
        : base(options)
    {
        _plugins = DbModelPlugins.From(options);
    }

    /// <summary>The owner this context reads and writes for, or null for a system context.</summary>
    public Guid? CurrentOwnerId { get; private set; }

    /// <summary>Locks the current owner's row until the active transaction ends.</summary>
    public virtual Task LockOwnerAsync(CancellationToken ct) =>
        throw new NotSupportedException("This database context does not provide owner locks.");

    /// <summary>Serializes refreshes for the current owner's connection until the active transaction ends.</summary>
    public virtual Task LockTokenRefreshAsync(string connectionId, CancellationToken ct) =>
        throw new NotSupportedException("This database context does not provide token refresh locks.");

    /// <summary>Provider-specific operations that fence job attempts and use the database clock.</summary>
    public virtual IJobDatabaseOperations JobOperations =>
        throw new NotSupportedException("This database context does not provide job operations.");

    /// <summary>Provider-specific row locks for owner-scoped entities.</summary>
    public virtual IOwnedRowLockStore RowLocks =>
        throw new NotSupportedException("This database context does not provide row locks.");

    /// <summary>Provider-specific operations that coordinate Copilot session writes.</summary>
    public virtual ICopilotSessionDatabaseOperations CopilotSessionOperations =>
        throw new NotSupportedException("This database context does not provide Copilot session operations.");

    /// <summary>Binds a new context to an owner. A context cannot be rebound to a different owner.</summary>
    protected void BindOwner(Guid ownerId)
    {
        if (ownerId == Guid.Empty)
        {
            throw new ArgumentException("An owner ID is required.", nameof(ownerId));
        }

        if (CurrentOwnerId is Guid currentOwnerId && currentOwnerId != ownerId)
        {
            throw new InvalidOperationException("A database context cannot be reused for a different owner.");
        }

        CurrentOwnerId = ownerId;
    }

    /// <summary>Configures the platform entities. Plugins run after it.</summary>
    protected abstract void ConfigurePlatform(ModelBuilder modelBuilder);

    /// <summary>Maps the platform tables that both this context and plugin migrations reference.</summary>
    protected static void MapPlatformTables(ModelBuilder modelBuilder) => PlatformTables.Map(modelBuilder);

    protected sealed override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigurePlatform(modelBuilder);
        DbModelPlugins.Apply(modelBuilder, _plugins, () =>
        {
            var platform = new ModelBuilder(ConventionSet.CreateConventionSet(this));
            ConfigurePlatform(platform);
            return platform;
        });

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            // Plugins migrate their own tables, so the platform migrations never include them.
            if (entityType.PluginName() is not null && entityType.BaseType is null && !entityType.IsOwned())
            {
                entityType.SetIsTableExcludedFromMigrations(true);
            }
        }

        DbModelPlugins.ValidateReferences(modelBuilder.Model);
        AddOwnerFilters(modelBuilder);
    }

    private void AddOwnerFilters(ModelBuilder modelBuilder)
    {
        var ownerId = Expression.Property(Expression.Constant(this), nameof(CurrentOwnerId));
        foreach (var entityType in modelBuilder.Model.GetEntityTypes()
            .Where(type => type.BaseType is null && typeof(IOwnedEntity).IsAssignableFrom(type.ClrType)))
        {
            // The filter reads this context's owner; EF rebinds it to the context running each query.
            var entity = Expression.Parameter(entityType.ClrType, "entity");
            var filter = Expression.Lambda(
                Expression.Equal(ownerId, Expression.Convert(Expression.Property(entity, nameof(IOwnedEntity.OwnerId)), typeof(Guid?))),
                entity);
            modelBuilder.Entity(entityType.ClrType).HasQueryFilter(OwnerFilter, filter);

            // Updates and deletes match the owner too, so a detached entity with another owner's key changes no row.
            var owner = entityType.FindProperty(nameof(IOwnedEntity.OwnerId))!;
            if (entityType.FindPrimaryKey()?.Properties.Contains(owner) != true)
            {
                owner.IsConcurrencyToken = true;
            }
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampAndValidateOwner();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampAndValidateOwner();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Checks a change to an entity that isn't an <see cref="IOwnedEntity"/>. Rejects it unless the platform allows it.
    /// </summary>
    protected virtual void ValidateUnownedChange(EntityEntry entry, Guid ownerId) =>
        throw new InvalidOperationException($"{entry.Metadata.DisplayName()} isn't owner-scoped, so a user context can't change it.");

    private void StampAndValidateOwner()
    {
        if (CurrentOwnerId is not Guid ownerId)
        {
            throw new InvalidOperationException("An owner-scoped database context is required to save application data.");
        }

        foreach (var entry in ChangeTracker.Entries().ToArray())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (entry.Entity is not IOwnedEntity)
            {
                ValidateUnownedChange(entry, ownerId);
                continue;
            }

            var ownerProperty = entry.Property(nameof(IOwnedEntity.OwnerId));
            var currentOwner = (Guid)ownerProperty.CurrentValue!;
            // EF can generate a temporary owner ID when the owner foreign key is also part of a key.
            if (entry.State == EntityState.Added && (currentOwner == Guid.Empty || ownerProperty.IsTemporary))
            {
                ownerProperty.CurrentValue = ownerId;
                ownerProperty.IsTemporary = false;
            }
            else if (currentOwner != ownerId
                || (entry.State != EntityState.Added && (Guid)ownerProperty.OriginalValue! != ownerId))
            {
                throw new InvalidOperationException("Application data can only be changed within its owner scope.");
            }
        }
    }
}

public interface IUserDbContextFactory
{
    /// <summary>Opens a context for the current user. Dispose it when the operation completes.</summary>
    Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Opens contexts for one opened user, with that owner set. <c>TayOsUsers</c> seeds it as a feature before the user
/// feature chain runs; read it with <c>user.Data</c>.
/// </summary>
public interface IUserData : IUserDbContextFactory;

public static class UserDataExtensions
{
    extension(TayOs.Services.ITayOsUser user)
    {
        /// <summary>Opens contexts bound to this user's owner, whichever scope reads them.</summary>
        public IUserData Data => user.Features.Get<IUserData>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with its data feature.");
    }
}

/// <summary>Opens an unbound context for cross-owner maintenance. Queries see every owner's rows.</summary>
public interface ISystemDbContextFactory
{
    Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct);
}

/// <summary>
/// Opens service scopes for module background work: a system scope to find owners across the database, then a scope bound
/// to one owner. Only the owner's ID crosses scopes; the work rechecks everything in the owner's scope.
/// </summary>
public interface IOwnerScopeFactory
{
    /// <summary>Opens a scope that isn't bound to any owner, for owner-agnostic services that take owner IDs explicitly.</summary>
    ValueTask<AsyncServiceScope> CreateSystemScopeAsync();

    /// <summary>Opens <paramref name="ownerId"/>'s user explicitly. The caller disposes it when the work completes.</summary>
    ValueTask<TayOs.Services.IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct = default);

}

/// <summary>The current owner no longer exists, for example because they were removed while work was in flight.</summary>
public sealed class OwnerMissingException() : InvalidOperationException("The owner no longer exists.");
