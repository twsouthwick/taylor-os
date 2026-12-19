using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class CopilotSessionConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<CopilotSession>
{
    public void Configure(EntityTypeBuilder<CopilotSession> entity)
    {
        entity.ToTable("copilot_sessions");
        entity.HasKey(s => s.Id);
        entity.HasAlternateKey(s => new { s.OwnerId, s.Id });
        entity.HasQueryFilter(s => context.CurrentOwnerId == s.OwnerId);
        entity.Property(s => s.OwnerId).IsConcurrencyToken();
        entity.Property(s => s.Agent).HasMaxLength(128);
        entity.Property(s => s.Model).HasMaxLength(128);
        entity.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
        entity.HasIndex(s => new { s.OwnerId, s.StartedAtUtc });
        entity.HasIndex(s => new { s.JobId, s.Attempt });
        entity.HasIndex(s => s.EndedAtUtc).HasFilter(""" "EndedAtUtc" IS NOT NULL """);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Cascade);
        // The composite key ties a session to a job of the same owner; deleting the job deletes its sessions.
        entity.HasOne<Job>().WithMany().HasForeignKey(s => new { s.OwnerId, s.JobId })
            .HasPrincipalKey(j => new { j.OwnerId, j.Id }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CopilotSessionEventConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<CopilotSessionEvent>
{
    public void Configure(EntityTypeBuilder<CopilotSessionEvent> entity)
    {
        entity.ToTable("copilot_session_events");
        entity.HasKey(e => new { e.SessionId, e.Sequence });
        entity.HasQueryFilter(e => context.CurrentOwnerId == e.OwnerId);
        entity.Property(e => e.OwnerId).IsConcurrencyToken();
        entity.Property(e => e.Type).HasConversion<string>().HasMaxLength(32);
        entity.ToTable(table => table.HasCheckConstraint("CK_copilot_session_events_Sequence", """ "Sequence" > 0 """));
        entity.HasOne<CopilotSession>().WithMany().HasForeignKey(e => new { e.OwnerId, e.SessionId })
            .HasPrincipalKey(s => new { s.OwnerId, s.Id }).OnDelete(DeleteBehavior.Cascade);
    }
}
