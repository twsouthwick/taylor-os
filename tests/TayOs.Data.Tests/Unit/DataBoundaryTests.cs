using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using TayOs.Data;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class DataBoundaryTests
{
    [Fact]
    public void DataAndItsUnitTestsDoNotReferenceTheWebHostPanesOrAspire()
    {
        var data = typeof(TayOsDbContext).Assembly;
        Assert.Equal("TayOs.Data", data.GetName().Name);
        Assert.All(data.GetTypes(), type => Assert.False(
            type.Namespace?.StartsWith("TayOs.Components", StringComparison.Ordinal) == true, type.FullName));

        var productAndHostReferences = data.GetReferencedAssemblies()
            .Concat(typeof(DataBoundaryTests).Assembly.GetReferencedAssemblies())
            .Select(reference => reference.Name!)
            .Where(name => name.StartsWith("TayOs", StringComparison.Ordinal)
                || name.StartsWith("Aspire", StringComparison.Ordinal)
                || name.Equals("os-web", StringComparison.OrdinalIgnoreCase));
        Assert.All(productAndHostReferences, name => Assert.Contains(name, new[] { "TayOs.Data", "TayOs.Core", "TayOs.Plugins", "TayOs.Testing.Plugin" }));
    }

    [Fact]
    public void DataAssemblyHasOnlyThePlatformInitialCreate()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        var migration = Assert.Single(context.Database.GetMigrations());
        Assert.EndsWith("_InitialCreate", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void MigrationSnapshotIncludesEveryModelChange()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges(),
            "The model has changes that InitialCreate doesn't include. Regenerate it as DEVELOPER.md describes.");
    }

    [Fact]
    public void InitialCreateAddsTheEmbeddingIndexTheModelCantExpress()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations.Single().Value, "Npgsql.EntityFrameworkCore.PostgreSQL");
        Assert.Contains(migration.UpOperations.OfType<SqlOperation>(),
            operation => operation.Sql == MessageEmbeddingIndexes.CreateHnsw1536);
    }
}
