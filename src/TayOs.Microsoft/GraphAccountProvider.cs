using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Providers.Microsoft;

/// <summary>Outlook accounts, through Microsoft Graph.</summary>
internal sealed class GraphAccountProvider : IAccountProvider
{
    private static readonly MailThreadSource ThreadSource = new(new("Outlook"));
    private static readonly MailCleanupFeature Cleanup = new(
        new(OutlookCleanupDestination.Archive, "Move to Archive", MailCleanupCacheEffect.RemoveSource),
        new(OutlookCleanupDestination.DeletedItems, "Move to Deleted Items", MailCleanupCacheEffect.RemoveSource));

    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Graph, ThreadSource.Kind.Label)
    {
        Service = "Microsoft",
        AccountTypeHint = "Microsoft personal or work account"
    };

    internal static AccountProviderMetadata Metadata { get; } = new(new FeatureCollection
    {
        [typeof(MailThreadSource)] = ThreadSource,
        [typeof(MailCleanupFeature)] = Cleanup,
    });

    internal const string MailReadScope = "Mail.Read";
    internal const string MailCleanupScope = "Mail.ReadWrite";
    internal const string CalendarReadScope = "Calendars.Read";
    internal const string CalendarWriteScope = "Calendars.ReadWrite";
    internal const string TasksReadScope = "Tasks.Read";
    internal const string TasksWriteScope = "Tasks.ReadWrite";
    private static readonly string[] Scopes = ["openid", "profile", "email", "offline_access"];
    private const string EntraHost = "https://login.microsoftonline.com";

    private const string PersonalPermissions = "https://account.live.com/consent/Manage";

    public AccountProviderKind Kind => ProviderKind;

    /// <summary>Reads the <c>GRAPH_*</c> settings. Not configured when none of them is set.</summary>
    public static AccountProviderConfiguration ReadConfiguration(Func<string, string?> read)
    {
        var clientId = read("GRAPH_CLIENT_ID");
        var secret = read("GRAPH_CLIENT_SECRET");
        var tenant = read("GRAPH_TENANT_ID");
        var authority = read("GRAPH_AUTHORITY");
        if (clientId is null && secret is null && tenant is null && authority is null)
        {
            return AccountProviderConfiguration.NotConfigured(ProviderKind);
        }

        var tenantFromAuthority = authority?.StartsWith(EntraHost + "/", StringComparison.Ordinal) == true
            ? authority[(EntraHost.Length + 1)..].TrimEnd('/')
            : null;
        var tenantId = NormalizeTenant(tenant ?? tenantFromAuthority);
        List<string> invalid = [];
        if (!Guid.TryParseExact(clientId, "D", out var graphClientId) || graphClientId == Guid.Empty)
            invalid.Add("GRAPH_CLIENT_ID");
        if (string.IsNullOrEmpty(secret) || secret.Any(c => c is <= ' ' or > '~'))
            invalid.Add("GRAPH_CLIENT_SECRET");
        if (tenantId is null || (authority is not null && NormalizeTenant(tenantFromAuthority) != tenantId))
            invalid.Add("GRAPH_TENANT_ID or GRAPH_AUTHORITY");
        if (invalid.Count != 0)
        {
            return AccountProviderConfiguration.Invalid(ProviderKind, invalid);
        }

        var endpoint = $"{EntraHost}/{tenantId}/oauth2/v2.0";
        return AccountProviderConfiguration.Valid(new(ProviderKind, graphClientId.ToString("D"), secret!,
            endpoint + "/authorize", endpoint + "/token", "https://graph.microsoft.com/oidc/userinfo", Scopes,
            new Dictionary<string, string> { ["prompt"] = "select_account" })
        {
            PermissionsUrl = tenantId == "consumers" ? PersonalPermissions : "https://myapplications.microsoft.com/",
            PersonalPermissionsUrl = tenantId == "common" ? PersonalPermissions : null,
        });
    }

    private static string? NormalizeTenant(string? value) => value switch
    {
        "common" or "organizations" or "consumers" => value,
        _ => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null
    };
}

/// <summary>Binds Outlook and To Do features to Microsoft accounts, and stands aside for every other account.</summary>
internal sealed class GraphAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, CancellationToken ct)
    {
        if (context.ProviderRow<MicrosoftAccountRow>() is not { } row)
        {
            return ValueTask.CompletedTask;
        }

        var time = context.Services.GetService<TimeProvider>() ?? TimeProvider.System;
        context.Bind<IInboxChangesFeature>(() => new GraphInboxChangesFeature(context, time));
        context.Bind<IMailFoldersFeature>(() => new GraphMailFoldersFeature(context, time));
        context.Bind<IConversationFeature>(() => new GraphConversationFeature(context));
        context.Bind<IMessageBodyFeature>(() => new GraphConversationFeature(context));
        context.Bind<IRawMessageFeature>(() => new GraphRawMessageFeature(context));
        context.Bind<IMessageLinkFeature>(() => OutlookMessageLink.Instance);
        context.Bind<ICalendarReadFeature>(() =>
            context.Services.GetService<IHttpClientFactory>() is { } http
                ? new GraphCalendarReadFeature(context,
                    new GraphCalendarProvider(http.CreateClient(MicrosoftExtensions.CalendarClientName), context.IsCurrentClient))
                : null);
        // Only Outlook supports calendar changes. They need the write scope the calendar grant includes.
        context.Bind<ICalendarWriteFeature>(() =>
            context.Services.GetService<IHttpClientFactory>() is { } http
                ? new GraphCalendarWriteFeature(context, row.ProviderAccountId,
                    new GraphCalendarChanges(http.CreateClient(MicrosoftExtensions.CalendarWriteClientName)))
                : null);
        context.Bind<IMailMoveFeature>(() =>
            context.Services.GetKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph) is { } writer
                ? new MailMoveFeature(context, writer) : null);
        context.Bind<ITaskReadFeature>(() =>
            new GraphTaskReader(TasksClient(), context.Host.Alias, context.Tokens, context.IsCurrentClient));
        context.Bind<ITaskWriteFeature>(() =>
            new GraphTaskWriter(TasksClient(), context.Host.Alias, context.Tokens, context.IsCurrentClient));
        return ValueTask.CompletedTask;

        HttpClient TasksClient() => context.Services.GetRequiredService<IHttpClientFactory>()
            .CreateClient(MicrosoftExtensions.TasksClientName);
    }
}

/// <summary>Links to a message in Outlook on the web by its immutable ID, which Inbox sync requests.</summary>
internal sealed class OutlookMessageLink : IMessageLinkFeature
{
    public static readonly OutlookMessageLink Instance = new();

    public string WebLink(string messageId) => $"https://outlook.office.com/mail/inbox/id/{Uri.EscapeDataString(messageId)}";
}
