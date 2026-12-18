using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

namespace TayOs.AppHost;

internal static class WebHostingExtensions
{
    public static void AddTaylorOsWeb(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<PostgresDatabaseResource> database,
        IResourceBuilder<RedisResource> cache)
    {
        var isRunMode = builder.ExecutionContext.IsRunMode;
        var isSignInTest = isRunMode && builder.Configuration.GetValue<bool>("TaylorOsTestOidc:Enabled");
        var web = AddWebProject("os-web", excludeLaunchProfile: isRunMode && !isSignInTest);
        if (isRunMode)
        {
            var wrongIssuerWeb = isSignInTest ? AddWebProject("os-web-wrong-issuer", excludeLaunchProfile: true) : null;
            builder.AddAutheliaSignIn(web, wrongIssuerWeb);
        }

        if (isSignInTest)
        {
            return;
        }

        web.WithReference(builder.AddMicrosoftClient("graph"))
            .WithReference(builder.AddGoogleClient("google"))
            .WithConnectedAccountOrigin(isRunMode ? web.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork) : null);

        if (isRunMode)
        {
            builder.AddNewsBrowser(web);
        }

        foreach (var name in new[] { "EMBEDDINGS_ENDPOINT", "EMBEDDINGS_MODEL", "EMBEDDINGS_DIMENSIONS", "EMBEDDINGS_SIMILARITY_THRESHOLD" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                web.WithEnvironment(name, value);
            }
        }

        if (Environment.GetEnvironmentVariable("EMBEDDINGS_KEY") is { } key)
        {
            web.WithEnvironment("EMBEDDINGS_KEY", builder.AddParameter("embeddings-key", () => key, secret: true));
        }

        // The one GitHub token Copilot jobs run under. Without it, Copilot jobs report that Copilot isn't configured.
        var copilotToken = Environment.GetEnvironmentVariable(CopilotTokenSource.EnvironmentVariable);
        switch (CopilotTokenSource.Select(builder.Configuration, copilotToken, isRunMode))
        {
            case CopilotTokenSourceKind.Parameter:
                web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                    builder.AddParameter(CopilotTokenSource.ParameterName, secret: true));
                break;
            case CopilotTokenSourceKind.Environment:
                web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                    builder.AddParameter(CopilotTokenSource.ParameterName, () => copilotToken!, secret: true));
                break;
            case CopilotTokenSourceKind.GitHubCli:
                // Local development only: read the signed-in gh account's token once, when os-web starts. Optional, so
                // a missing gh token leaves Copilot unconfigured instead of blocking os-web.
                var ghToken = new Lazy<string?>(() =>
                    CopilotTokenSource.ReadGitHubCliToken(CopilotTokenSource.RunGhAuthToken, Console.Error));
                web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                    builder.AddParameter(CopilotTokenSource.ParameterName, () => ghToken.Value!, secret: true).AsOptional());
                break;
        }

        IResourceBuilder<DotnetProjectResource> AddWebProject(string name, bool excludeLaunchProfile) =>
            builder.AddDotnetProject(name, "../os-web/os-web.csproj", options => options.ExcludeLaunchProfile = excludeLaunchProfile)
                .WithReference(database)
                .WaitFor(database)
                .WithReference(cache);
    }
}
