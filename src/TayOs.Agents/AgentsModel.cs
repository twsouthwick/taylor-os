namespace TayOs.Agents;

/// <summary>
/// Agent definitions, revisions, schedules, and built-in visibility preferences in the <c>agents</c> schema.
/// Every row belongs to an owner and is removed with them.
/// </summary>
internal sealed class AgentsModel : IDbModelBuilderPlugin
{
    internal const string SchemaName = "agents";

    public string Name => "agents";
    public string Schema => SchemaName;

    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new PrivateAgentDefinitionConfiguration());
        modelBuilder.ApplyConfiguration(new PrivateAgentRevisionConfiguration());
        modelBuilder.ApplyConfiguration(new AgentScheduleConfiguration());

        var owners = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        modelBuilder.Entity<HiddenBuiltInAgent>(entity =>
        {
            entity.ToTable("hidden_built_in_agents");
            entity.HasKey(row => new { row.OwnerId, row.AgentId });
            entity.Property(row => row.AgentId).HasMaxLength(128);
            entity.HasOne(owners, null).WithMany().HasForeignKey(nameof(HiddenBuiltInAgent.OwnerId))
                .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<PrivateAgentDefinition>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(PrivateAgentDefinition.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AgentSchedule>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(AgentSchedule.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class HiddenBuiltInAgent : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AgentId { get; set; }
}

internal static class AgentsModelRegistration
{
    extension(TayOsDbContextBase db)
    {
        internal DbSet<PrivateAgentDefinition> PrivateAgentDefinitions => db.Set<PrivateAgentDefinition>();
        internal DbSet<PrivateAgentRevision> PrivateAgentRevisions => db.Set<PrivateAgentRevision>();
        internal DbSet<AgentSchedule> AgentSchedules => db.Set<AgentSchedule>();

        internal Guid RequiredOwnerId => db.CurrentOwnerId
            ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");
    }

    extension(IUserData data)
    {
        /// <summary>Opens the current owner's context in a transaction that holds the owner lock.</summary>
        internal async Task<OwnerLockedDb> CreateOwnerLockedAsync(CancellationToken ct)
        {
            var db = await data.CreateDbContextAsync(ct);
            try
            {
                var transaction = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    await db.LockOwnerAsync(ct);
                    return new(db, transaction);
                }
                catch
                {
                    await transaction.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
    }
}

/// <summary>An owner context in a transaction holding the owner lock. Dispose it; commit to keep its writes.</summary>
internal sealed class OwnerLockedDb(TayOsDbContextBase db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    : IAsyncDisposable
{
    public TayOsDbContextBase Db => db;

    public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await db.DisposeAsync();
    }
}
