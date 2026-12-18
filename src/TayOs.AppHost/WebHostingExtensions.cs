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
            .WithConnectedAccountOrigin();

        if (isRunMode)
        {
            builder.AddNewsBrowser(web);
        }

        foreach (var name in new[] { "EMBEDDINGS_ENDPOINT", "EMBEDDINGS_MODEL", "EMBEDDINGS_DIMENSIONS" })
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

        IResourceBuilder<DotnetProjectResource> AddWebProject(string name, bool excludeLaunchProfile) =>
            builder.AddDotnetProject(name, "../os-web/os-web.csproj", options => options.ExcludeLaunchProfile = excludeLaunchProfile)
                .WithReference(database)
                .WaitFor(database)
                .WithReference(cache);
    }
}
