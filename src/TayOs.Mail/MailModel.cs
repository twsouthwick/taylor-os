using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

/// <summary>The owner's explicit mailbox choice for sample mailbox tools. At most one per owner.</summary>
internal sealed class MailboxSelectionRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string ConnectionAlias { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>Legacy settings retained for the connected-account access backfill.</summary>
internal sealed class MailSettingsRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string ConnectionAlias { get; init; }

    /// <summary>True only after the owner explicitly granted the extra scope that moves mail for confirmed cleanup.</summary>
    public bool CleanupEnabled { get; set; }
}

/// <summary>
/// The mail module's tables, in the <c>mail</c> schema. They reference the platform's owners and account connections, and
/// are removed with them.
/// </summary>
internal sealed class MailModel : IDbModelBuilderPlugin
{
    public string Name => "mail";
    public string Schema => "mail";

    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.ApplyConfiguration(new InboxSyncStateConfiguration());
        modelBuilder.ApplyConfiguration(new InboxTriageStateConfiguration());
        modelBuilder.ApplyConfiguration(new InboxMessageConfiguration());
        modelBuilder.ApplyConfiguration(new MessageEmbeddingConfiguration());
        modelBuilder.ApplyConfiguration(new InboxSenderPreferenceConfiguration());
        modelBuilder.ApplyConfiguration(new InboxKeepVectorConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupPlanConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupPlanItemConfiguration());
        modelBuilder.ApplyConfiguration(new CleanupInstructionConfiguration());
        modelBuilder.ApplyConfiguration(new PreparedMailboxOperationConfiguration());
        modelBuilder.ApplyConfiguration(new MessageDigestConfiguration());
        modelBuilder.ApplyConfiguration(new MessageDigestThreadConfiguration());
        modelBuilder.ApplyConfiguration(new MessageActionItemConfiguration());
        modelBuilder.ApplyConfiguration(new MessageActionItemStateConfiguration());
        modelBuilder.ApplyConfiguration(new WatchedMailFolderConfiguration());
        modelBuilder.ApplyConfiguration(new MailFolderMessageConfiguration());

        var owners = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        modelBuilder.Entity<CleanupInstruction>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(CleanupInstruction.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MessageDigestRecord>().HasOne(owners, null).WithOne()
            .HasForeignKey(typeof(MessageDigestRecord), nameof(MessageDigestRecord.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MessageActionItemStateRecord>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(MessageActionItemStateRecord.OwnerId)).OnDelete(DeleteBehavior.Cascade);

        var settings = modelBuilder.Entity<MailSettingsRow>();
        settings.ToTable("settings");
        settings.HasKey(row => new { row.OwnerId, row.ConnectionAlias });
        settings.Property(row => row.ConnectionAlias).HasMaxLength(64);
        settings.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.ConnectionAlias }).OnDelete(DeleteBehavior.Cascade);

        var selection = modelBuilder.Entity<MailboxSelectionRow>();
        selection.ToTable("mailbox_selections");
        selection.HasKey(row => row.OwnerId);
        selection.Property(row => row.ConnectionAlias).HasMaxLength(64);
        selection.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.ConnectionAlias }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MailModelDesignFactory : PluginMigrationsDesignFactory<MailModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb", npgsql => npgsql.UseVector());
}

internal static class MailModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailModel() => builder.AddDbModelPlugin<MailModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal Guid RequiredOwnerId => db.CurrentOwnerId
            ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");

        internal Task LockUserAsync(CancellationToken ct) => db.LockOwnerAsync(ct);

        internal DbSet<InboxMessageRecord> InboxMessages => db.Set<InboxMessageRecord>();
        internal IQueryable<InboxMessageRecord> InboxMessagesWithHandoffs =>
            db.InboxMessages.IgnoreQueryFilters([InboxMessageConfiguration.VisibleMembership]);
        internal DbSet<InboxSyncState> InboxSyncStates => db.Set<InboxSyncState>();
        internal DbSet<InboxTriageState> InboxTriageStates => db.Set<InboxTriageState>();
        internal DbSet<MessageEmbedding> MessageEmbeddings => db.Set<MessageEmbedding>();
        internal DbSet<CleanupPlan> CleanupPlans => db.Set<CleanupPlan>();
        internal DbSet<CleanupPlanItem> CleanupPlanItems => db.Set<CleanupPlanItem>();
        internal DbSet<InboxSenderPreference> InboxSenderPreferences => db.Set<InboxSenderPreference>();
        internal DbSet<MessageDigestRecord> MessageDigests => db.Set<MessageDigestRecord>();
        internal DbSet<MessageDigestThreadRecord> MessageDigestThreads => db.Set<MessageDigestThreadRecord>();
        internal DbSet<MessageActionItemRecord> MessageActionItems => db.Set<MessageActionItemRecord>();
        internal DbSet<MessageActionItemStateRecord> MessageActionItemStates => db.Set<MessageActionItemStateRecord>();
        internal DbSet<InboxKeepVector> InboxKeepVectors => db.Set<InboxKeepVector>();
        internal DbSet<CleanupInstruction> CleanupInstructions => db.Set<CleanupInstruction>();
        internal DbSet<PreparedMailboxOperationRecord> PreparedMailboxOperations => db.Set<PreparedMailboxOperationRecord>();
        internal DbSet<MailboxSelectionRow> MailboxSelections => db.Set<MailboxSelectionRow>();
        internal DbSet<WatchedMailFolderRecord> WatchedMailFolders => db.Set<WatchedMailFolderRecord>();
        internal DbSet<MailFolderMessageRecord> MailFolderMessages => db.Set<MailFolderMessageRecord>();
        internal DbSet<AccountConnection> AccountConnections => db.Set<AccountConnection>();
    }
}

/// <summary>An owner context in a transaction holding the owner lock. Dispose it; commit to keep its writes.</summary>
internal sealed class OwnerLockedDb : IAsyncDisposable
{
    private OwnerLockedDb(TayOsDbContextBase db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        Db = db;
        Transaction = transaction;
    }

    public TayOsDbContextBase Db { get; }
    private Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction Transaction { get; }

    public static async Task<OwnerLockedDb> OpenAsync(IUserDbContextFactory contexts, CancellationToken ct)
    {
        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.LockOwnerAsync(ct);
            return new(db, transaction);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public Task CommitAsync(CancellationToken ct) => Transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await Transaction.DisposeAsync();
        await Db.DisposeAsync();
    }
}
