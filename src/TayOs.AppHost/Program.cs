using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres");
var taylorDb = postgres.AddDatabase("taylordb");

builder.AddProject("os-web", "../os-web/os-web.csproj")
    .WithReference(taylorDb);

builder.Build().Run();
