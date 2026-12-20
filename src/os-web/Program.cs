using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.Providers.Microsoft;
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
        builder.AddDashboard();
        builder.TayOs.AddPlatform();
        registerProviders(builder.TayOs);
        // Enables the OAuth schemes of the account providers registered above.
        builder.AddConnectedAccounts(readAccountSetting);
        builder.TayOs.AddNews();
        var embeddingDiagnostic = AddMailAndCalendar(builder.Services, builder.Configuration);

        var app = builder.Build();
        if (embeddingDiagnostic is not null)
        {
            app.Logger.LogWarning("{EmbeddingDiagnostic}", embeddingDiagnostic);
        }

        app.UseDashboard();
        app.MapDashboard();
        return app;
    }

    // Moves into TayOs.Mail (#334, #335) and TayOs.Calendar (#333), which register these through AddMail() and AddCalendar().
    private static string? AddMailAndCalendar(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<SyncInboxJobHandler>();
        // SyncInbox reads connected Inboxes read-only (Graph delta or Gmail history) into local storage.
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncInboxJobHandler>(JobKind.SyncInbox, replaySafe: true));
        services.AddScoped<InboxTriageStore>();
        services.AddScoped<InboxTriageInference>();
        services.AddScoped<InboxTriageJob>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, InboxTriageJob>(JobKind.TriageInbox, replaySafe: true));
        // Cleanup (#61): a preview reads only the synced Inbox copy, so it can be retried. Apply moves only the messages the
        // owner confirmed, after revalidating each one, and never replays: a lost attempt reports its outcome as unknown.
        services.TryAddScoped<CleanupPlanStore>();
        services.AddScoped<BuildCleanupPreviewJobHandler>();
        services.AddScoped<ApplyCleanupPlanJobHandler>();
        services.AddScoped<PrepareBriefingCleanupJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, PrepareBriefingCleanupJobHandler>(
            JobKind.PrepareBriefingCleanup, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, BuildCleanupPreviewJobHandler>(
            JobKind.BuildCleanupPreview, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, ApplyCleanupPlanJobHandler>(
            JobKind.ApplyCleanupPlan, replaySafe: false));
        SyncCalendarJobHandler.Register(services);
        CalendarChangeJobHandler.Register(services);
        // Classify and summarize run through AIAgent backed by the Copilot SDK (#79) under the server's one
        // COPILOT_GITHUB_TOKEN (#56); without it they fail with an operator-actionable "isn't configured" message.
        // They read the owner's synced Inbox copy and save classifications back to it, never to the provider.
        services.TryAddScoped<IMailContentSource>(provider => provider.GetRequiredService<InboxStore>());
        services.TryAddScoped<IMailClassificationStore>(provider => provider.GetRequiredService<InboxStore>());
        services.AddTayOsCopilotJobs();
        // Agentic cleanup (#72): each chat turn is one Copilot session with read-only, owner- and connection-scoped tools. Its
        // only output is a cleanup preview the owner reviews and confirms through the #61 Apply flow.
        services.AddTayOsAgenticCleanup();
        services.TryAddScoped<InboxStore>();
        services.TryAddScoped<IInboxStore>(provider => provider.GetRequiredService<InboxStore>());
        // Source-neutral read of synced Inbox threads (#164). Read-only; no new sync or provider access.
        services.TryAddScoped<IInboxThreadIndex>(provider => provider.GetRequiredService<InboxStore>());
        services.TryAddScoped<IMessageThreadSource, InboxMessageThreadSource>();
        // The Messages digest (#166) is saved owner-scoped, with generated text protected at rest.
        services.TryAddScoped<IMessageDigestStore, MessageDigestStore>();
        services.TryAddScoped<IMessageEmbeddingStore, MessageEmbeddingStore>();
        services.AddHttpClient(SyncInboxJobHandler.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.MaxResponseContentBufferSize = SyncInboxJobHandler.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddOptions<InboxSyncOptions>()
            .BindConfiguration("InboxSync")
            .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "Inbox sync requires an interval of at least one minute.")
            .ValidateOnStart();
        services.AddSingleton<InboxSyncScheduler>();
        services.AddHostedService(provider => provider.GetRequiredService<InboxSyncScheduler>());
        // Embeddings stay behind IEmbeddingGenerator and fail closed until a provider is configured.
        return services.AddTayOsEmbeddings(configuration);
    }
}
