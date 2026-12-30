using TayOs.Data;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class DataBoundaryTests
{
    [Fact]
    public void DataDoesNotReferenceTheWebHostPanesAspireOrPostgresPackages()
    {
        // Arrange
        var data = typeof(TayOsDbContext).Assembly;

        // Act
        var references = data.GetReferencedAssemblies();

        // Assert
        Assert.Equal("TayOs.Data", data.GetName().Name);
        Assert.DoesNotContain(references, reference =>
            reference.Name!.StartsWith("Npgsql", StringComparison.Ordinal) ||
            reference.Name!.StartsWith("Pgvector", StringComparison.Ordinal));

        Assert.All(PlatformReferenceNames(references), name => Assert.Contains(name, new[] { "TayOs.Data", "TayOs.Core", "TayOs.Plugins" }));
    }

    [Fact]
    public void DataDeclaresNoComponentTypes()
    {
        // Arrange
        var data = typeof(TayOsDbContext).Assembly;

        // Act
        var types = data.GetTypes();

        // Assert
        Assert.All(types, type => Assert.False(
            type.Namespace?.StartsWith("TayOs.Components", StringComparison.Ordinal) == true, type.FullName));
    }

    [Fact]
    public void DataUnitTestsDoNotReferenceTheWebHostPanesOrAspire()
    {
        // Arrange
        var tests = typeof(DataBoundaryTests).Assembly;

        // Act
        var references = tests.GetReferencedAssemblies();

        // Assert
        Assert.All(PlatformReferenceNames(references), name => Assert.Contains(name,
            new[] { "TayOs.Data.Tests", "TayOs.Data", "TayOs.Core", "TayOs.Jobs", "TayOs.Plugins", "TayOs.Testing.Plugin", "TayOs.Testing.Postgres", "TayOs.Testing.Fakes" }));
    }

    private static IEnumerable<string> PlatformReferenceNames(System.Reflection.AssemblyName[] references) =>
        references.Select(reference => reference.Name!)
            .Where(name => name.StartsWith("TayOs", StringComparison.Ordinal)
                || name.StartsWith("Aspire", StringComparison.Ordinal)
                || name.Equals("os-web", StringComparison.OrdinalIgnoreCase));
}
