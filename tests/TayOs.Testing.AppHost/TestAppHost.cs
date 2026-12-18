using Aspire.Hosting.Testing;

namespace TayOs.Tests.Infrastructure;

internal static class TestAppHost
{
    // Ignore Development user secrets from the IDE profile and don't use the developer's GitHub CLI token.
    internal static Task<IDistributedApplicationTestingBuilder> CreateBuilderAsync(string[] args, CancellationToken ct) =>
        DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(
            ["--Copilot:UseGitHubCliToken=false", .. args],
            (_, settings) => settings.EnvironmentName = "Testing", ct);
}
