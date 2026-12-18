using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Pgvector;

namespace TayOs.Data;

/// <summary>
/// EF Core backing store for the whole taylor-os app - not just mailbox data. The database
/// itself is provisioned by <c>TayOs.AppHost</c> as a single Postgres resource named "taylordb";
/// this context never hardcodes a connection string, it is supplied via configuration (populated
/// by Aspire's <c>WithReference(...)</c>). Mailbox-related entities live here today; future
/// domains should add their own <c>DbSet</c>s and a dedicated <c>Configure*</c> method below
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

    internal DbSet<InboxMessageRecord> InboxMessages => Set<InboxMessageRecord>();

    internal DbSet<InboxSyncState> InboxSyncStates => Set<InboxSyncState>();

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

    internal DbSet<NewsEntry> NewsEntries => Set<NewsEntry>();
    internal DbSet<NewsCredential> NewsCredentials => Set<NewsCredential>();
    internal DbSet<NewsPublisherSession> NewsPublisherSessions => Set<NewsPublisherSession>();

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
        ConfigureOwner(modelBuilder);
        ConfigureMailbox(modelBuilder);
        ConfigureJobs(modelBuilder);
        ConfigureInbox(modelBuilder);
        ConfigureMessageDigest(modelBuilder);
        ConfigureNews(modelBuilder);
        modelBuilder.Entity<DataProtectionKeyRecord>(entity =>
        {
            entity.ToTable("data_protection_keys");
            entity.HasKey(key => key.FriendlyName);
            entity.Property(key => key.FriendlyName).HasMaxLength(256);
            entity.Property(key => key.Xml).IsRequired();
        });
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

    private void ConfigureOwner(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OwnerRecord>(entity =>
        {
            entity.ToTable("owners");
            entity.HasKey(owner => owner.Id);
            entity.HasQueryFilter(owner => CurrentOwnerId == owner.Id);
            entity.Property<uint>("xmin").IsRowVersion();
        });

        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.ToTable("app_users");
            entity.HasKey(user => user.OwnerId);
            entity.HasQueryFilter(user => CurrentOwnerId == user.OwnerId);
            entity.Property(user => user.Issuer).HasMaxLength(512).UseCollation("C");
            entity.Property(user => user.Subject).HasMaxLength(255).UseCollation("C");
            entity.Property(user => user.Email).HasMaxLength(320);
            entity.HasIndex(user => new { user.Issuer, user.Subject }).IsUnique().HasDatabaseName(AppUserIdentityIndex);
            entity.HasOne<OwnerRecord>()
                .WithOne()
                .HasForeignKey<AppUser>(user => user.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ConfigureMailbox(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MailboxAccount>(entity =>
        {
            entity.ToTable("mailbox_accounts");
            entity.HasKey(a => new { a.OwnerId, a.Alias });
            entity.HasQueryFilter(a => CurrentOwnerId == a.OwnerId);
            entity.Property(a => a.Alias).HasMaxLength(64);
            entity.Property(a => a.Provider).HasMaxLength(32).IsRequired();
            entity.Property(a => a.DisplayName).HasMaxLength(256);
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasOne<OwnerRecord>()
                .WithMany()
                .HasForeignKey(a => a.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);

            // Selection lives on the account row itself rather than a separate singleton
            // "current selection" table - a partial unique index enforces at most one
            // selection for each owner.
            entity.HasIndex(a => new { a.OwnerId, a.IsSelected })
                .IsUnique()
                .HasFilter("\"IsSelected\" = true");
        });

        modelBuilder.Entity<PreparedMailboxOperationRecord>(entity =>
        {
            entity.ToTable("prepared_mailbox_operations");
            entity.HasKey(o => new { o.OwnerId, o.OperationId });
            entity.HasQueryFilter(o => CurrentOwnerId == o.OwnerId);
            entity.Property(o => o.OperationId).HasMaxLength(64);
            entity.Property(o => o.Type).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(o => o.MailboxAlias).HasMaxLength(64).IsRequired();
            entity.Property(o => o.Folder).HasMaxLength(256).IsRequired();
            entity.Property(o => o.Summary).HasMaxLength(1024).IsRequired();
            entity.Property(o => o.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasIndex(o => new { o.OwnerId, o.ExpiresAtUtc });
            entity.HasIndex(o => o.ExpiresAtUtc);
            entity.HasOne<MailboxAccount>()
                .WithMany()
                .HasForeignKey(o => new { o.OwnerId, o.MailboxAlias })
                .HasConstraintName(PreparedOperationAccountForeignKey)
                .OnDelete(DeleteBehavior.Cascade);

            // Message IDs are an opaque, order-preserving list with no relational value of their
            // own, so they are stored as a single JSON column rather than a child table.
            var messageIdsProperty = entity.Property(o => o.MessageIds)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>());
            messageIdsProperty.Metadata.SetValueComparer(new ValueComparer<List<string>>(
                (left, right) => (left ?? new List<string>()).SequenceEqual(right ?? new List<string>()),
                value => value.Aggregate(0, (hash, id) => HashCode.Combine(hash, id.GetHashCode())),
                value => value.ToList()));
        });

        modelBuilder.Entity<ConnectedAccount>(entity =>
        {
            entity.ToTable("connected_accounts");
            entity.HasKey(a => new { a.OwnerId, a.Provider, a.ProviderAccountId });
            entity.HasQueryFilter(a => CurrentOwnerId == a.OwnerId);
            entity.Property(a => a.Provider).HasMaxLength(32);
            entity.Property(a => a.ProviderAccountId).HasMaxLength(255).UseCollation("C");
            entity.Property(a => a.ConnectionId).HasMaxLength(64);
            entity.Property(a => a.ProtectedTokens).IsRequired();
            entity.Property(a => a.ExcludedCalendarIds).HasColumnType("jsonb");
            entity.HasOne(a => a.Mailbox).WithOne()
                .HasForeignKey<ConnectedAccount>(a => new { a.OwnerId, a.ConnectionId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Deliberately not tied to the connection, so a disconnect's bump survives the connection's deletion.
        modelBuilder.Entity<ConnectionCacheGeneration>(entity =>
        {
            entity.ToTable("connection_cache_generations");
            entity.HasKey(g => new { g.OwnerId, g.ConnectionId });
            entity.HasQueryFilter(g => CurrentOwnerId == g.OwnerId);
            entity.Property(g => g.ConnectionId).HasMaxLength(64);
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(g => g.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ConfigureJobs(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Job>(entity =>
        {
            const string active = """ "Status" IN ('Queued', 'Running') """;
            entity.ToTable("jobs");
            entity.HasKey(j => j.Id);
            entity.HasQueryFilter(j => CurrentOwnerId == j.OwnerId);
            entity.Property(j => j.Sequence).UseIdentityAlwaysColumn();
            entity.Property(j => j.Kind).HasConversion<string>().HasMaxLength(32);
            entity.Property(j => j.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(j => j.Lane).HasMaxLength(64);
            entity.Property(j => j.IdempotencyKey).HasMaxLength(128);
            entity.Property(j => j.ConnectionAlias).HasMaxLength(64);
            entity.Property(j => j.Payload).HasColumnType("jsonb");
            entity.Property(j => j.Result).HasColumnType("jsonb");
            entity.HasIndex(j => new { j.OwnerId, j.IdempotencyKey }).IsUnique();
            entity.HasIndex(j => new { j.OwnerId, j.UpdatedAt });
            entity.HasIndex(j => new { j.OwnerId, j.Lane, j.Sequence }).HasFilter(active);
            entity.HasIndex(j => j.Sequence).HasFilter(active);
            entity.HasIndex(j => j.LeaseUntil).HasFilter(""" "Status" = 'Running' """);
            entity.HasIndex(j => j.CompletedAt).HasFilter(""" "CompletedAt" IS NOT NULL """);
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(j => j.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(j => new { j.OwnerId, Alias = j.ConnectionAlias })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JobRequestAlias>(entity =>
        {
            entity.ToTable("job_request_aliases");
            entity.HasKey(a => new { a.OwnerId, a.IdempotencyKey });
            entity.HasQueryFilter(a => CurrentOwnerId == a.OwnerId);
            entity.Property(a => a.IdempotencyKey).HasMaxLength(128);
            entity.HasIndex(a => a.JobId);
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(a => a.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Job>().WithMany().HasForeignKey(a => a.JobId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ConfigureInbox(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InboxSyncState>(entity =>
        {
            entity.ToTable("inbox_sync_states");
            entity.HasKey(s => new { s.OwnerId, s.MailboxAlias });
            entity.HasQueryFilter(s => CurrentOwnerId == s.OwnerId);
            entity.Property(s => s.MailboxAlias).HasMaxLength(64);
            entity.Property(s => s.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(s => s.LastError).HasMaxLength(256);
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(s => new { s.OwnerId, s.MailboxAlias })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InboxMessageRecord>(entity =>
        {
            entity.ToTable("inbox_messages");
            entity.HasKey(m => new { m.OwnerId, m.MailboxAlias, m.ProviderMessageId });
            entity.HasQueryFilter(m => CurrentOwnerId == m.OwnerId);
            entity.Property(m => m.MailboxAlias).HasMaxLength(64);
            entity.Property(m => m.ProviderMessageId).HasMaxLength(512).UseCollation("C");
            entity.Property(m => m.Sender).HasMaxLength(256);
            entity.Property(m => m.SenderKey).HasMaxLength(256).UseCollation("C");
            entity.Property(m => m.Subject).HasMaxLength(512);
            entity.Property(m => m.ConversationId).HasMaxLength(512).UseCollation("C");
            entity.Property(m => m.Attention).HasConversion<string>().HasMaxLength(32);
            entity.Property(m => m.Suggestion).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(m => new { m.OwnerId, m.ReceivedAtUtc });
            entity.HasIndex(m => new { m.OwnerId, m.MailboxAlias, m.ConversationId });
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(m => new { m.OwnerId, m.MailboxAlias })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageEmbedding>(entity =>
        {
            entity.ToTable("message_embeddings");
            entity.HasKey(e => new { e.OwnerId, e.MailboxAlias, e.ProviderMessageId });
            entity.HasQueryFilter(e => CurrentOwnerId == e.OwnerId);
            entity.Property(e => e.MailboxAlias).HasMaxLength(64);
            entity.Property(e => e.ProviderMessageId).HasMaxLength(512).UseCollation("C");
            entity.Property(e => e.Model).HasMaxLength(256).IsRequired();
            entity.Property(e => e.Vector).HasColumnType("vector");
            entity.HasOne<InboxMessageRecord>().WithOne()
                .HasForeignKey<MessageEmbedding>(e => new { e.OwnerId, e.MailboxAlias, e.ProviderMessageId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InboxSenderPreference>(entity =>
        {
            entity.ToTable("inbox_sender_preferences");
            entity.HasKey(p => new { p.OwnerId, p.MailboxAlias, p.SenderKey });
            entity.HasQueryFilter(p => CurrentOwnerId == p.OwnerId);
            entity.Property(p => p.MailboxAlias).HasMaxLength(64);
            entity.Property(p => p.SenderKey).HasMaxLength(256).UseCollation("C");
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(p => new { p.OwnerId, p.MailboxAlias })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InboxKeepVector>(entity =>
        {
            entity.ToTable("inbox_keep_vectors");
            entity.HasKey(k => new { k.OwnerId, k.MailboxAlias, k.SenderKey, k.ProviderMessageId });
            entity.HasQueryFilter(k => CurrentOwnerId == k.OwnerId);
            entity.Property(k => k.MailboxAlias).HasMaxLength(64);
            entity.Property(k => k.SenderKey).HasMaxLength(256).UseCollation("C");
            entity.Property(k => k.ProviderMessageId).HasMaxLength(512).UseCollation("C");
            entity.Property(k => k.Model).HasMaxLength(256).IsRequired();
            entity.Property(k => k.Vector).HasColumnType("vector");
            entity.HasOne<InboxSenderPreference>().WithMany()
                .HasForeignKey(k => new { k.OwnerId, k.MailboxAlias, k.SenderKey })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CleanupPlan>(entity =>
        {
            entity.ToTable("cleanup_plans");
            entity.HasKey(p => new { p.OwnerId, p.Id });
            entity.HasQueryFilter(p => CurrentOwnerId == p.OwnerId);
            entity.Property(p => p.MailboxAlias).HasMaxLength(64);
            entity.Property(p => p.Provider).HasMaxLength(32);
            entity.Property(p => p.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(p => p.Source).HasConversion<string>().HasMaxLength(32).HasDefaultValue(CleanupPlanSource.Suggestions)
                .HasSentinel((CleanupPlanSource)(-1));
            entity.Property(p => p.Digest).HasMaxLength(64);
            entity.Property(p => p.SemanticModel).HasMaxLength(256);
            entity.HasIndex(p => new { p.OwnerId, p.MailboxAlias, p.CreatedAtUtc });
            entity.HasIndex(p => p.CreatedAtUtc);
            entity.HasIndex(p => new { p.OwnerId, p.ApplyJobId }).IsUnique().HasFilter("\"ApplyJobId\" IS NOT NULL");
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(p => new { p.OwnerId, p.MailboxAlias })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(p => p.Items).WithOne().HasForeignKey(i => new { i.OwnerId, i.PlanId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CleanupPlanItem>(entity =>
        {
            entity.ToTable("cleanup_plan_items");
            entity.HasKey(i => new { i.OwnerId, i.PlanId, i.ProviderMessageId });
            entity.HasQueryFilter(i => CurrentOwnerId == i.OwnerId);
            entity.Property(i => i.ProviderMessageId).HasMaxLength(512).UseCollation("C");
            entity.Property(i => i.Action).HasConversion<string>().HasMaxLength(32);
            entity.Property(i => i.DestinationId).HasMaxLength(64);
            entity.Property(i => i.GroupKey).HasMaxLength(32);
            entity.Property(i => i.SenderKey).HasMaxLength(256).UseCollation("C");
            entity.Property(i => i.Sender).HasMaxLength(256);
            entity.Property(i => i.Subject).HasMaxLength(512);
            entity.Property(i => i.Outcome).HasConversion<string>().HasMaxLength(32);
            entity.Property(i => i.OutcomeReason).HasMaxLength(256);
            entity.Property(i => i.Reason).HasMaxLength(200);
        });

        modelBuilder.Entity<CleanupInstruction>(entity =>
        {
            entity.ToTable("cleanup_instructions");
            entity.HasKey(i => new { i.OwnerId, i.Id });
            entity.HasQueryFilter(i => CurrentOwnerId == i.OwnerId);
            entity.Property(i => i.MailboxAlias).HasMaxLength(64);
            entity.Property(i => i.Name).HasMaxLength(CleanupInstruction.MaxNameLength).IsRequired();
            entity.Property(i => i.Text).HasMaxLength(CleanupInstruction.MaxTextLength).IsRequired();
            entity.HasIndex(i => new { i.OwnerId, i.MailboxAlias });
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(i => i.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(i => new { i.OwnerId, i.MailboxAlias })
                .IsRequired(false).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ConfigureMessageDigest(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MessageDigestRecord>(entity =>
        {
            entity.ToTable("message_digests");
            entity.HasKey(d => d.OwnerId);
            entity.HasQueryFilter(d => CurrentOwnerId == d.OwnerId);
            entity.Property(d => d.Model).HasMaxLength(256);
            entity.Property(d => d.PromptVersion).HasMaxLength(32);
            entity.HasOne<OwnerRecord>().WithOne().HasForeignKey<MessageDigestRecord>(d => d.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageDigestThreadRecord>(entity =>
        {
            entity.ToTable("message_digest_threads");
            entity.HasKey(t => new { t.OwnerId, t.ThreadKey });
            entity.HasQueryFilter(t => CurrentOwnerId == t.OwnerId);
            entity.Property(t => t.ThreadKey).HasMaxLength(256).UseCollation("C");
            entity.Property(t => t.ConnectionAlias).HasMaxLength(64);
            entity.Property(t => t.ContentHash).HasMaxLength(64);
            entity.Property(t => t.Model).HasMaxLength(256);
            entity.Property(t => t.PromptVersion).HasMaxLength(32);
            entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(t => new { t.OwnerId, t.ConnectionAlias })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageActionItemRecord>(entity =>
        {
            entity.ToTable("message_action_items");
            entity.HasKey(i => new { i.OwnerId, i.ItemKey });
            entity.HasQueryFilter(i => CurrentOwnerId == i.OwnerId);
            entity.Property(i => i.ItemKey).HasMaxLength(64).UseCollation("C");
            entity.Property(i => i.ThreadKey).HasMaxLength(256).UseCollation("C");
            entity.Property(i => i.AskedOf).HasMaxLength(16);
            entity.HasOne<MessageDigestThreadRecord>().WithMany().HasForeignKey(i => new { i.OwnerId, i.ThreadKey })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageActionItemStateRecord>(entity =>
        {
            entity.ToTable("message_action_item_states");
            entity.HasKey(s => new { s.OwnerId, s.ItemKey });
            entity.HasQueryFilter(s => CurrentOwnerId == s.OwnerId);
            entity.Property(s => s.ItemKey).HasMaxLength(64).UseCollation("C");
            entity.Property(s => s.State).HasMaxLength(16);
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ConfigureNews(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NewsSubscription>(entity =>
        {
            entity.ToTable("news_subscriptions");
            entity.HasKey(feed => new { feed.OwnerId, feed.Id });
            entity.HasQueryFilter(feed => CurrentOwnerId == feed.OwnerId);
            entity.Property(feed => feed.FeedUrl).HasMaxLength(2048).UseCollation("C");
            entity.Property(feed => feed.Title).HasMaxLength(256);
            entity.Property(feed => feed.SiteUrl).HasMaxLength(2048);
            entity.Property(feed => feed.Group).HasMaxLength(256);
            entity.Property(feed => feed.ValidatorUrl).HasMaxLength(2048);
            entity.Property(feed => feed.DocumentHash).HasMaxLength(64);
            entity.Property(feed => feed.RefreshError).HasMaxLength(256);
            entity.Property(feed => feed.Version).IsRowVersion();
            entity.HasIndex(feed => new { feed.OwnerId, feed.FeedUrl }).IsUnique();
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(feed => feed.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsEntry>(entity =>
        {
            entity.ToTable("news_entries");
            entity.HasKey(entry => new { entry.OwnerId, entry.SubscriptionId, entry.Key });
            entity.HasQueryFilter(entry => CurrentOwnerId == entry.OwnerId);
            entity.Property(entry => entry.Key).HasMaxLength(64);
            entity.Property(entry => entry.ContentHash).HasMaxLength(64);
            entity.Property(entry => entry.FeedTitle).HasMaxLength(256);
            entity.Property(entry => entry.Title).HasMaxLength(256);
            entity.Property(entry => entry.Url).HasMaxLength(2048);
            entity.Property(entry => entry.Excerpt).HasMaxLength(1024);
            entity.Property(entry => entry.ArticleReason).HasMaxLength(256);
            entity.Property(entry => entry.ArticleText).HasMaxLength(32768);
            entity.Property(entry => entry.ArticleTitle).HasMaxLength(256);
            entity.Property(entry => entry.ArticleAuthor).HasMaxLength(256);
            entity.Property(entry => entry.ArticleCredentialOrigin).HasMaxLength(2048).UseCollation("C");
            entity.Property(entry => entry.ArticlePublisherId).HasMaxLength(64).UseCollation("C");
            entity.HasIndex(entry => new { entry.OwnerId, entry.FirstSeenAtUtc }).IsDescending(false, true);
            entity.HasIndex(entry => new { entry.OwnerId, entry.FirstSeenAtUtc, entry.SubscriptionId, entry.Key })
                .IsDescending(false, true, false, false).HasFilter("\"ArticleText\" IS NOT NULL");
            entity.HasIndex(entry => new { entry.OwnerId, entry.SubscriptionId, entry.FirstSeenAtUtc, entry.Key })
                .HasFilter("\"ArticleStatus\" IS NULL OR \"ArticleRetryAtUtc\" IS NOT NULL");
            // Removing a subscription must not erase entries already saved in the digest.
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(entry => entry.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsCredential>(entity =>
        {
            entity.ToTable("news_credentials");
            entity.HasKey(credential => new { credential.OwnerId, credential.SubscriptionId, credential.Use });
            entity.HasQueryFilter(credential => CurrentOwnerId == credential.OwnerId);
            entity.Property(credential => credential.Origin).HasMaxLength(2048).UseCollation("C");
            entity.HasOne<NewsSubscription>().WithMany()
                .HasForeignKey(credential => new { credential.OwnerId, credential.SubscriptionId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsPublisherSession>(entity =>
        {
            entity.ToTable("news_publisher_sessions");
            entity.HasKey(session => new { session.OwnerId, session.PublisherId });
            entity.HasQueryFilter(session => CurrentOwnerId == session.OwnerId);
            entity.Property(session => session.PublisherId).HasMaxLength(64).UseCollation("C");
            entity.Property(session => session.Origin).HasMaxLength(2048).UseCollation("C");
            entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(session => session.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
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
