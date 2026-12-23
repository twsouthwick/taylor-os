namespace TayOs.Today;

/// <summary>
/// An owner's daily Today Paper curation time. <see cref="NextDueUtc"/> is the next time the scheduler should look at
/// this owner; it is null while the schedule is paused. <see cref="LastEditionDate"/> is the latest local edition date
/// that was queued or already curated, so a day is never curated twice by the schedule.
/// </summary>
internal sealed class TodayPaperScheduleRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public bool Enabled { get; set; }
    public TimeOnly LocalTime { get; set; }
    public required string TimeZoneId { get; set; }
    public DateTimeOffset? NextDueUtc { get; set; }
    public DateOnly? LastEditionDate { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class TodayModel : IDbModelBuilderPlugin
{
    public string Name => "today";
    public string Schema => "today";

    public void Configure(ModelBuilder modelBuilder)
    {
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);

        var schedules = modelBuilder.Entity<TodayPaperScheduleRow>();
        schedules.ToTable("paper_schedules");
        schedules.HasKey(schedule => schedule.OwnerId);
        schedules.HasIndex(schedule => new { schedule.Enabled, schedule.NextDueUtc });
        schedules.Property(schedule => schedule.TimeZoneId).HasMaxLength(64);
        schedules.HasOne(owner, null).WithMany().HasForeignKey(nameof(TodayPaperScheduleRow.OwnerId))
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class TodayModelDesignFactory : PluginMigrationsDesignFactory<TodayModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class TodayModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTodayModel() => builder.AddDbModelPlugin<TodayModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<TodayPaperScheduleRow> TodayPaperSchedules => db.Set<TodayPaperScheduleRow>();
    }
}
