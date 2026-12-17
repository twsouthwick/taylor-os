using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var graphClientId = builder.AddParameter("graph-client-id", secret: true);
var graphTenantId= builder.AddParameter("graph-tenant-id", secret: true);
var postgres = builder.AddPostgres("postgres");
var taylorDb = postgres.AddDatabase("taylordb");

builder.AddDotnetProject("os-web", "../os-web/os-web.csproj")
    .WithEnvironment("GRAPH_CLIENT_ID", graphClientId)
    .WithEnvironment("GRAPH_TENANT_ID", graphTenantId)
    .WithReference(taylorDb)
    .WaitFor(taylorDb);

builder.Build().Run();
