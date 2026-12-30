using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CoreBoundaryTests
{
    private static readonly string[] ForbiddenReferencePrefixes =
    [
        "Microsoft.EntityFrameworkCore",
        "Microsoft.AspNetCore",
        "Npgsql",
        "Pgvector",
        "Microsoft.Graph",
        "Microsoft.Identity",
        "Google.",
        "GitHub.Copilot",
        "Microsoft.Agents",
        "Aspire",
        "StackExchange.Redis",
        "TayOs,",
    ];

    [Fact]
    public void CoreReferencesNoPersistenceWebProviderOrHostAssemblies()
    {
        // Arrange
        var core = typeof(IAgentOrchestratorService).Assembly;

        // Act
        var forbidden = core.GetReferencedAssemblies()
            .Select(reference => reference.FullName)
            .Where(name => ForbiddenReferencePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();

        // Assert
        Assert.Equal("TayOs.Core", core.GetName().Name);
        Assert.Empty(forbidden);
    }

    [Fact]
    public void SharedContractsKeepTheirNamespaces()
    {
        // Arrange
        Type[] models = [typeof(JobKind), typeof(WorkItemStatus), typeof(TabSummary), typeof(RecommendationItem),
            typeof(TabWorkRequest), typeof(WorkItemProgress)];

        // Act
        var namespaces = models.Select(type => type.Namespace ?? "").Distinct().ToArray();

        // Assert
        Assert.Equal(["TayOs.Models"], namespaces);
        Assert.Equal("TayOs.Services", typeof(IAgentOrchestratorService).Namespace);
    }
}
