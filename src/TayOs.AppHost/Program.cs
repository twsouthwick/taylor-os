using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres").WithImage("pgvector/pgvector", "pg18");
var taylorDb = postgres.AddDatabase("taylordb");
// Dedicated to this AppHost. Re-fetchable content only; durable state stays in Postgres (#99).
var cache = builder.AddRedis("cache");
var web = AddWebProject("os-web");

if (builder.ExecutionContext.IsRunMode && builder.Configuration["TaylorOsTestOidc:FixtureDirectory"] is { } fixture)
{
    ConfigureAutheliaTestTopology(fixture);
}
else
{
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

void ConfigureAutheliaTestTopology(string fixture)
{
    const string clientId = "taylor-os-test";
    var secret = builder.AddParameter("test-oidc-client-secret", secret: true);
    var issuerTest = AddWebProject("os-web-wrong-issuer", excludeLaunchProfile: true);
    var authelia = builder.AddContainer("authelia", "authelia/authelia", "4.39.15")
        .WithHttpsEndpoint(targetPort: 9091)
        .WithBindMount(fixture, "/config", isReadOnly: true)
        .WithEnvironment("X_AUTHELIA_CONFIG_FILTERS", "template");

    // Authelia accepts an IP-based cookie domain and HTTPS issuer, so tests need no DNS or hosts-file changes.
    const string https = "https";
    var network = KnownNetworkIdentifiers.LocalhostNetwork;
    var issuer = ReferenceExpression.Create($"https://127.0.0.1:{authelia.GetEndpoint(https, network).Property(EndpointProperty.Port)}");
    ConfigureTestWeb(web, invalidIssuer: false);
    ConfigureTestWeb(issuerTest, invalidIssuer: true);
    // These are addresses for the browser to visit, not container-to-web network dependencies.
    authelia.WithEnvironment(async context =>
    {
        var authEndpoint = authelia.GetEndpoint(https, network);
        var webEndpoint = web.GetEndpoint(https, network);
        var wrongIssuerEndpoint = issuerTest.GetEndpoint(https, network);
        var address = await authEndpoint.GetValueAsync(context.CancellationToken);
        context.EnvironmentVariables["FIXTURE_ISSUER"] = new UriBuilder(address!) { Host = "127.0.0.1" }.Uri.GetLeftPart(UriPartial.Authority);
        context.EnvironmentVariables["FIXTURE_CALLBACK"] = $"{await webEndpoint.GetValueAsync(context.CancellationToken)}/signin-oidc";
        context.EnvironmentVariables["FIXTURE_WRONG_ISSUER_CALLBACK"] = $"{await wrongIssuerEndpoint.GetValueAsync(context.CancellationToken)}/signin-oidc";
    });

    void ConfigureTestWeb(IResourceBuilder<DotnetProjectResource> resource, bool invalidIssuer)
    {
        resource.WithHttpsEndpoint()
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
            .WithEnvironment("Kestrel__Certificates__Default__Path", Path.Combine(fixture, "server.pfx"))
            .WithEnvironment("SSL_CERT_FILE", Path.Combine(fixture, "root.pem"))
            .WithEnvironment("TAYOS_OIDC_AUTHORITY", issuer)
            .WithEnvironment("TAYOS_OIDC_CLIENT_ID", clientId)
            .WithEnvironment("TAYOS_OIDC_CLIENT_SECRET", secret)
            .WithReference(authelia.GetEndpoint("https"))
            .WaitForStart(authelia);
        if (invalidIssuer)
        {
            resource.WithEnvironment("TAYOS_OIDC_ISSUER", $"{issuer}/different-tenant");
        }
        else
        {
            resource.WithEnvironment("TAYOS_OIDC_ISSUER", issuer);
        }
    }
}
