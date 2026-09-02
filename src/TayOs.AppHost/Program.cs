using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// Register the current application as the first resource, and add future
// dependencies here with patterns such as AddRedis, AddPostgres, or AddContainer.
builder.AddProject("os-web", "../os-web/os-web.csproj");

builder.Build().Run();
