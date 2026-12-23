using Microsoft.EntityFrameworkCore;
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
            new[] { "TayOs.Data.Tests", "TayOs.Data", "TayOs.Core", "TayOs.Jobs", "TayOs.Plugins", "TayOs.Testing.Plugin", "TayOs.Testing.Postgres" }));
    }

    [Fact]
    public void MigrationSnapshotIncludesEveryModelChange()
    {
        using var context = new TayOsDbContextDesignFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges(),
            "The platform model has changes not covered by a migration. Add a migration as DEVELOPER.md describes.");
    }
}
