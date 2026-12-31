using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using TayOs.Tests.Infrastructure;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PostgresFixtureTests
{
    [Fact]
    public async Task PostgresFixtureKeepsTheAppHostDatabaseButNoOtherRunnableResources()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        await using var app = await PostgresFixture.BuildAppAsync(timeout.Token);

        // Assert
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var resource = Assert.Single(model.Resources, resource => resource is not ParameterResource);
        Assert.IsType<PostgresServerResource>(resource);
        Assert.Equal("postgres", resource.Name);
    }
}
