using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using OpenTelemetry;
using Polly;

namespace TayOs.Services;

internal static class ProviderHttpPolicy
{
    internal static void ConfigureReadClient(IHttpClientBuilder client)
    {
        // Token exchanges use a different transport. Let the job handle provider throttling.
        client.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddStandardResilienceHandler(options =>
            {
                var retryTransient = options.Retry.ShouldHandle;
                options.Retry.ShouldHandle = args =>
                    args.Context.GetRequestMessage()?.Method is { } method && (method == HttpMethod.Get || method == HttpMethod.Head)
                        && args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests
                        ? retryTransient(args)
                        : ValueTask.FromResult(false);
                options.Retry.MaxRetryAttempts = 1;

                var breakOnTransient = options.CircuitBreaker.ShouldHandle;
                options.CircuitBreaker.ShouldHandle = args => args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests
                    ? ValueTask.FromResult(false)
                    : breakOnTransient(args);
            });
        // The standard handler disables HttpClient's timeout, but its own budget stops at response headers.
        client.ConfigureHttpClient(http => http.Timeout = TimeSpan.FromSeconds(30));
    }
}

internal sealed class CredentialAccountHttp(IHttpMessageHandlerFactory handlers, TimeProvider time)
{
    internal const string ClientName = "TaylorOS.CredentialAccount";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    internal const int MaxResponseBytes = 16 * 1024 * 1024;

    internal static SocketsHttpHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        SslOptions = new()
        {
            // Certificate validation must not open connections outside the checked transport.
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            }
        },
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct)
    };

    internal static ServerAccountCredential? Normalize(ServerAccountCredential credential)
    {
        var address = credential.Address;
        if (address.IsAbsoluteUri && address.Scheme == "webcal")
            address = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps }.Uri;
        if (!PublicDestinationPolicy.TryNormalize(address, requireHttps: true, out var normalized)
            || normalized.IsLoopback || credential.Authorization is { } value && !AuthenticationHeaderValue.TryParse(value, out _))
            return null;
        return credential with { Address = normalized };
    }

    public HttpClient Create(ServerAccountCredential credential, Func<CancellationToken, Task>? rejected = null,
        bool needsUpdate = false, Func<CancellationToken, Task>? checkProvider = null) =>
        CreateClient(credential, new RequestHandler(credential, handlers.CreateHandler(ClientName), time, rejected, needsUpdate,
            checkProvider: checkProvider));

    public async Task<ProviderAccount?> VerifyAsync(ICredentialAccountProvider provider, ServerAccountCredential credential,
        ConnectedAccountAccess access, CancellationToken ct, Func<CancellationToken, Task>? checkProvider = null)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var handler = new RequestHandler(credential, handlers.CreateHandler(ClientName), time, null, false, verifying: true,
            checkProvider: checkProvider);
        using var client = CreateClient(credential, handler);
        var profile = await provider.VerifyAsync(client, access, cancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        return handler.Verified ? profile : null;
    }

    private static HttpClient CreateClient(ServerAccountCredential credential, HttpMessageHandler handler) =>
        new(handler) { BaseAddress = credential.Address, Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes };

    private sealed class RequestHandler(ServerAccountCredential credential, HttpMessageHandler transport, TimeProvider time,
        Func<CancellationToken, Task>? rejected, bool needsUpdate, bool verifying = false,
        Func<CancellationToken, Task>? checkProvider = null) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _transport = new(transport, disposeHandler: false);
        private readonly AuthenticationHeaderValue? _authorization =
            credential.Authorization is { } value ? AuthenticationHeaderValue.Parse(value) : null;
        private readonly string _origin = credential.Address.GetLeftPart(UriPartial.Authority);
        private int _rejected = needsUpdate ? 1 : 0;
        private int _verified;
        public bool Verified => Volatile.Read(ref _verified) != 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (checkProvider is not null)
                await checkProvider(ct);

            if (Volatile.Read(ref _rejected) != 0)
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            if (verifying && request.Method.Method is not ("GET" or "HEAD" or "PROPFIND" or "REPORT"))
                throw new AccountProviderException(AccountProviderFailure.Incomplete);

            using var deadline = new CancellationTokenSource(Timeout, time);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var token = cancellation.Token;
            // Both URL credentials and Authorization must stay out of provider HTTP telemetry.
            using var suppression = SuppressInstrumentationScope.Begin();
            try
            {
                var address = request.RequestUri!;
                for (var redirects = 0; ; redirects++)
                {
                    if (!PublicDestinationPolicy.TryNormalize(address, requireHttps: true, out var normalized)
                        || normalized.IsLoopback || normalized.GetLeftPart(UriPartial.Authority) != _origin)
                        throw new AccountProviderException(AccountProviderFailure.Incomplete);
                    request.RequestUri = normalized;
                    request.Headers.Host = null;
                    request.Headers.Authorization = _authorization;
                    request.Version = HttpVersion.Version11;
                    request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

                    var response = await _transport.SendAsync(request, token);
                    try
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            if (rejected is not null)
                                await rejected(token);
                            Interlocked.Exchange(ref _rejected, 1);
                            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                        }
                        if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                        {
                            // WebDAV discovery (RFC 6764) redirects PROPFIND, which reads like GET.
                            if (redirects == 3 || request.Method != HttpMethod.Get && request.Method != HttpMethod.Head
                                    && request.Method.Method != "PROPFIND"
                                || response.Headers.Location is not { } location || !Uri.TryCreate(normalized, location, out address!))
                                throw new AccountProviderException(AccountProviderFailure.Incomplete);
                            response.Dispose();
                            continue;
                        }
                        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, token);
                        // Callers resolve relative WebDAV hrefs against the final, rechecked address.
                        response.RequestMessage = request;
                        if (response.IsSuccessStatusCode)
                            Interlocked.Exchange(ref _verified, 1);
                        return response;
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                }
            }
            catch (HttpRequestException)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _transport.Dispose();
            base.Dispose(disposing);
        }
    }
}
