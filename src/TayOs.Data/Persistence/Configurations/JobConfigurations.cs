using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TayOs.Models;

namespace TayOs.Data;

internal sealed class JobConfiguration : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> entity)
    {
        const string active = """ "Status" IN ('Queued', 'Running') """;
        entity.ToTable("jobs");
        entity.HasKey(j => j.Id);
        entity.Property(j => j.OwnerId).IsConcurrencyToken();
        entity.Property(j => j.Sequence).UseIdentityAlwaysColumn();
        entity.Property(j => j.Kind).HasConversion(kind => kind.Name, name => new JobKind(name)).HasMaxLength(JobKind.MaxLength);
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
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(j => new { j.OwnerId, Alias = j.ConnectionAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class JobRequestAliasConfiguration : IEntityTypeConfiguration<JobRequestAlias>
{
    public void Configure(EntityTypeBuilder<JobRequestAlias> entity)
    {
        entity.ToTable("job_request_aliases");
        entity.HasKey(a => new { a.OwnerId, a.IdempotencyKey });
        entity.Property(a => a.IdempotencyKey).HasMaxLength(128);
        entity.HasIndex(a => a.JobId);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(a => a.OwnerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Job>().WithMany().HasForeignKey(a => a.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}
