using Microsoft.EntityFrameworkCore;
using TayOs.Plugins;

namespace TayOs.Jobs;

internal sealed class JobsModel : IDbModelBuilderPlugin
{
    public string Name => "jobs";
    public string Schema => "jobs";

    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new JobConfiguration());
        modelBuilder.ApplyConfiguration(new JobRequestAliasConfiguration());
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        modelBuilder.Entity<Job>().HasOne(owner, null).WithMany()
            .HasForeignKey(nameof(Job.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JobRequestAlias>().HasOne(owner, null).WithMany()
            .HasForeignKey(nameof(JobRequestAlias.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class JobsModelDesignFactory : PluginMigrationsDesignFactory<JobsModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class JobsModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddJobsModel() => builder.AddDbModelPlugin<JobsModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<Job> Jobs => db.Set<Job>();
        internal DbSet<JobRequestAlias> JobRequestAliases => db.Set<JobRequestAlias>();
    }
}
