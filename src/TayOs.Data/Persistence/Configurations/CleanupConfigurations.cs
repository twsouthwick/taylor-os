using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class CleanupPlanConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<CleanupPlan>
{
    public void Configure(EntityTypeBuilder<CleanupPlan> entity)
    {
        entity.ToTable("cleanup_plans");
        entity.HasKey(p => new { p.OwnerId, p.Id });
        entity.HasQueryFilter(p => context.CurrentOwnerId == p.OwnerId);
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
    }
}

internal sealed class CleanupPlanItemConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<CleanupPlanItem>
{
    public void Configure(EntityTypeBuilder<CleanupPlanItem> entity)
    {
        entity.ToTable("cleanup_plan_items");
        entity.HasKey(i => new { i.OwnerId, i.PlanId, i.ProviderMessageId });
        entity.HasQueryFilter(i => context.CurrentOwnerId == i.OwnerId);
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
        entity.Property(i => i.UnsubscribeFingerprint).HasMaxLength(64);
        entity.Property(i => i.UnsubscribeOutcome).HasConversion<string>().HasMaxLength(32);
    }
}

internal sealed class CleanupInstructionConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<CleanupInstruction>
{
    public void Configure(EntityTypeBuilder<CleanupInstruction> entity)
    {
        entity.ToTable("cleanup_instructions");
        entity.HasKey(i => new { i.OwnerId, i.Id });
        entity.HasQueryFilter(i => context.CurrentOwnerId == i.OwnerId);
        entity.Property(i => i.MailboxAlias).HasMaxLength(64);
        entity.Property(i => i.Name).HasMaxLength(CleanupInstruction.MaxNameLength).IsRequired();
        entity.Property(i => i.Text).HasMaxLength(CleanupInstruction.MaxTextLength).IsRequired();
        entity.HasIndex(i => new { i.OwnerId, i.MailboxAlias });
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(i => i.OwnerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(i => new { i.OwnerId, i.MailboxAlias })
            .IsRequired(false).OnDelete(DeleteBehavior.Cascade);
    }
}
