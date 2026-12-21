using DnsClient;

namespace TayOs.Mail;

/// <summary>
/// Looks up DKIM key records with a <c>TXT</c> query through the host's configured resolver. Each query has a 3-second
/// timeout and one retry. Answers are cached for their TTL, between 1 minute and 1 hour, and failed lookups for 1 minute.
/// </summary>
internal sealed class DnsDkimKeyRecords(ILookupClient lookup) : IDkimKeyRecords
{
    public static LookupClientOptions Options => new()
    {
        Timeout = TimeSpan.FromSeconds(3),
        Retries = 1,
        UseCache = true,
        MinimumCacheTimeout = TimeSpan.FromMinutes(1),
        MaximumCacheTimeout = TimeSpan.FromHours(1),
        CacheFailedResults = true,
        FailedResultsCacheDuration = TimeSpan.FromMinutes(1),
        ThrowDnsErrors = false,
        UseTcpFallback = true,
    };

    public async Task<DkimKeyLookup> QueryTxtAsync(string name, CancellationToken ct)
    {
        try
        {
            var response = await lookup.QueryAsync(name, QueryType.TXT, QueryClass.IN, ct);
            if (response.HasError)
            {
                return response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain ? DkimKeyLookup.NotFound : DkimKeyLookup.Failed;
            }
            // Each record's character-strings are joined; separate records stay separate.
            return new(DkimKeyLookupStatus.Found, response.Answers.TxtRecords().Select(record => string.Concat(record.Text)).ToList());
        }
        catch (DnsResponseException)
        {
            return DkimKeyLookup.Failed;
        }
    }
}

internal static class OneClickUnsubscribeRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddOneClickUnsubscribeVerification()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IDkimKeyRecords>(_ => new DnsDkimKeyRecords(new LookupClient(DnsDkimKeyRecords.Options)));
            services.TryAddSingleton<IOneClickUnsubscribeVerifier, OneClickUnsubscribeVerifier>();
            services.TryAddScoped<CleanupUnsubscribeChecks>();
            return builder;
        }
    }
}
