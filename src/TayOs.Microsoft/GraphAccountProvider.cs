using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;

namespace TayOs.Providers.Microsoft;

/// <summary>Outlook accounts, through Microsoft Graph.</summary>
internal sealed class GraphAccountProvider : AccountProviderBase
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
    private static readonly string[] Scopes = ["openid", "profile", "email", "offline_access"];
    private const string EntraHost = "https://login.microsoftonline.com";

    private const string PersonalPermissions = "https://account.live.com/consent/Manage";

    public override AccountProviderKind Kind => ProviderKind;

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

    public override void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        Bind<IInboxChangesFeature>(binding, features, () => new GraphInboxChangesFeature(binding,
            binding.Services.GetService<TimeProvider>() ?? TimeProvider.System));
        Bind<IMailFoldersFeature>(binding, features, () => new GraphMailFoldersFeature(binding,
            binding.Services.GetService<TimeProvider>() ?? TimeProvider.System));
        Bind<IConversationFeature>(binding, features, () => new GraphConversationFeature(binding));
        Bind<IMessageBodyFeature>(binding, features, () => new GraphConversationFeature(binding));
        Bind<IRawMessageFeature>(binding, features, () => new GraphRawMessageFeature(binding));
        Bind<IMessageLinkFeature>(binding, features, () => OutlookMessageLink.Instance);
        Bind<ICalendarReadFeature>(binding, features, () =>
            binding.Services.GetService<IHttpClientFactory>() is { } http
                ? new GraphCalendarReadFeature(binding,
                    new GraphCalendarProvider(http.CreateClient(MicrosoftExtensions.CalendarClientName), binding.IsCurrentClient))
                : null);
        // Only Outlook supports calendar changes. They need the write scope the calendar grant includes.
        Bind<ICalendarWriteFeature>(binding, features, () =>
            binding.Services.GetService<IHttpClientFactory>() is { } http
                ? new GraphCalendarWriteFeature(binding, new GraphCalendarChanges(http.CreateClient(MicrosoftExtensions.CalendarWriteClientName)))
                : null);
        Bind<IMailMoveFeature>(binding, features, () =>
            binding.Services.GetKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph) is { } writer
                ? new MailMoveFeature(binding, writer) : null);
    }

    private static string? NormalizeTenant(string? value) => value switch
    {
        "common" or "organizations" or "consumers" => value,
        _ => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null
    };
}

/// <summary>Links to a message in Outlook on the web by its immutable ID, which Inbox sync requests.</summary>
internal sealed class OutlookMessageLink : IMessageLinkFeature
{
    public static readonly OutlookMessageLink Instance = new();

    public string WebLink(string messageId) => $"https://outlook.office.com/mail/inbox/id/{Uri.EscapeDataString(messageId)}";
}
