using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using TayOs.Components;
using TayOs.Data;
using TayOs.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
OidcSignIn.AddTaylorOsSignIn(builder);
builder.Services.AddMemoryCache();
builder.Services.AddSignalR(options => options.AddFilter<OwnerCircuitFilter>());
builder.Services.AddSingleton<ICopilotTaskRunner, DemoCopilotTaskRunner>();
builder.Services.AddSingleton<IAgentOrchestratorService, InMemoryAgentOrchestratorService>();

// App-wide backing database (selection, known accounts, prepared operations, and any future
// domain data). The "taylordb" Postgres database is provisioned by TayOs.AppHost and its
// connection string is injected via Aspire's WithReference(...) - never hardcoded here. A
// factory (rather than a scoped DbContext) is used because mailbox services are registered as
// singletons.
builder.Services.AddDbContextFactory<TayOsDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("taylordb")));
builder.Services.AddSingleton<OwnerScopedDbContextFactory>();
builder.Services.AddPostgresDataProtection(builder.Configuration, builder.Environment.IsDevelopment());

builder.Services.AddSingleton<MailboxSelectionStore>();
builder.Services.AddSingleton<MailboxAuthService>();
builder.Services.AddSingleton<MailboxOperationService>();
builder.Services.AddSingleton<MailboxToolsFactory>();

var app = builder.Build();

// Apply reviewed EF migrations before any service resolves application state.
using (var startupScope = app.Services.CreateScope())
{
    var dbContextFactory = startupScope.ServiceProvider.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
    await using var appDb = await dbContextFactory.CreateDbContextAsync();
    var logger = startupScope.ServiceProvider.GetRequiredService<ILoggerFactory>()
        .CreateLogger("TayOs.Database");
    await EnsureCreatedDatabaseUpgrader.MigrateAsync(appDb, logger);
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseWhen(context => HttpMethods.IsGet(context.Request.Method)
    && !context.Request.Path.StartsWithSegments("/_blazor")
    && !context.Request.Path.StartsWithSegments("/auth"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.Use(OwnerCircuitFilter.AuthorizeDisconnectAsync);
app.MapStaticAssets();
OidcSignIn.MapTaylorOsSignIn(app);
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode(options =>
        options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization(OwnerIdentity.Policy);

app.Run();
