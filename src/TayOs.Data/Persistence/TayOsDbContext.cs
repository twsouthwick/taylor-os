using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace TayOs.Data;

/// <summary>
/// The platform's EF Core context for the whole app, not just mailbox data. Platform entities get a <c>DbSet</c>
/// here and an <see cref="IEntityTypeConfiguration{TEntity}"/> in <c>Persistence/Configurations</c>, applied from
/// <see cref="ConfigurePlatform"/>. Plugin assemblies add their entities through <see cref="IDbModelBuilderPlugin"/> and
/// extension properties on <see cref="TayOsDbContextBase"/> instead; this context never declares their sets.
/// </summary>
internal sealed class TayOsDbContext(
    DbContextOptions<TayOsDbContext> options, IPlatformDatabaseOperations? operations = null) : TayOsDbContextBase(options)
{
    internal const string AppUserIdentityIndex = "IX_app_users_Issuer_Subject";

    internal Guid RequiredOwnerId => CurrentOwnerId
        ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");

    internal void SetOwner(Guid ownerId) => BindOwner(ownerId);

    public DbSet<OwnerRecord> Owners => Set<OwnerRecord>();

    public DbSet<AppUser> AppUsers => Set<AppUser>();

    internal DbSet<ProviderOptIn> ProviderOptIns => Set<ProviderOptIn>();

    internal DbSet<DashboardPreference> DashboardPreferences => Set<DashboardPreference>();

    internal DbSet<PageLayoutRecord> PageLayouts => Set<PageLayoutRecord>();

    internal DbSet<CustomPageRecord> CustomPages => Set<CustomPageRecord>();

    internal DbSet<CustomPageSeedRecord> CustomPageSeeds => Set<CustomPageSeedRecord>();

    public DbSet<AccountConnection> AccountConnections => Set<AccountConnection>();


    internal DbSet<ConnectionCacheGeneration> ConnectionCacheGenerations => Set<ConnectionCacheGeneration>();

    public DbSet<DataProtectionKeyRecord> DataProtectionKeys => Set<DataProtectionKeyRecord>();

    internal DbSet<ImageHandleKeyRecord> ImageHandleKeys => Set<ImageHandleKeyRecord>();

    private IPlatformDatabaseOperations Operations => operations
        ?? throw new InvalidOperationException("No platform database operations were configured for this context.");

    public Task LockUserAsync(CancellationToken ct = default) => LockOwnerAsync(ct);

    public override Task LockOwnerAsync(CancellationToken ct) => Operations.LockOwnerAsync(this, ct);

    public override Task LockTokenRefreshAsync(string connectionId, CancellationToken ct) =>
        Operations.LockTokenRefreshAsync(this, connectionId, ct);

    public override IJobDatabaseOperations JobOperations => Operations.Jobs;

    public override IOwnedRowLockStore RowLocks => Operations.RowLocks;

    public override ICopilotSessionDatabaseOperations CopilotSessionOperations => Operations.CopilotSessions;

    internal bool IsUniqueViolation(DbUpdateException exception, string constraintName) =>
        Operations.IsUniqueViolation(exception, constraintName);

    internal int StoreDataProtectionKey(string friendlyName, string xml) =>
        Operations.StoreDataProtectionKey(this, friendlyName, xml);

    internal Task<int> StoreImageHandleKeyAsync(ImageHandleKeyRecord key, CancellationToken ct) =>
        Operations.StoreImageHandleKeyAsync(this, key, ct);

    protected override void ConfigurePlatform(ModelBuilder modelBuilder)
    {
        MapPlatformTables(modelBuilder);

        // Applied in a fixed order. The base context adds the owner filter to every owned entity afterwards; the owner
        // data protection key and image handle key configurations take this context for their own filters.
        modelBuilder.ApplyConfiguration(new OwnerRecordConfiguration(this));
        modelBuilder.ApplyConfiguration(new AppUserConfiguration());
        modelBuilder.ApplyConfiguration(new ProviderOptInConfiguration());
        modelBuilder.ApplyConfiguration(new DashboardPreferenceConfiguration());
        modelBuilder.ApplyConfiguration(new PageLayoutConfiguration());
        modelBuilder.ApplyConfiguration(new CustomPageConfiguration());
        modelBuilder.ApplyConfiguration(new CustomPageSeedConfiguration());

        modelBuilder.ApplyConfiguration(new AccountConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new ConnectionCacheGenerationConfiguration());

        modelBuilder.ApplyConfiguration(new DataProtectionKeyConfiguration(this));
        modelBuilder.ApplyConfiguration(new ImageHandleKeyConfiguration(this));
    }

    protected override void ValidateUnownedChange(EntityEntry entry, Guid ownerId)
    {
        if (entry.Entity is DataProtectionKeyRecord)
        {
            throw new InvalidOperationException("Shared data protection keys must be written by the system key repository.");
        }

        if (entry.Entity is OwnerRecord owner)
        {
            var ownerOriginalId = entry.State == EntityState.Added
                ? owner.Id
                : (Guid)entry.Property(nameof(OwnerRecord.Id)).OriginalValue!;
            if (ownerOriginalId != ownerId || owner.Id != ownerId)
            {
                throw new InvalidOperationException("An owner can only be changed within its own database scope.");
            }

            return;
        }

        base.ValidateUnownedChange(entry, ownerId);
    }
}

internal interface IPlatformDatabaseOperations
{
    IJobDatabaseOperations Jobs { get; }
    IOwnedRowLockStore RowLocks { get; }
    ICopilotSessionDatabaseOperations CopilotSessions { get; }
    Task LockOwnerAsync(TayOsDbContext db, CancellationToken ct);
    Task LockTokenRefreshAsync(TayOsDbContext db, string connectionId, CancellationToken ct);
    bool IsUniqueViolation(DbUpdateException exception, string constraintName);
    int StoreDataProtectionKey(TayOsDbContext db, string friendlyName, string xml);

    /// <summary>Inserts the key unless one with its ID exists. Returns the number of rows inserted.</summary>
    Task<int> StoreImageHandleKeyAsync(TayOsDbContext db, ImageHandleKeyRecord key, CancellationToken ct);
}
