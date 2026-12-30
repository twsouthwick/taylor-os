using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;

namespace TayOs.Provider.Ics;

internal sealed class IcsAccountProvider(TimeProvider time) : ICredentialAccountProvider
{
    internal static readonly AccountProviderKind ProviderKind = new("ics", "ICS calendar")
    {
        Service = "the calendar feed",
        AccountTypeHint = "Subscribe to a read-only calendar by pasting its private or public link."
    };

    public AccountProviderKind Kind => ProviderKind;

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("link", out var link)
            || !Uri.TryCreate(link.Trim(), UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https" or "webcal") || address.Host.Length == 0
            || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
            return null;

        if (address.Scheme == "webcal")
            address = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps }.Uri;
        return new(address);
    }

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        if (access != ConnectedAccountAccess.CalendarRead)
            return null;

        try
        {
            var download = await IcsFeed.DownloadAsync(client, null, ct);
            var day = new DateTimeOffset(time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
            var calendar = IcsFeed.Parse(download.Body, day.AddDays(-2), day.AddDays(9), ct);
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(client.BaseAddress!.AbsoluteUri)));
            return new(id, calendar.Name);
        }
        catch (CalendarPayloadException)
        {
            // Verification presents a safe failure in Accounts rather than parser details.
            return null;
        }
    }
}

internal sealed class IcsAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<IcsAccountRow>() is { } row)
        {
            context.Bind<ICalendarReadFeature>(() => new IcsReadFeature(context.Http,
                context.Services.GetRequiredService<IcsFeedCache>(), new(row.OwnerId, row.Alias, context.Revision),
                context.Host.DisplayName));
        }
        return next();
    }
}
