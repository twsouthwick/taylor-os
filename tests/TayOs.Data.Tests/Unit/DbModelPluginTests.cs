using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using TayOs.Testing.Plugin;
using TayOs.Testing.Postgres;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class DbModelPluginTests
{
    [Fact]
    public void PlatformMigrationsExcludeThePluginsTablesAndHaveNoPendingChanges()
    {
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());

        var note = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TestPluginNote))!;
        Assert.Equal(TestPlugin.PluginName, note.PluginName());
        Assert.Equal(TestPlugin.PluginName, note.GetSchema());
        Assert.True(note.IsTableExcludedFromMigrations());
        Assert.False(db.Database.HasPendingModelChanges());

        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        Assert.Null(snapshot.FindEntityType(typeof(TestPluginNote).FullName!));
        Assert.DoesNotContain(snapshot.GetEntityTypes(), type => type.GetTableName() == "test_plugin_notes");
    }

    [Fact]
    public void PluginMigrationsContextHasOnlyThePluginsTablesAndNoPendingChanges()
    {
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        Assert.False(db.Database.HasPendingModelChanges());
        var model = db.GetService<IDesignTimeModel>().Model;
        Assert.False(model.FindEntityType(typeof(TestPluginNote))!.IsTableExcludedFromMigrations());
        Assert.True(model.FindEntityType(typeof(AccountConnection))!.IsTableExcludedFromMigrations());
        var options = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>());
        Assert.Equal(typeof(TestPluginDesignFactory).Assembly, db.GetService<IMigrationsAssembly>().Assembly);
        Assert.Equal("__ef_migrations_test_plugin", options.MigrationsHistoryTableName);
        Assert.Equal(TestPlugin.PluginName, options.MigrationsHistoryTableSchema);
        Assert.EndsWith("_InitialCreate", Assert.Single(db.Database.GetMigrations()), StringComparison.Ordinal);
    }

    [Fact]
    public void PluginSetsApplyTheOwnerFilterThroughTheExtensionProperty()
    {
        var owner = Guid.NewGuid();
        using var platform = CreateContext(owner, new TestPlugin());
        TayOsDbContextBase user = platform;

        var note = platform.Model.FindEntityType(typeof(TestPluginNote))!;
        Assert.Contains(note.GetDeclaredQueryFilters(), filter => filter.Key == TayOsDbContextBase.OwnerFilter);
        Assert.Contains(owner.ToString(), user.TestPluginNotes.ToQueryString());
        Assert.Contains(owner.ToString(), platform.TestPluginNotes.ToQueryString());
        Assert.DoesNotContain(owner.ToString(), platform.TestPluginNotes.IgnoreQueryFilters([TayOsDbContextBase.OwnerFilter]).ToQueryString());
    }

    [Fact]
    public async Task PluginWritesAreRejectedOutsideTheirOwner()
    {
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());
        db.TestPluginNotes.Add(new TestPluginNote { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), ConnectionAlias = "a", Text = "x" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Equal("Application data can only be changed within its owner scope.", error.Message);
    }

    [Fact]
    public void PlatformEntitiesCantReferencePluginEntities()
    {
        using var db = CreateContext(Guid.NewGuid(), new PlatformReferencingPlugin());

        var error = Assert.Throws<InvalidOperationException>(() => db.Model);
        Assert.Contains("Platform entity AccountConnection can't reference PluginTarget", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginsCantReferenceEachOther(bool referenceFirst)
    {
        IDbModelBuilderPlugin[] plugins = referenceFirst
            ? [new CrossPluginReference(), new TestPlugin()]
            : [new TestPlugin(), new CrossPluginReference()];
        using var db = CreateContext(Guid.NewGuid(), plugins);

        var error = Assert.Throws<InvalidOperationException>(() => db.Model);
        Assert.Contains("both configure TestPluginNote", error.Message);
        Assert.Contains("'cross'", error.Message);
        Assert.Contains("'test_plugin'", error.Message);
    }

    [Fact]
    public void OwnedEntitiesMatchTheirOwnerOnUpdatesAndDeletes()
    {
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());

        Assert.All(db.Model.GetEntityTypes().Where(type => typeof(IOwnedEntity).IsAssignableFrom(type.ClrType) && type.BaseType is null),
            type =>
            {
                var owner = type.FindProperty(nameof(IOwnedEntity.OwnerId))!;
                Assert.True(owner.IsConcurrencyToken || type.FindPrimaryKey()!.Properties.Contains(owner), type.DisplayName());
            });
    }

    [Fact]
    public void ContextsWithDifferentPluginsBuildTheirOwnModels()
    {
        using var withPlugin = CreateContext(Guid.NewGuid(), new TestPlugin());
        using var without = CreateContext(Guid.NewGuid());

        Assert.NotNull(withPlugin.Model.FindEntityType(typeof(TestPluginNote)));
        Assert.Null(without.Model.FindEntityType(typeof(TestPluginNote)));
    }

    private static TayOsDbContext CreateContext(Guid owner, params IDbModelBuilderPlugin[] plugins)
    {
        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=taylordb", npgsql => npgsql.UseVector())
            .UseModelPlugins(plugins)
            .Options;
        var db = new TayOsDbContext(options);
        db.SetOwner(owner);
        return db;
    }

    private sealed class PlatformReferencingPlugin : IDbModelBuilderPlugin
    {
        public string Name => "platform_reference";

        public void Configure(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<AccountConnection>().HasOne<PluginTarget>().WithMany().HasForeignKey("TargetId");
    }

    private sealed class PluginTarget
    {
        public Guid Id { get; set; }
    }

    private sealed class CrossPluginReference : IDbModelBuilderPlugin
    {
        public string Name => "cross";

        public void Configure(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<CrossNote>().HasOne<TestPluginNote>().WithMany().HasForeignKey(n => n.NoteId);
    }

    private sealed class CrossNote
    {
        public Guid Id { get; set; }

        public Guid NoteId { get; set; }
    }
}
