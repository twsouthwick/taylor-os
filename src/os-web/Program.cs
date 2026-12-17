using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

var builder = WebApplication.CreateBuilder(args);
// The hosting diagnostics include raw query strings, including OAuth callback codes and state.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

// Add services to the container.
// Services read the current time through TimeProvider so tests can control it.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
OidcSignIn.AddTaylorOsSignIn(builder);
ConnectedAccountOAuth.AddConnectedAccounts(builder);
builder.Services.AddSingleton(DashboardOrigins.FromEnvironment());
builder.Services.AddSignalR(options => options.AddFilter<OwnerCircuitFilter>());
builder.Services.AddOptions<JobRunnerOptions>()
    .BindConfiguration("JobRunner")
    .Validate(options => options.MaxConcurrency > 0 && options.MaxAttempts > 0
        && options.PollInterval >= TimeSpan.FromMilliseconds(10)
        && options.LeaseDuration >= options.PollInterval * 3 && options.RetryDelay > TimeSpan.Zero,
        "Jobs require positive concurrency, attempts and retry delay, a poll interval of at least 10 ms and a lease at least three times that interval.")
    .ValidateOnStart();
builder.Services.AddSingleton<JobSignals>();
builder.Services.TryAddSingleton<PostgresJobQueue>();
builder.Services.TryAddSingleton<IJobQueue>(services => services.GetRequiredService<PostgresJobQueue>());
builder.Services.TryAddSingleton<IInboxSyncScheduleStore>(services => services.GetRequiredService<PostgresJobQueue>());
builder.Services.AddSingleton<IAgentOrchestratorService, PostgresAgentOrchestrator>();
builder.Services.AddScoped<IJobHandler<DashboardJobPayload>, SyntheticDashboardJobHandler>();
builder.Services.AddScoped<SyncInboxJobHandler>();
// SyncInbox reads connected Inboxes read-only (Graph delta or Gmail history) into local storage.
builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncInboxJobHandler>(JobKind.SyncInbox, replaySafe: true));
foreach (var kind in new[] { JobKind.AnalyzeDashboard, JobKind.SyncCalendar,
    JobKind.BuildCleanupPreview, JobKind.ApplyCleanupPlan })
{
    // These handlers use only samples. Confirmed cleanup performs no provider writes.
    builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload>(kind, replaySafe: true));
}
// Classify and summarize run through AIAgent backed by the Copilot SDK (#79). They fail closed with a
// "connect GitHub" Reconnect state until per-user GitHub authorization exists (#56). They read the
// owner's synced Inbox copy and save classifications back to it, never to the provider.
builder.Services.TryAddSingleton<IMailContentSource>(services => services.GetRequiredService<InboxStore>());
builder.Services.TryAddSingleton<IMailClassificationStore>(services => services.GetRequiredService<InboxStore>());
builder.Services.AddTayOsCopilotJobs();
builder.Services.AddHostedService<JobWorker>();
builder.Services.TryAddSingleton<InboxStore>();
builder.Services.TryAddSingleton<IInboxStore>(services => services.GetRequiredService<InboxStore>());
builder.Services.TryAddSingleton<IMessageEmbeddingStore, MessageEmbeddingStore>();
builder.Services.AddHttpClient(SyncInboxJobHandler.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = SyncInboxJobHandler.MaxResponseBytes;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddOptions<InboxSyncOptions>()
    .BindConfiguration("InboxSync")
    .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "Inbox sync requires an interval of at least one minute.")
    .ValidateOnStart();
builder.Services.AddSingleton<InboxSyncScheduler>();
builder.Services.AddHostedService(services => services.GetRequiredService<InboxSyncScheduler>());
// Embeddings stay behind IEmbeddingGenerator and fail closed until a provider is configured.
builder.Services.AddTayOsAiProviders();
var embeddingDiagnostic = builder.Services.AddTayOsEmbeddings(builder.Configuration);

// App-wide backing database (selection, known accounts, prepared operations, and any future
// domain data). The "taylordb" Postgres database is provisioned by TayOs.AppHost and its
// connection string is injected via Aspire's WithReference(...) - never hardcoded here. A
// factory (rather than a scoped DbContext) is used because mailbox services are registered as
// singletons.
builder.Services.AddDbContextFactory<TayOsDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("taylordb"), npgsql => npgsql.UseVector()));
builder.Services.AddSingleton<OwnerScopedDbContextFactory>();
builder.Services.AddPostgresDataProtection(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddHostedService<DatabaseRetention>();
// Shared owner-scoped cache (#99). Redis comes from the AppHost's "cache" reference; it is optional.
var sharedCacheUsesRedis = builder.AddTayOsSharedCache();

builder.Services.AddPaneViews();
NewsRefreshScheduler.AddNewsRefresh(builder.Services);

var app = builder.Build();
if (embeddingDiagnostic is not null)
{
    app.Logger.LogWarning("{EmbeddingDiagnostic}", embeddingDiagnostic);
}
if (!sharedCacheUsesRedis)
{
    app.Logger.LogInformation("No \"cache\" connection is configured; the shared cache is in-process only.");
}

// Apply reviewed EF migrations before any service resolves application state.
using (var startupScope = app.Services.CreateScope())
{
    var dbContextFactory = startupScope.ServiceProvider.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
    await using var appDb = await dbContextFactory.CreateDbContextAsync();
    var logger = startupScope.ServiceProvider.GetRequiredService<ILoggerFactory>()
        .CreateLogger("TayOs.Database");
    await EnsureCreatedDatabaseUpgrader.MigrateAsync(appDb, logger,
        managedProtection: startupScope.ServiceProvider.GetRequiredService<IDataProtectionProvider>());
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
app.Use(app.Services.GetRequiredService<DashboardOrigins>().RejectUntrustedAsync);
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.Use(OwnerCircuitFilter.AuthorizeDisconnectAsync);
app.MapStaticAssets();
OidcSignIn.MapTaylorOsSignIn(app);
ConnectedAccountOAuth.MapConnectedAccounts(app);
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode(options =>
        options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization(OwnerIdentity.Policy);

app.Run();
