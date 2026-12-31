using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal sealed class JobConfiguration : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> entity)
    {
        const string active = """ "Status" IN ('Queued', 'Running') """;
        entity.ToTable("jobs", "jobs");
        entity.HasKey(j => j.Id);
        entity.HasAlternateKey(j => new { j.OwnerId, j.Id });
        entity.Property(j => j.OwnerId).IsConcurrencyToken();
        entity.Property(j => j.Sequence).AsIdentityAlways();
        entity.Property(j => j.Kind).HasConversion(kind => kind.Name, name => new JobKind(name)).HasMaxLength(JobKind.MaxLength);
        entity.Property(j => j.Status).HasConversion<string>().HasMaxLength(32);
        entity.Property(j => j.Lane).HasMaxLength(64);
        entity.Property(j => j.IdempotencyKey).HasMaxLength(128);
        entity.Property(j => j.ConnectionAlias).HasMaxLength(64);
        entity.Property(j => j.Payload).AsJson();
        entity.Property(j => j.Result).AsJson();
        entity.HasIndex(j => new { j.OwnerId, j.IdempotencyKey }).IsUnique();
        entity.HasIndex(j => new { j.OwnerId, j.UpdatedAt });
        entity.HasIndex(j => new { j.OwnerId, j.Lane, j.Sequence }).HasFilter(active);
        entity.HasIndex(j => j.Sequence).HasFilter(active);
        entity.HasIndex(j => j.LeaseUntil).HasFilter(""" "Status" = 'Running' """);
        entity.HasIndex(j => j.CompletedAt).HasFilter(""" "CompletedAt" IS NOT NULL """);
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(j => new { j.OwnerId, Alias = j.ConnectionAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class JobRequestAliasConfiguration : IEntityTypeConfiguration<JobRequestAlias>
{
    public void Configure(EntityTypeBuilder<JobRequestAlias> entity)
    {
        entity.ToTable("job_request_aliases", "jobs");
        entity.HasKey(a => new { a.OwnerId, a.IdempotencyKey });
        entity.Property(a => a.IdempotencyKey).HasMaxLength(128);
        entity.HasIndex(a => a.JobId);
        entity.HasOne<Job>().WithMany().HasForeignKey(a => a.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AccountSyncStateConfiguration : IEntityTypeConfiguration<AccountSyncState>
{
    public void Configure(EntityTypeBuilder<AccountSyncState> entity)
    {
        entity.ToTable("account_sync_state", "jobs");
        entity.HasKey(state => new { state.OwnerId, state.ConnectionAlias, state.Kind });
        entity.Property(state => state.ConnectionAlias).HasMaxLength(64);
        entity.Property(state => state.Kind)
            .HasConversion(kind => kind.Name, name => new JobKind(name)).HasMaxLength(JobKind.MaxLength);
        entity.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(state => new { state.OwnerId, state.ConnectionAlias }).OnDelete(DeleteBehavior.Cascade);
    }
}
