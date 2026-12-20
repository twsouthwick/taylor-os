using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Testing.Plugin;

/// <summary>A note on one of the owner's connections, stored by the test plugin in its own schema.</summary>
public sealed class TestPluginNote : IOwnedEntity
{
    public Guid Id { get; set; }

    public Guid OwnerId { get; set; }

    public string ConnectionAlias { get; set; } = default!;

    public string Text { get; set; } = default!;
}

public sealed class TestPlugin : IDbModelBuilderPlugin
{
    public const string PluginName = "test_plugin";

    public string Name => PluginName;

    public string? Schema => PluginName;

    public void Configure(ModelBuilder modelBuilder)
    {
        var note = modelBuilder.Entity<TestPluginNote>();
        note.ToTable("test_plugin_notes");
        note.HasKey(n => n.Id);
        note.Property(n => n.ConnectionAlias).HasMaxLength(64);
        note.Property(n => n.Text).HasMaxLength(256);
        note.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(n => new { n.OwnerId, n.ConnectionAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public static class TestPluginSets
{
    extension(TayOsDbContextBase db)
    {
        public DbSet<TestPluginNote> TestPluginNotes => db.Set<TestPluginNote>();
    }
}

public sealed class TestPluginDesignFactory : PluginMigrationsDesignFactory<TestPlugin>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}
