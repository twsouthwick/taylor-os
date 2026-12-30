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
    public void PlatformModelExcludesThePluginsTablesFromMigrations()
    {
        // Arrange
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());

        // Act
        var note = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TestPluginNote))!;

        // Assert
        Assert.Equal(TestPlugin.PluginName, note.PluginName());
        Assert.Equal(TestPlugin.PluginName, note.GetSchema());
        Assert.True(note.IsTableExcludedFromMigrations());
    }

    [Fact]
    public void PluginMigrationsContextHasNoPendingChanges()
    {
        // Arrange
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        // Act
        var hasChanges = db.Database.HasPendingModelChanges();

        // Assert
        Assert.False(hasChanges);
    }

    [Fact]
    public void PluginMigrationsIncludePluginTablesAndExcludePlatformTables()
    {
        // Arrange
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        // Act
        var model = db.GetService<IDesignTimeModel>().Model;

        // Assert
        Assert.False(model.FindEntityType(typeof(TestPluginNote))!.IsTableExcludedFromMigrations());
        Assert.True(model.FindEntityType(typeof(AccountConnection))!.IsTableExcludedFromMigrations());
    }

    [Fact]
    public void PluginMigrationsUseADedicatedHistoryTable()
    {
        // Arrange
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        // Act
        var options = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>());

        // Assert
        Assert.Equal("__ef_migrations_test_plugin", options.MigrationsHistoryTableName);
        Assert.Equal(TestPlugin.PluginName, options.MigrationsHistoryTableSchema);
    }

    [Fact]
    public void PluginMigrationsComeFromThePluginAssembly()
    {
        // Arrange
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        // Act
        var migrations = db.GetService<IMigrationsAssembly>();

        // Assert
        Assert.Equal(typeof(TestPluginDesignFactory).Assembly, migrations.Assembly);
    }

    [Fact]
    public void PluginMigrationsContainOnlyTheInitialMigration()
    {
        // Arrange
        using var db = new TestPluginDesignFactory().CreateDbContext([]);

        // Act
        var migrations = db.Database.GetMigrations();

        // Assert
        Assert.EndsWith("_InitialCreate", Assert.Single(migrations), StringComparison.Ordinal);
    }

    [Fact]
    public void PluginModelDeclaresTheNamedOwnerFilter()
    {
        // Arrange
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());

        // Act
        var note = db.Model.FindEntityType(typeof(TestPluginNote))!;

        // Assert
        Assert.Contains(note.GetDeclaredQueryFilters(), filter => filter.Key == TayOsDbContextBase.OwnerFilter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PluginSetsApplyTheOwnerFilterThroughTheExtensionProperty(bool useBaseContext)
    {
        // Arrange
        var owner = Guid.NewGuid();
        using var platform = CreateContext(owner, new TestPlugin());
        TayOsDbContextBase user = platform;
        var notes = useBaseContext ? user.TestPluginNotes : platform.TestPluginNotes;

        // Act
        var sql = notes.ToQueryString();

        // Assert
        Assert.Contains(owner.ToString(), sql);
    }

    [Fact]
    public void PluginQueriesCanIgnoreTheNamedOwnerFilter()
    {
        // Arrange
        var owner = Guid.NewGuid();
        using var platform = CreateContext(owner, new TestPlugin());
        var notes = platform.TestPluginNotes.IgnoreQueryFilters([TayOsDbContextBase.OwnerFilter]);

        // Act
        var sql = notes.ToQueryString();

        // Assert
        Assert.DoesNotContain(owner.ToString(), sql);
    }

    [Fact]
    public async Task PluginWritesAreRejectedOutsideTheirOwner()
    {
        // Arrange
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());
        db.TestPluginNotes.Add(new TestPluginNote { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), ConnectionAlias = "a", Text = "x" });

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        // Assert
        Assert.Equal("Application data can only be changed within its owner scope.", error.Message);
    }

    [Fact]
    public void PlatformEntitiesCantReferencePluginEntities()
    {
        // Arrange
        using var db = CreateContext(Guid.NewGuid(), new PlatformReferencingPlugin());

        // Act
        var error = Assert.Throws<InvalidOperationException>(() => db.Model);

        // Assert
        Assert.Contains("Platform entity AccountConnection can't reference PluginTarget", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginsCantReferenceEachOther(bool referenceFirst)
    {
        // Arrange
        IDbModelBuilderPlugin[] plugins = referenceFirst
            ? [new CrossPluginReference(), new TestPlugin()]
            : [new TestPlugin(), new CrossPluginReference()];
        using var db = CreateContext(Guid.NewGuid(), plugins);

        // Act
        var error = Assert.Throws<InvalidOperationException>(() => db.Model);

        // Assert
        Assert.Contains("both configure TestPluginNote", error.Message);
        Assert.Contains("'cross'", error.Message);
        Assert.Contains("'test_plugin'", error.Message);
    }

    [Fact]
    public void OwnedEntitiesMatchTheirOwnerOnUpdatesAndDeletes()
    {
        // Arrange
        using var db = CreateContext(Guid.NewGuid(), new TestPlugin());

        // Act
        var model = db.Model;

        // Assert
        Assert.All(model.GetEntityTypes().Where(type => typeof(IOwnedEntity).IsAssignableFrom(type.ClrType) && type.BaseType is null),
            type =>
            {
                var owner = type.FindProperty(nameof(IOwnedEntity.OwnerId))!;
                Assert.True(owner.IsConcurrencyToken || type.FindPrimaryKey()!.Properties.Contains(owner), type.DisplayName());
            });
    }

    [Fact]
    public void ContextsWithDifferentPluginsBuildTheirOwnModels()
    {
        // Arrange
        using var withPlugin = CreateContext(Guid.NewGuid(), new TestPlugin());
        using var without = CreateContext(Guid.NewGuid());
        var pluginModel = withPlugin.Model;

        // Act
        var model = without.Model;

        // Assert
        Assert.NotNull(pluginModel.FindEntityType(typeof(TestPluginNote)));
        Assert.Null(model.FindEntityType(typeof(TestPluginNote)));
    }

    private static TayOsDbContext CreateContext(Guid owner, params IDbModelBuilderPlugin[] plugins)
    {
        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=taylordb")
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
