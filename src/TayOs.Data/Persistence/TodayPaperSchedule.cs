using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

/// <summary>
/// An owner's daily Today Paper curation time. <see cref="NextDueUtc"/> is the next time the scheduler should look at
/// this owner; it is null while the schedule is paused. <see cref="LastEditionDate"/> is the latest local edition date
/// that was queued or already curated, so a day is never curated twice by the schedule.
/// </summary>
internal sealed class TodayPaperSchedule : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public bool Enabled { get; set; }
    public TimeOnly LocalTime { get; set; }
    public required string TimeZoneId { get; set; }
    public DateTimeOffset? NextDueUtc { get; set; }
    public DateOnly? LastEditionDate { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class TodayPaperScheduleConfiguration : IEntityTypeConfiguration<TodayPaperSchedule>
{
    public void Configure(EntityTypeBuilder<TodayPaperSchedule> entity)
    {
        entity.ToTable("today_paper_schedules");
        entity.HasKey(schedule => schedule.OwnerId);
        entity.HasIndex(schedule => new { schedule.Enabled, schedule.NextDueUtc });
        entity.Property(schedule => schedule.TimeZoneId).HasMaxLength(64);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(schedule => schedule.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
