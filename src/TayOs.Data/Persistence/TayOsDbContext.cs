using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>
/// EF Core backing store for the whole taylor-os app - not just mailbox data. The database
/// itself is provisioned by <c>TayOs.AppHost</c> as a single Postgres resource named "taylordb";
/// this context never hardcodes a connection string, it is supplied via configuration (populated
/// by Aspire's <c>WithReference(...)</c>). Mailbox-related entities live here today; future
/// domains should add their own <c>DbSet</c>s and <see cref="IEntityTypeConfiguration{TEntity}"/> classes in
/// <c>Persistence/Configurations</c>, applied from <see cref="OnModelCreating"/>,
/// rather than creating a separate <see cref="DbContext"/>/database.
/// </summary>
public sealed class TayOsDbContext : DbContext
{
    internal const string PreparedOperationAccountForeignKey = "FK_prepared_mailbox_operations_mailbox_accounts";
    internal const string AppUserIdentityIndex = "IX_app_users_Issuer_Subject";

    public TayOsDbContext(DbContextOptions<TayOsDbContext> options)
        : base(options)
    {
    }

    public Guid? CurrentOwnerId { get; private set; }

    public DbSet<OwnerRecord> Owners => Set<OwnerRecord>();

    public DbSet<AppUser> AppUsers => Set<AppUser>();

    public DbSet<MailboxAccount> MailboxAccounts => Set<MailboxAccount>();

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

    public void SetOwner(Guid ownerId)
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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");

        // Applied in a fixed order. Owner-scoped configurations take this context so their query
        // filters read CurrentOwnerId; EF rebinds that to the context running each query.
        modelBuilder.ApplyConfiguration(new OwnerRecordConfiguration(this));
        modelBuilder.ApplyConfiguration(new AppUserConfiguration(this));

        modelBuilder.ApplyConfiguration(new MailboxAccountConfiguration(this));
        modelBuilder.ApplyConfiguration(new PreparedMailboxOperationConfiguration(this));
        modelBuilder.ApplyConfiguration(new ConnectedAccountConfiguration(this));
        modelBuilder.ApplyConfiguration(new ConnectionCacheGenerationConfiguration(this));

        modelBuilder.ApplyConfiguration(new JobConfiguration(this));
        modelBuilder.ApplyConfiguration(new JobRequestAliasConfiguration(this));
        modelBuilder.ApplyConfiguration(new CopilotSessionConfiguration(this));
        modelBuilder.ApplyConfiguration(new CopilotSessionEventConfiguration(this));

        modelBuilder.ApplyConfiguration(new InboxSyncStateConfiguration(this));
        modelBuilder.ApplyConfiguration(new InboxTriageStateConfiguration(this));
        modelBuilder.ApplyConfiguration(new InboxMessageConfiguration(this));
        modelBuilder.ApplyConfiguration(new MessageEmbeddingConfiguration(this));
        modelBuilder.ApplyConfiguration(new InboxSenderPreferenceConfiguration(this));
        modelBuilder.ApplyConfiguration(new InboxKeepVectorConfiguration(this));
        modelBuilder.ApplyConfiguration(new CleanupPlanConfiguration(this));
        modelBuilder.ApplyConfiguration(new CleanupPlanItemConfiguration(this));
        modelBuilder.ApplyConfiguration(new CleanupInstructionConfiguration(this));

        modelBuilder.ApplyConfiguration(new MessageDigestConfiguration(this));
        modelBuilder.ApplyConfiguration(new MessageDigestThreadConfiguration(this));
        modelBuilder.ApplyConfiguration(new MessageActionItemConfiguration(this));
        modelBuilder.ApplyConfiguration(new MessageActionItemStateConfiguration(this));

        modelBuilder.ApplyConfiguration(new NewsOpmlListConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsSubscriptionConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsEntryConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsCredentialConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsPublisherSessionConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsPublisherConfiguration(this));
        modelBuilder.ApplyConfiguration(new NewsPreferenceConfiguration(this));

        modelBuilder.ApplyConfiguration(new DataProtectionKeyConfiguration());
    }

    public override int SaveChanges()
    {
        ValidateOwnerScope();
        return base.SaveChanges();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateOwnerScope();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        ValidateOwnerScope();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ValidateOwnerScope();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ValidateOwnerScope()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
                || entry.Entity is DataProtectionKeyRecord)
            {
                continue;
            }

            if (CurrentOwnerId is not Guid ownerId)
            {
                throw new InvalidOperationException("An owner-scoped database context is required to save application data.");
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

                continue;
            }

            var originalOwnerId = entry.State == EntityState.Added
                ? ownerId
                : (Guid)entry.Property(nameof(MailboxAccount.OwnerId)).OriginalValue!;
            var currentOwnerId = (Guid)entry.Property(nameof(MailboxAccount.OwnerId)).CurrentValue!;
            if (originalOwnerId != ownerId || currentOwnerId != ownerId)
            {
                throw new InvalidOperationException("Application data can only be changed within its owner scope.");
            }
        }
    }
}
