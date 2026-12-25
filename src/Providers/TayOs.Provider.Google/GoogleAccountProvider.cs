using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;

namespace TayOs.Provider.Google;

/// <summary>Gmail, Google Calendar and Google Tasks accounts.</summary>
internal sealed class GoogleAccountProvider : IAccountProvider
{
    private static readonly MailThreadSource ThreadSource = new(new("Gmail"));
    private static readonly MailCleanupFeature Cleanup = new(
        new(GmailCleanupDestination.Archive, "Archive (remove Inbox label)",
            MailCleanupCacheEffect.RemoveSourceAndKeepOtherMemberships, "Remove label"),
        new(GmailCleanupDestination.Trash, "Move to Trash", MailCleanupCacheEffect.RemoveAll),
        ExcludedFolderId: "SENT");

    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Google, ThreadSource.Kind.Label)
    {
        Service = "Google",
        AccountTypeHint = "Google account",
        CalendarLabel = "Google"
    };

    internal static AccountProviderMetadata Metadata { get; } = new(new FeatureCollection
    {
        [typeof(MailThreadSource)] = ThreadSource,
        [typeof(MailCleanupFeature)] = Cleanup,
    });

    internal const string MailReadScope = "https://www.googleapis.com/auth/gmail.readonly";
    internal const string MailCleanupScope = "https://www.googleapis.com/auth/gmail.modify";
    internal const string CalendarReadScope = "https://www.googleapis.com/auth/calendar.readonly";
    private static readonly string[] Scopes = ["openid", "profile", "email"];

    public AccountProviderKind Kind => ProviderKind;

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
        if (!IsCredential(clientId) || !clientId!.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
            invalid.Add("GOOGLE_CLIENT_ID");
        if (!IsCredential(secret))
            invalid.Add("GOOGLE_CLIENT_SECRET");
        if (invalid.Count != 0)
        {
            return AccountProviderConfiguration.Invalid(ProviderKind, invalid);
        }

        // Offline access and consent make Google return the refresh token that delegated access needs.
        return AccountProviderConfiguration.Valid(new(ProviderKind, clientId!, secret!,
            "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
            "https://openidconnect.googleapis.com/v1/userinfo", Scopes,
            new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent select_account" })
        {
            PermissionsUrl = "https://myaccount.google.com/connections",
        });
    }

    private static bool IsCredential(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(c => c is > ' ' and <= '~');
}

/// <summary>Binds Gmail, Google Calendar and Google Tasks features to Google accounts, and stands aside for every other account.</summary>
internal sealed class GoogleAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, CancellationToken ct)
    {
        if (context.ProviderRow<GoogleAccountRow>() is null)
        {
            return ValueTask.CompletedTask;
        }

        context.Bind<IInboxChangesFeature>(() => new GmailInboxChangesFeature(context));
        context.Bind<IMailFoldersFeature>(() => new GmailMailFoldersFeature(context));
        context.Bind<IConversationFeature>(() => new GmailConversationFeature(context));
        context.Bind<IMessageBodyFeature>(() => new GmailConversationFeature(context));
        context.Bind<IRawMessageFeature>(() => new GmailRawMessageFeature(context));
        context.Bind<IMessageLinkFeature>(() => GmailMessageLink.Instance);
        context.Bind<ICalendarReadFeature>(() =>
            context.Services.GetService<IHttpClientFactory>() is { } http
                ? new GoogleCalendarReadFeature(context, http.CreateClient(GoogleExtensions.CalendarClientName)) : null);
        context.Bind<IMailMoveFeature>(() =>
            context.Services.GetKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Google) is { } writer
                ? new MailMoveFeature(context, writer) : null);
        context.Bind<ITaskReadFeature>(() =>
            context.Services.GetService<IHttpClientFactory>() is { } http
                ? new GoogleTaskReadFeature(context, http.CreateClient(GoogleExtensions.TasksClientName)) : null);
        context.Bind<ITaskWriteFeature>(() =>
            context.Services.GetService<IHttpClientFactory>() is { } http
                ? new GoogleTaskWriteFeature(context, http.CreateClient(GoogleExtensions.TasksWriteClientName)) : null);
        return ValueTask.CompletedTask;
    }
}

internal sealed class GmailMessageLink : IMessageLinkFeature
{
    internal static readonly GmailMessageLink Instance = new();

    public string WebLink(string messageId) => $"https://mail.google.com/mail/#all/{Uri.EscapeDataString(messageId)}";
}
