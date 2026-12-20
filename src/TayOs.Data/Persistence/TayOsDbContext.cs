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
    internal const string PreparedOperationAccountForeignKey = "FK_prepared_mailbox_operations_account_connections";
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

    public DbSet<PreparedMailboxOperationRecord> PreparedMailboxOperations => Set<PreparedMailboxOperationRecord>();

    public DbSet<DataProtectionKeyRecord> DataProtectionKeys => Set<DataProtectionKeyRecord>();

    internal DbSet<Job> Jobs => Set<Job>();

    internal DbSet<JobRequestAlias> JobRequestAliases => Set<JobRequestAlias>();

    internal DbSet<CopilotSession> CopilotSessions => Set<CopilotSession>();

    internal DbSet<CopilotSessionEvent> CopilotSessionEvents => Set<CopilotSessionEvent>();

    internal DbSet<InboxMessageRecord> InboxMessages => Set<InboxMessageRecord>();

    internal DbSet<InboxSyncState> InboxSyncStates => Set<InboxSyncState>();

    internal DbSet<InboxTriageState> InboxTriageStates => Set<InboxTriageState>();

    internal DbSet<MessageEmbedding> MessageEmbeddings => Set<MessageEmbedding>();

    internal DbSet<CleanupPlan> CleanupPlans => Set<CleanupPlan>();

    internal DbSet<CleanupPlanItem> CleanupPlanItems => Set<CleanupPlanItem>();

    internal DbSet<InboxSenderPreference> InboxSenderPreferences => Set<InboxSenderPreference>();

    internal DbSet<MessageDigestRecord> MessageDigests => Set<MessageDigestRecord>();

    internal DbSet<MessageDigestThreadRecord> MessageDigestThreads => Set<MessageDigestThreadRecord>();

    internal DbSet<MessageActionItemRecord> MessageActionItems => Set<MessageActionItemRecord>();

    internal DbSet<MessageActionItemStateRecord> MessageActionItemStates => Set<MessageActionItemStateRecord>();

    internal DbSet<InboxKeepVector> InboxKeepVectors => Set<InboxKeepVector>();

    internal DbSet<CleanupInstruction> CleanupInstructions => Set<CleanupInstruction>();

    internal DbSet<NewsSubscription> NewsSubscriptions => Set<NewsSubscription>();

    internal DbSet<NewsOpmlList> NewsOpmlLists => Set<NewsOpmlList>();

    internal DbSet<NewsEntry> NewsEntries => Set<NewsEntry>();
    internal DbSet<NewsCredential> NewsCredentials => Set<NewsCredential>();
    internal DbSet<NewsPublisherSession> NewsPublisherSessions => Set<NewsPublisherSession>();
    internal DbSet<NewsPublisherRecord> NewsPublishers => Set<NewsPublisherRecord>();
    internal DbSet<NewsPreferenceRecord> NewsPreferences => Set<NewsPreferenceRecord>();

    /// <summary>Locks the current owner's row until the active transaction ends.</summary>
    /// <exception cref="OwnerMissingException">The current owner no longer exists.</exception>
    public async Task LockUserAsync(CancellationToken cancellationToken = default)
    {
        if ((await UserLockQuery().ToListAsync(cancellationToken)).Count == 0)
        {
            throw new OwnerMissingException();
        }
    }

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
        modelBuilder.HasPostgresExtension("vector");
        MapPlatformTables(modelBuilder);

        // Applied in a fixed order. The base context adds the owner filter to every owned entity afterwards; the owner
        // and data protection key configurations take this context for their own filters.
        modelBuilder.ApplyConfiguration(new OwnerRecordConfiguration(this));
        modelBuilder.ApplyConfiguration(new AppUserConfiguration());

        modelBuilder.ApplyConfiguration(new AccountConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new PreparedMailboxOperationConfiguration());
        modelBuilder.ApplyConfiguration(new ConnectedAccountConfiguration());
        modelBuilder.ApplyConfiguration(new ConnectionCacheGenerationConfiguration());

        modelBuilder.ApplyConfiguration(new JobConfiguration());
        modelBuilder.ApplyConfiguration(new JobRequestAliasConfiguration());
        modelBuilder.ApplyConfiguration(new CopilotSessionConfiguration());
        modelBuilder.ApplyConfiguration(new CopilotSessionEventConfiguration());

        modelBuilder.ApplyConfiguration(new InboxSyncStateConfiguration());
        modelBuilder.ApplyConfiguration(new InboxTriageStateConfiguration());
        modelBuilder.ApplyConfiguration(new InboxMessageConfiguration());
        modelBuilder.ApplyConfiguration(new MessageEmbeddingConfiguration());
        modelBuilder.ApplyConfiguration(new InboxSenderPreferenceConfiguration());
        modelBuilder.ApplyConfiguration(new InboxKeepVectorConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupPlanConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupPlanItemConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupInstructionConfiguration());

        modelBuilder.ApplyConfiguration(new MessageDigestConfiguration());
        modelBuilder.ApplyConfiguration(new MessageDigestThreadConfiguration());
        modelBuilder.ApplyConfiguration(new MessageActionItemConfiguration());
        modelBuilder.ApplyConfiguration(new MessageActionItemStateConfiguration());

        modelBuilder.ApplyConfiguration(new NewsOpmlListConfiguration());
        modelBuilder.ApplyConfiguration(new NewsSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new NewsEntryConfiguration());
        modelBuilder.ApplyConfiguration(new NewsCredentialConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPublisherSessionConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPublisherConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPreferenceConfiguration());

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
