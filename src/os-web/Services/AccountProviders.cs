using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Services;

internal static class AccountProviderFeatures
{
    /// <summary>The features every mail and calendar provider binds.</summary>
    internal static readonly Type[] Common =
        [typeof(IInboxChangesFeature), typeof(IConversationFeature), typeof(ICalendarReadFeature), typeof(IMailMoveFeature)];

    /// <summary>Binds cleanup moves when the owner enabled cleanup and the provider's cleanup writer is registered.</summary>
    internal static IMailMoveFeature? MailMove(AccountBinding binding, string provider) =>
        binding.Services.GetKeyedService<IMailboxCleanupWriter>(provider) is { } writer ? new MailMoveFeature(binding, writer) : null;

    internal static bool IsCredential(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(c => c is > ' ' and <= '~');
}

/// <summary>Outlook accounts, through Microsoft Graph.</summary>
internal sealed class GraphAccountProvider(TimeProvider time) : AccountProviderBase
{
    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Graph, "Outlook")
    {
        Service = "Microsoft"
    };
    internal static readonly string[] Scopes = ["openid", "profile", "email", "offline_access"];
    private const string EntraHost = "https://login.microsoftonline.com";
    private static readonly Type[] GraphFeatures =
        [.. AccountProviderFeatures.Common, typeof(ICalendarWriteFeature), typeof(IMessageLinkFeature)];

    public override AccountProviderKind Kind => ProviderKind;
    public override IReadOnlyCollection<Type> SupportedFeatures => GraphFeatures;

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
        if (!AccountProviderFeatures.IsCredential(secret))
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
            new Dictionary<string, string> { ["prompt"] = "select_account" }));
    }

    public override void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        Bind<IInboxChangesFeature>(binding, features, () => new GraphInboxChangesFeature(binding, time));
        Bind<IConversationFeature>(binding, features, () => new ConversationFeature(binding, InboxConversationReader.GraphAsync));
        Bind<IMessageLinkFeature>(binding, features, () => OutlookMessageLink.Instance);
        Bind<ICalendarReadFeature>(binding, features, () =>
            binding.Services.GetService<GraphCalendarProvider>() is { } reader ? new CalendarReadFeature(binding, reader) : null);
        // Only Outlook supports calendar changes. They need the write scope the calendar grant includes.
        Bind<ICalendarWriteFeature>(binding, features, () =>
            binding.Services.GetService<GraphCalendarChanges>() is { } changes ? new GraphCalendarWriteFeature(binding, changes) : null);
        Bind(binding, features, () => AccountProviderFeatures.MailMove(binding, Kind.Id));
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

/// <summary>Gmail and Google Calendar accounts.</summary>
internal sealed class GoogleAccountProvider : AccountProviderBase
{
    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Google, "Gmail")
    {
        Service = "Google",
        CalendarLabel = "Google"
    };
    internal static readonly string[] Scopes = ["openid", "profile", "email"];

    public override AccountProviderKind Kind => ProviderKind;
    public override IReadOnlyCollection<Type> SupportedFeatures => AccountProviderFeatures.Common;

    /// <summary>Reads the <c>GOOGLE_*</c> settings. Not configured when neither is set.</summary>
    public static AccountProviderConfiguration ReadConfiguration(Func<string, string?> read)
    {
        var clientId = read("GOOGLE_CLIENT_ID");
        var secret = read("GOOGLE_CLIENT_SECRET");
        if (clientId is null && secret is null)
        {
            return AccountProviderConfiguration.NotConfigured(ProviderKind);
        }

        List<string> invalid = [];
        if (!AccountProviderFeatures.IsCredential(clientId) || !clientId!.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
            invalid.Add("GOOGLE_CLIENT_ID");
        if (!AccountProviderFeatures.IsCredential(secret))
            invalid.Add("GOOGLE_CLIENT_SECRET");
        if (invalid.Count != 0)
        {
            return AccountProviderConfiguration.Invalid(ProviderKind, invalid);
        }

        // Offline access and consent make Google return the refresh token that delegated access needs.
        return AccountProviderConfiguration.Valid(new(ProviderKind, clientId!, secret!,
            "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
            "https://openidconnect.googleapis.com/v1/userinfo", Scopes,
            new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent select_account" }));
    }

    public override void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        Bind<IInboxChangesFeature>(binding, features, () => new GmailInboxChangesFeature(binding));
        Bind<IConversationFeature>(binding, features, () => new ConversationFeature(binding, InboxConversationReader.GmailAsync));
        Bind<ICalendarReadFeature>(binding, features, () =>
            binding.Services.GetService<GoogleCalendarProvider>() is { } reader ? new CalendarReadFeature(binding, reader) : null);
        Bind(binding, features, () => AccountProviderFeatures.MailMove(binding, Kind.Id));
    }
}

internal static class AccountProviderKinds
{
    public static readonly IReadOnlyList<AccountProviderKind> All = [GraphAccountProvider.ProviderKind, GoogleAccountProvider.ProviderKind];

    public static AccountProviderKind? Find(string? id) => All.SingleOrDefault(kind => kind.Id == id);
}
