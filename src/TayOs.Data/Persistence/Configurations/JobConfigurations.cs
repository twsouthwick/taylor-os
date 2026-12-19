using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class JobConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> entity)
    {
        const string active = """ "Status" IN ('Queued', 'Running') """;
        entity.ToTable("jobs");
        entity.HasKey(j => j.Id);
        entity.HasQueryFilter(j => context.CurrentOwnerId == j.OwnerId);
        entity.Property(j => j.OwnerId).IsConcurrencyToken();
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
    }
}

internal sealed class JobRequestAliasConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<JobRequestAlias>
{
    public void Configure(EntityTypeBuilder<JobRequestAlias> entity)
    {
        entity.ToTable("job_request_aliases");
        entity.HasKey(a => new { a.OwnerId, a.IdempotencyKey });
        entity.HasQueryFilter(a => context.CurrentOwnerId == a.OwnerId);
        entity.Property(a => a.IdempotencyKey).HasMaxLength(128);
        entity.HasIndex(a => a.JobId);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(a => a.OwnerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Job>().WithMany().HasForeignKey(a => a.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}
