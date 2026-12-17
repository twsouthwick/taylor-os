using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TayOs.Tests.Infrastructure;

[Collection(AppHostCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PostgresFixtureTests
{
    [Fact]
    public async Task PostgresFixtureKeepsTheAppHostDatabaseButNoOtherRunnableResources()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await PostgresFixture.BuildAppAsync(timeout.Token);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var resource = Assert.Single(model.Resources, resource => resource is not ParameterResource);
        Assert.IsType<PostgresServerResource>(resource);
        Assert.Equal("postgres", resource.Name);
    }
}
