using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace TayOs.Data;

/// <summary>
/// The platform's EF Core context for the whole app, not just mailbox data. Aspire provisions the database as the single
/// PostgreSQL resource "taylordb", and configuration supplies its connection string. Platform entities get a <c>DbSet</c>
/// here and an <see cref="IEntityTypeConfiguration{TEntity}"/> in <c>Persistence/Configurations</c>, applied from
/// <see cref="ConfigurePlatform"/>. Plugin assemblies add their entities through <see cref="IDbModelBuilderPlugin"/> and
/// extension properties on <see cref="TayOsDbContextBase"/> instead; this context never declares their sets.
/// </summary>
public sealed class TayOsDbContext : TayOsDbContextBase
{
    internal const string AppUserIdentityIndex = "IX_app_users_Issuer_Subject";

    public TayOsDbContext(DbContextOptions<TayOsDbContext> options)
        : base(options)
    {
    }

    internal Guid RequiredOwnerId => CurrentOwnerId
        ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");

    internal void SetOwner(Guid ownerId) => BindOwner(ownerId);

    public DbSet<OwnerRecord> Owners => Set<OwnerRecord>();

    public DbSet<AppUser> AppUsers => Set<AppUser>();

    public DbSet<AccountConnection> AccountConnections => Set<AccountConnection>();

    internal DbSet<ConnectedAccount> ConnectedAccounts => Set<ConnectedAccount>();

    internal DbSet<ConnectionCacheGeneration> ConnectionCacheGenerations => Set<ConnectionCacheGeneration>();

    public DbSet<DataProtectionKeyRecord> DataProtectionKeys => Set<DataProtectionKeyRecord>();

    internal DbSet<Job> Jobs => Set<Job>();

    internal DbSet<JobRequestAlias> JobRequestAliases => Set<JobRequestAlias>();

    internal DbSet<PrivateAgentDefinition> PrivateAgentDefinitions => Set<PrivateAgentDefinition>();

    internal DbSet<PrivateAgentRevision> PrivateAgentRevisions => Set<PrivateAgentRevision>();

    internal DbSet<AgentSchedule> AgentSchedules => Set<AgentSchedule>();

    internal DbSet<TodayPaperSchedule> TodayPaperSchedules => Set<TodayPaperSchedule>();

    internal DbSet<CopilotSession> CopilotSessions => Set<CopilotSession>();

    internal DbSet<CopilotSessionEvent> CopilotSessionEvents => Set<CopilotSessionEvent>();

    internal DbSet<NewsSubscription> NewsSubscriptions => Set<NewsSubscription>();

    internal DbSet<NewsOpmlList> NewsOpmlLists => Set<NewsOpmlList>();

    internal DbSet<NewsEntry> NewsEntries => Set<NewsEntry>();
    internal DbSet<NewsCredential> NewsCredentials => Set<NewsCredential>();
    internal DbSet<NewsPublisherRecord> NewsPublishers => Set<NewsPublisherRecord>();
    internal DbSet<NewsPreferenceRecord> NewsPreferences => Set<NewsPreferenceRecord>();

    internal DbSet<WeatherPlaceRecord> WeatherPlaces => Set<WeatherPlaceRecord>();
    internal DbSet<WeatherPreferenceRecord> WeatherPreferences => Set<WeatherPreferenceRecord>();

    /// <summary>Locks the current owner's row until the active transaction ends.</summary>
    /// <exception cref="OwnerMissingException">The current owner no longer exists.</exception>
    public async Task LockUserAsync(CancellationToken cancellationToken = default)
    {
        if ((await UserLockQuery().ToListAsync(cancellationToken)).Count == 0)
        {
            throw new OwnerMissingException();
        }
    }

    public override Task LockOwnerAsync(CancellationToken ct) => LockUserAsync(ct);

    private IQueryable<Guid> UserLockQuery()
    {
        if (CurrentOwnerId is not Guid ownerId || Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }

        return Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM owners WHERE "Id" = {ownerId} FOR UPDATE""");
    }

    protected override void ConfigurePlatform(ModelBuilder modelBuilder)
    {
        MapPlatformTables(modelBuilder);

        // Applied in a fixed order. The base context adds the owner filter to every owned entity afterwards; the owner
        // and data protection key configurations take this context for their own filters.
        modelBuilder.ApplyConfiguration(new OwnerRecordConfiguration(this));
        modelBuilder.ApplyConfiguration(new AppUserConfiguration());

        modelBuilder.ApplyConfiguration(new AccountConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new ConnectedAccountConfiguration());
        modelBuilder.ApplyConfiguration(new ConnectionCacheGenerationConfiguration());

        modelBuilder.ApplyConfiguration(new JobConfiguration());
        modelBuilder.ApplyConfiguration(new JobRequestAliasConfiguration());
        modelBuilder.ApplyConfiguration(new PrivateAgentDefinitionConfiguration());
        modelBuilder.ApplyConfiguration(new PrivateAgentRevisionConfiguration());
        modelBuilder.ApplyConfiguration(new AgentScheduleConfiguration());
        modelBuilder.ApplyConfiguration(new TodayPaperScheduleConfiguration());
        modelBuilder.ApplyConfiguration(new CopilotSessionConfiguration());
        modelBuilder.ApplyConfiguration(new CopilotSessionEventConfiguration());

        modelBuilder.ApplyConfiguration(new NewsOpmlListConfiguration());
        modelBuilder.ApplyConfiguration(new NewsSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new NewsEntryConfiguration());
        modelBuilder.ApplyConfiguration(new NewsCredentialConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPublisherConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPreferenceConfiguration());

        modelBuilder.ApplyConfiguration(new WeatherPlaceConfiguration());
        modelBuilder.ApplyConfiguration(new WeatherPreferenceConfiguration());
        modelBuilder.ApplyConfiguration(new DataProtectionKeyConfiguration(this));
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

public sealed class OwnerMissingException() : InvalidOperationException("The owner no longer exists.");
