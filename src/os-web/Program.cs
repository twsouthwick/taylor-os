using Microsoft.EntityFrameworkCore;
using TayOs.Components;
using TayOs.Data;
using TayOs.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddSingleton<ICopilotTaskRunner, DemoCopilotTaskRunner>();
builder.Services.AddSingleton<IAgentOrchestratorService, InMemoryAgentOrchestratorService>();

// App-wide backing database (selection, known accounts, prepared operations, and any future
// domain data). The "taylordb" Postgres database is provisioned by TayOs.AppHost and its
// connection string is injected via Aspire's WithReference(...) - never hardcoded here. A
// factory (rather than a scoped DbContext) is used because mailbox services are registered as
// singletons.
builder.Services.AddDbContextFactory<TayOsDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("taylordb")));

builder.Services.AddSingleton<MailboxSelectionStore>();
builder.Services.AddSingleton<MailboxAuthService>();
builder.Services.AddSingleton<MailboxOperationService>();
builder.Services.AddSingleton<MailboxToolsFactory>();

var app = builder.Build();

// Ensure the app database schema exists before any service resolves it.
using (var startupScope = app.Services.CreateScope())
{
    var dbContextFactory = startupScope.ServiceProvider.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
    using var appDb = dbContextFactory.CreateDbContext();
    appDb.Database.EnsureCreated();
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
