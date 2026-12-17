using Aspire.Hosting;
using TayOs.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres").WithImage("pgvector/pgvector", "pg18");
var taylorDb = postgres.AddDatabase("taylordb");
// Dedicated to this AppHost. Re-fetchable content only; durable state stays in Postgres (#99).
var cache = builder.AddRedis("cache");
builder.AddTaylorOsWeb(taylorDb, cache);

builder.Build().Run();
