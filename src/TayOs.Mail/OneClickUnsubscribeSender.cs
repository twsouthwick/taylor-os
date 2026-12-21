using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TayOs.Mail;

/// <summary>
/// Sends approved one-click unsubscribe requests through its own named client: one form POST, no redirects, cookies, proxy
/// or activity headers, and the connection dialed through <see cref="PublicDestinationPolicy"/>. The response body is
/// never read, and nothing about the endpoint is logged.
/// </summary>
internal sealed class OneClickUnsubscribeSender(IHttpClientFactory clients) : IOneClickUnsubscribeSender
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct)
    };

    public async Task<CleanupUnsubscribeOutcome> SendAsync(Uri endpoint, CancellationToken ct)
    {
        if (!endpoint.IsDefaultPort || !PublicDestinationPolicy.TryNormalize(endpoint, requireHttps: true, out var target))
        {
            return CleanupUnsubscribeOutcome.Blocked;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes(OneClickUnsubscribeHeaders.OneClick))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        try
        {
            using var response = await clients.CreateClient(IOneClickUnsubscribeSender.HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? CleanupUnsubscribeOutcome.Succeeded
                : response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500
                    ? CleanupUnsubscribeOutcome.Attempting
                    : CleanupUnsubscribeOutcome.Failed;
        }
        catch (HttpRequestException ex) when (ex.InnerException is DestinationBlockedException)
        {
            return CleanupUnsubscribeOutcome.Blocked;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // The request may have reached the sender, so the outcome is unknown and it is never retried.
            return CleanupUnsubscribeOutcome.Attempting;
        }
    }
}

internal static class OneClickUnsubscribeSenderRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers the unsubscribe sender and its client, and lets an apply job record a request's outcome after it was
        /// cancelled, because the request may already have been sent.
        /// </summary>
        internal ITayOsBuilder AddOneClickUnsubscribeSender()
        {
            var services = builder.Builder.Services;
            services.AddHttpClient(IOneClickUnsubscribeSender.HttpClientName, client => client.Timeout = OneClickUnsubscribeSender.Timeout)
                .ConfigurePrimaryHttpMessageHandler(CreateHandler)
                .RemoveAllLoggers();
            services.TryAddSingleton<IOneClickUnsubscribeSender, OneClickUnsubscribeSender>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobWriteReceiptPolicy, CleanupWriteReceipts>());
            return builder;

            static HttpMessageHandler CreateHandler() => OneClickUnsubscribeSender.CreateHandler();
        }
    }
}

internal sealed class CleanupWriteReceipts : IJobWriteReceiptPolicy
{
    public JobKind Kind => MailJobKinds.ApplyCleanupPlan;
}
