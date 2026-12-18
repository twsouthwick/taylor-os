using Aspire.Hosting.Testing;

namespace TayOs.Tests.Infrastructure;

internal static class TestAppHost
{
    // Tests never pick up the developer's GitHub CLI token for Copilot; Copilot work uses fakes.
    internal static Task<IDistributedApplicationTestingBuilder> CreateBuilderAsync(string[] args, CancellationToken ct) =>
        DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(
            ["--Copilot:UseGitHubCliToken=false", .. args], ct);
}
