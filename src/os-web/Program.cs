using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Google;
using TayOs.Providers.Microsoft;
using TayOs.Models;
using TayOs.Rss;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs;

internal static class DashboardHost
{
    private static Task Main(string[] args) =>
        Build(WebApplication.CreateBuilder(args), RegisterProviders).RunAsync();

    internal static void RegisterProviders(ITayOsBuilder tayOs) => tayOs.AddMicrosoft().AddGoogle().AddRss();

    internal static WebApplication Build(WebApplicationBuilder builder, Action<ITayOsBuilder> registerProviders,
        Func<string, string?>? readAccountSetting = null)
    {
        builder.AddServiceDefaults();

        // Add services to the container.
        // Services read the current time through TimeProvider so tests can control it.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.AddCascadingValue(sp => sp.GetRequiredService<ICurrentUser>());
        builder.Services.AddScoped<CircuitHandler, CircuitCurrentUser>();
        OidcSignIn.AddTaylorOsSignIn(builder);
        registerProviders(builder.TayOs);
        builder.AddConnectedAccounts(readAccountSetting);
        TayOsUserFeatures.Register(builder.TayOs);
        builder.Services.AddSingleton<IHtmlToText>(MailHtmlToText.Instance);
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
        builder.Services.AddOwnerChanges();
        builder.Services.TryAddScoped<PostgresJobQueue>();
        builder.Services.TryAddScoped<IJobQueue>(services => services.GetRequiredService<PostgresJobQueue>());
        builder.Services.TryAddScoped<INewsRefreshStore, NewsRefreshStore>();
        builder.Services.TryAddSingleton<IArticleReader, ArticleReader>();
        builder.Services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
        // Binds an owner's connected account and its features for one job or request (#290).
        ConnectedAccountResolver.Register(builder.Services);
        builder.Services.AddScoped<IAgentOrchestratorService, PostgresAgentOrchestrator>();
        builder.Services.AddScoped<IJobHandler<DashboardJobPayload>, SyntheticDashboardJobHandler>();
        builder.Services.AddScoped<SyncInboxJobHandler>();
        // SyncInbox reads connected Inboxes read-only (Graph delta or Gmail history) into local storage.
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncInboxJobHandler>(JobKind.SyncInbox, replaySafe: true));
        builder.Services.AddScoped<InboxTriageStore>();
        builder.Services.AddScoped<InboxTriageInference>();
        builder.Services.AddScoped<InboxTriageJob>();
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, InboxTriageJob>(JobKind.TriageInbox, replaySafe: true));
        // AnalyzeDashboard uses only samples.
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true));
        // Cleanup (#61): a preview reads only the synced Inbox copy, so it can be retried. Apply moves only the messages the
        // owner confirmed, after revalidating each one, and never replays: a lost attempt reports its outcome as unknown.
        builder.Services.TryAddScoped<CleanupPlanStore>();
        builder.Services.AddScoped<BuildCleanupPreviewJobHandler>();
        builder.Services.AddScoped<ApplyCleanupPlanJobHandler>();
        builder.Services.AddScoped<PrepareBriefingCleanupJobHandler>();
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, PrepareBriefingCleanupJobHandler>(
            JobKind.PrepareBriefingCleanup, replaySafe: true));
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, BuildCleanupPreviewJobHandler>(
            JobKind.BuildCleanupPreview, replaySafe: true));
        builder.Services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, ApplyCleanupPlanJobHandler>(
            JobKind.ApplyCleanupPlan, replaySafe: false));
        SyncCalendarJobHandler.Register(builder.Services);
        CalendarChangeJobHandler.Register(builder.Services);
        // Classify and summarize run through AIAgent backed by the Copilot SDK (#79) under the server's one
        // COPILOT_GITHUB_TOKEN (#56); without it they fail with an operator-actionable "isn't configured" message.
        // They read the owner's synced Inbox copy and save classifications back to it, never to the provider.
        builder.Services.TryAddScoped<IMailContentSource>(services => services.GetRequiredService<InboxStore>());
        builder.Services.TryAddScoped<IMailClassificationStore>(services => services.GetRequiredService<InboxStore>());
        builder.Services.AddTayOsCopilotJobs();
        // Agentic cleanup (#72): each chat turn is one Copilot session with read-only, owner- and connection-scoped tools. Its
        // only output is a cleanup preview the owner reviews and confirms through the #61 Apply flow.
        builder.Services.AddTayOsAgenticCleanup();
        builder.Services.AddScoped<JobLogStore>();
        builder.Services.AddHostedService<JobWorker>();
        builder.Services.TryAddScoped<InboxStore>();
        builder.Services.TryAddScoped<IInboxStore>(services => services.GetRequiredService<InboxStore>());
        // Source-neutral read of synced Inbox threads (#164). Read-only; no new sync or provider access.
        builder.Services.TryAddScoped<IInboxThreadIndex>(services => services.GetRequiredService<InboxStore>());
        builder.Services.TryAddScoped<IMessageThreadSource, InboxMessageThreadSource>();
        // The Messages digest (#166) is saved owner-scoped, with generated text protected at rest.
        builder.Services.TryAddScoped<IMessageDigestStore, MessageDigestStore>();
        builder.Services.TryAddScoped<IMessageEmbeddingStore, MessageEmbeddingStore>();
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
        // Copilot sessions run by jobs are journaled owner-scoped in PostgreSQL (#263); call after the agent factory is registered.
        builder.Services.AddTayOsCopilotSessions();
        var embeddingDiagnostic = builder.Services.AddTayOsEmbeddings(builder.Configuration);

        // Also registers DatabaseMigrator ahead of every hosted service, so the schema is current before any of them start.
        builder.Services.AddTaylorOsPostgres(builder.Configuration, builder.Environment.IsDevelopment());
        builder.Services.AddHealthChecks().AddCheck<TaylorOsDatabaseHealthCheck>("postgres", timeout: TimeSpan.FromSeconds(3));
        builder.Services.AddSingleton<DatabaseRetentionStore>();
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
        app.Use(HttpCurrentUser.BindAsync);
        app.UseAuthorization();
        app.UseAntiforgery();
        app.Use(OwnerCircuitFilter.AuthorizeDisconnectAsync);
        app.MapDefaultEndpoints();
        app.MapStaticAssets();
        OidcSignIn.MapTaylorOsSignIn(app);
        app.MapConnectedAccounts();
        app.MapCopilotSessionExport();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options =>
                options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization(OwnerIdentity.Policy);

        return app;
    }
}
