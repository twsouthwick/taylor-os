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

        var productReferences = data.GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .Where(name => name.StartsWith("TayOs", StringComparison.Ordinal)
                || name.StartsWith("Aspire", StringComparison.Ordinal)
                || name.Equals("os-web", StringComparison.OrdinalIgnoreCase));
        Assert.All(productReferences, name => Assert.Contains(name, new[] { "TayOs.Data", "TayOs.Core", "TayOs.Plugins" }));

        var testReferences = typeof(DataBoundaryTests).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .Where(name => name.StartsWith("TayOs", StringComparison.Ordinal)
                || name.StartsWith("Aspire", StringComparison.Ordinal)
                || name.Equals("os-web", StringComparison.OrdinalIgnoreCase));
        Assert.All(testReferences, name => Assert.Contains(name,
            new[] { "TayOs.Data.Tests", "TayOs.Data", "TayOs.Core", "TayOs.Jobs", "TayOs.Plugins", "TayOs.Testing.Plugin" }));
    }

    [Fact]
    public void MigrationSnapshotIncludesEveryModelChange()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges(),
            "The platform model has changes not covered by a migration. Add a migration as DEVELOPER.md describes.");
    }

    [Fact]
    public void TheFrozenInitialCreateStillAddsTheEmbeddingIndexTheModelCantExpress()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        var assembly = context.GetService<IMigrationsAssembly>();
        var baseline = Assert.Contains("20261220020320_InitialCreate", assembly.Migrations);
        var migration = assembly.CreateMigration(baseline, "Npgsql.EntityFrameworkCore.PostgreSQL");
        Assert.Contains(migration.UpOperations.OfType<SqlOperation>(),
            operation => operation.Sql.Contains("\"IX_message_embeddings_vector_1536_hnsw\"", StringComparison.Ordinal));
    }
}
