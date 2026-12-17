using Aspire.Hosting.Testing;

namespace TayOs.Tests.Infrastructure;

internal static class TestAppHost
{
    internal static Task<IDistributedApplicationTestingBuilder> CreateBuilderAsync(string[] args, CancellationToken ct) =>
        DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(args, ct);
}
