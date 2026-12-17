using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using TayOs.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres").WithImage("pgvector/pgvector", "pg18");
var taylorDb = postgres.AddDatabase("taylordb");
// Dedicated to this AppHost. Re-fetchable content only; durable state stays in Postgres (#99).
var cache = builder.AddRedis("cache");
var isRunMode = builder.ExecutionContext.IsRunMode;
var fixtureDirectory = builder.Configuration["TaylorOsTestOidc:FixtureDirectory"];
var web = AddWebProject("os-web", excludeLaunchProfile: isRunMode && fixtureDirectory is null);

if (isRunMode && fixtureDirectory is not null)
{
    var wrongIssuerWeb = AddWebProject("os-web-wrong-issuer", excludeLaunchProfile: true);
    builder.AddAutheliaTestSignIn(fixtureDirectory, web, wrongIssuerWeb);
}
else
{
    if (isRunMode)
    {
        builder.AddAutheliaDevelopmentSignIn(web);
    }

    foreach (var name in new[] { "TAYOS_CONNECTED_ACCOUNTS_ORIGIN", "GRAPH_CLIENT_ID", "GRAPH_TENANT_ID",
        "GRAPH_AUTHORITY", "GOOGLE_CLIENT_ID" })
    {
        if (Environment.GetEnvironmentVariable(name) is { } value)
        {
            web.WithEnvironment(name, value);
        }
    }

    ForwardSecret("GRAPH_CLIENT_SECRET", "graph-client-secret");
    ForwardSecret("GOOGLE_CLIENT_SECRET", "google-client-secret");
    foreach (var name in new[] { "EMBEDDINGS_ENDPOINT", "EMBEDDINGS_MODEL", "EMBEDDINGS_DIMENSIONS" })
    {
        if (Environment.GetEnvironmentVariable(name) is { } value)
        {
            web.WithEnvironment(name, value);
        }
    }
    ForwardSecret("EMBEDDINGS_KEY", "embeddings-key");

    void ForwardSecret(string variable, string name)
    {
        if (Environment.GetEnvironmentVariable(variable) is { } value)
        {
            web.WithEnvironment(variable, builder.AddParameter(name, () => value, secret: true));
        }
    }
}

builder.Build().Run();

IResourceBuilder<DotnetProjectResource> AddWebProject(string name, bool excludeLaunchProfile = false) =>
    builder.AddDotnetProject(name, "../os-web/os-web.csproj", options => options.ExcludeLaunchProfile = excludeLaunchProfile)
        .WithReference(taylorDb)
        .WaitFor(taylorDb)
        .WithReference(cache);
