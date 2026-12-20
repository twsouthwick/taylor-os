using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

/// <summary>
/// An owner's cron schedule for one agent. <see cref="Revision"/> changes on every edit, pause, enable or failure, so a
/// dispatch prepared for an earlier revision is rejected. <see cref="NextDueUtc"/> is the earliest tick not yet handled;
/// it is null while the schedule is paused.
/// </summary>
internal sealed class AgentSchedule : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid Id { get; set; }
    public int Revision { get; set; }
    public required string AgentId { get; set; }
    public string? AgentVersion { get; set; }
    public required string CronExpression { get; set; }
    public required string TimeZoneId { get; set; }
    public bool Enabled { get; set; }
    public required string ProtectedConfiguration { get; set; }
    public DateTimeOffset? NextDueUtc { get; set; }
    public DateTimeOffset? LastDueUtc { get; set; }
    public DateTimeOffset? LastDispatchedDueUtc { get; set; }
    public Guid? LastJobId { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastError { get; set; }
}

internal sealed class AgentScheduleConfiguration : IEntityTypeConfiguration<AgentSchedule>
{
    public void Configure(EntityTypeBuilder<AgentSchedule> entity)
    {
        entity.ToTable("agent_schedules");
        entity.HasKey(schedule => new { schedule.OwnerId, schedule.Id });
        entity.HasIndex(schedule => schedule.Id).IsUnique();
        entity.HasIndex(schedule => new { schedule.Enabled, schedule.NextDueUtc });
        entity.HasIndex(schedule => new { schedule.OwnerId, schedule.AgentId });
        entity.Property(schedule => schedule.AgentId).HasMaxLength(160);
        entity.Property(schedule => schedule.AgentVersion).HasMaxLength(128);
        entity.Property(schedule => schedule.CronExpression).HasMaxLength(120);
        entity.Property(schedule => schedule.TimeZoneId).HasMaxLength(64);
        entity.Property(schedule => schedule.LastErrorCode).HasMaxLength(64);
        entity.Property(schedule => schedule.LastError).HasMaxLength(400);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(schedule => schedule.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
