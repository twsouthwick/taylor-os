using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.CalDav;

internal sealed class CalDavAccountProvider : ICredentialAccountProvider
{
    internal static readonly AccountProviderKind ProviderKind = new("caldav", "CalDAV calendar")
    {
        Service = "the CalDAV server",
        AccountTypeHint = "Connect iCloud, Fastmail, Nextcloud or another CalDAV server with an app-specific password."
    };

    internal static readonly AccountCredentialField[] Fields =
    [
        new("server", "Server address", AccountCredentialFieldKind.Address)
        {
            Help = "For example https://caldav.icloud.com, https://caldav.fastmail.com or your Nextcloud address."
        },
        new("username", "Username", AccountCredentialFieldKind.Text)
        {
            Help = "Usually your email address or account name."
        },
        new("password", "App-specific password", AccountCredentialFieldKind.Secret)
        {
            Help = "iCloud and Fastmail require an app-specific password, not your account password. "
                + "Nextcloud accepts an app password from its security settings."
        }
    ];

    public AccountProviderKind Kind => ProviderKind;

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("server", out var server) || !fields.TryGetValue("username", out var username)
            || !fields.TryGetValue("password", out var password))
            return null;
        server = server.Trim();
        if (!server.Contains("://", StringComparison.Ordinal))
            server = "https://" + server;
        username = username.Trim();
        if (!Uri.TryCreate(server, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || address.Host.Length == 0 || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
            || username.Length is 0 or > 256 || username.Contains(':') || username.Any(char.IsControl)
            || password.Length is 0 or > 1024 || password.Any(char.IsControl))
            return null;
        return new(address, CalDavDiscovery.BasicAuthorization(username, password));
    }

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        const ConnectedAccountAccess supported = ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.TasksRead;
        if (access == ConnectedAccountAccess.None || (access & ~supported) != 0)
            return null;

        try
        {
            var home = await CalDavDiscovery.DiscoverAsync(client, ct);
            var collections = access.HasFlag(ConnectedAccountAccess.CalendarRead)
                ? await CalDavDiscovery.ListCalendarsAsync(client, home.Home, ct)
                : await CalDavDiscovery.ListTaskListsAsync(client, home.Home, ct);
            if (collections is null)
                return null;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CalDavProtocol.Key(home.Principal))));
            return new(id, home.DisplayName ?? home.Principal.Host);
        }
        catch (Exception ex) when (ex is CalendarPayloadException
            || ex is AccountProviderException { Failure: AccountProviderFailure.NotFound or AccountProviderFailure.Incomplete })
        {
            // Verification presents a safe failure in Accounts rather than server details.
            return null;
        }
    }
}

internal sealed class CalDavAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<CalDavAccountRow>() is { } row)
        {
            context.Bind<ICalendarReadFeature>(() => new CalDavReadFeature(context.Http,
                context.Services.GetRequiredService<CalDavCache>(), new(row.OwnerId, row.Alias, context.Revision)));
            context.Bind<ITaskReadFeature>(() => new CalDavTaskReader(context.Http, context.Host.Alias));
        }
        return next();
    }
}
