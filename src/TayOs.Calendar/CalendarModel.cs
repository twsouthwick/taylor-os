using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Calendar;

internal sealed class CalendarSettingsRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string ConnectionAlias { get; init; }
    public string? ExcludedCalendarIds { get; set; }
    public string? AgentSelectionRevisions { get; set; }
    public DateTimeOffset? SyncedAt { get; set; }
}

internal sealed class CalendarPlanRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid PreviewId { get; init; }
    public required string ConnectionAlias { get; init; }
    public DateTimeOffset Expires { get; set; }
    public required byte[] ProtectedPlan { get; set; }
}

internal sealed class CalendarModel : IDbModelBuilderPlugin
{
    public string Name => "calendar";
    public string Schema => "calendar";

    public void Configure(ModelBuilder modelBuilder)
    {
        var settings = modelBuilder.Entity<CalendarSettingsRow>();
        settings.ToTable("settings");
        settings.HasKey(row => new { row.OwnerId, row.ConnectionAlias });
        settings.Property(row => row.ExcludedCalendarIds).HasColumnType("jsonb");
        settings.Property(row => row.AgentSelectionRevisions).HasColumnType("jsonb");
        settings.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.ConnectionAlias }).OnDelete(DeleteBehavior.Cascade);

        var plans = modelBuilder.Entity<CalendarPlanRow>();
        plans.ToTable("change_plans");
        plans.HasKey(row => new { row.OwnerId, row.PreviewId });
        plans.HasIndex(row => row.Expires);
        plans.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.ConnectionAlias }).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CalendarModelDesignFactory : PluginMigrationsDesignFactory<CalendarModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class CalendarModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarModel() => builder.AddDbModelPlugin<CalendarModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<CalendarSettingsRow> CalendarSettings => db.Set<CalendarSettingsRow>();
        internal DbSet<CalendarPlanRow> CalendarPlans => db.Set<CalendarPlanRow>();
    }
}
