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
        Assert.DoesNotContain(data.GetReferencedAssemblies(), reference =>
            reference.Name!.StartsWith("Npgsql", StringComparison.Ordinal) ||
            reference.Name!.StartsWith("Pgvector", StringComparison.Ordinal));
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
            new[] { "TayOs.Data.Tests", "TayOs.Data", "TayOs.Core", "TayOs.Jobs", "TayOs.Plugins", "TayOs.Testing.Plugin", "TayOs.Testing.Postgres", "TayOs.Testing.Fakes" }));
    }
}
