using Aspire.Hosting;
using TayOs.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

var db = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "pg18")
    .AddDatabase("taylordb");

var cache = builder.AddRedis("cache");

builder.AddTaylorOsWeb(db, cache);

builder.Build().Run();
