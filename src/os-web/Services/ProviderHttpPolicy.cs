using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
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

internal sealed class CredentialAccessTokens(CredentialAccountHttp http, IDataProtectionProvider protection, TimeProvider time)
    : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1))];

    internal readonly record struct Key(Guid Owner, string Provider, string Alias, Guid Revision);
    private sealed record Entry(string ProtectedAuthorization, DateTimeOffset ExpiresAtUtc);

    public async Task<string> GetAsync(Key key, ICredentialAccountTokenSource source, ServerAccountCredential credential,
        Func<CancellationToken, Task> check, CancellationToken ct)
    {
        var gate = _gates[(uint)key.GetHashCode() % _gates.Length];
        var protector = protection.CreateProtector("TaylorOS.CredentialAccessToken.v1", key.Owner.ToString("N"),
            key.Provider, key.Alias, key.Revision.ToString("N"));
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.Get<Entry>(key) is { } entry && entry.ExpiresAtUtc > time.GetUtcNow())
                return protector.Unprotect(entry.ProtectedAuthorization);

            var token = await http.ExchangeAccessTokenAsync(source, credential, check, ct);
            var lifetime = token.ExpiresAtUtc - time.GetUtcNow();
            if (lifetime <= TimeSpan.Zero)
                throw new AccountProviderException(AccountProviderFailure.Incomplete);
            _cache.Set(key, new Entry(protector.Protect(token.Authorization), token.ExpiresAtUtc),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
            return token.Authorization;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Remove(Key key) => _cache.Remove(key);

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _gates)
            gate.Dispose();
    }
}

internal sealed class CredentialAccountHttp(IHttpMessageHandlerFactory handlers, TimeProvider time)
{
    internal const string ClientName = "TaylorOS.CredentialAccount";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    internal const int MaxResponseBytes = 16 * 1024 * 1024;
    private const int MaxAuthorizationLength = 16 * 1024;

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
            || normalized.IsLoopback || credential.Authorization is { } value && !ValidAuthorization(value))
            return null;
        return credential with { Address = normalized };
    }

    public HttpClient Create(ServerAccountCredential credential, Func<CancellationToken, Task>? rejected = null,
        bool needsUpdate = false, Func<CancellationToken, Task>? checkProvider = null,
        Func<CancellationToken, Task<string>>? accessToken = null, Action? invalidateAccessToken = null) =>
        CreateClient(credential, new RequestHandler(credential, handlers.CreateHandler(ClientName), time, rejected, needsUpdate,
            checkProvider: checkProvider, accessToken: accessToken, invalidateAccessToken: invalidateAccessToken));

    public async Task<(ServerAccountCredential Credential, CredentialVerification Verification)?> VerifyAsync(
        ICredentialAccountProvider provider, ServerAccountCredential credential, IReadOnlyDictionary<string, string> input,
        ConnectedAccountAccess access, CancellationToken ct, Func<CancellationToken, Task> checkProvider)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = cancellation.Token;
        if (provider is ICredentialAccountExchange exchange)
        {
            using var exchangeClient = CreateExchangeClient(credential, checkProvider);
            var exchanged = await exchange.ExchangeAsync(exchangeClient, input, token);
            if (exchanged is null || Normalize(exchanged) is not { } normalized
                || Origin(normalized.Address) != Origin(credential.Address))
                return null;
            credential = normalized;
        }

        if (credential.ExpiresAtUtc <= time.GetUtcNow())
            return null;

        var verificationCredential = provider is ICredentialAccountTokenSource source
            ? credential with { Authorization = (await ExchangeAccessTokenAsync(source, credential, checkProvider, token)).Authorization }
            : credential;
        var handler = new RequestHandler(verificationCredential, handlers.CreateHandler(ClientName), time, null, false,
            mode: RequestMode.Verify, checkProvider: checkProvider);
        using var client = CreateClient(verificationCredential, handler);
        var verification = await provider.CheckAsync(client, access, token);
        token.ThrowIfCancellationRequested();
        return verification is not null && (handler.Verified || verification is CredentialVerification.Refused)
            ? (credential, verification) : null;
    }

    internal async Task<CredentialAccessToken> ExchangeAccessTokenAsync(ICredentialAccountTokenSource source,
        ServerAccountCredential credential, Func<CancellationToken, Task> checkProvider, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var client = CreateExchangeClient(credential, checkProvider);
        var access = await source.GetAccessTokenAsync(client, cancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        if (access.ExpiresAtUtc <= time.GetUtcNow() || !ValidAuthorization(access.Authorization))
            throw new AccountProviderException(AccountProviderFailure.Incomplete);
        return access;
    }

    private HttpClient CreateExchangeClient(ServerAccountCredential credential, Func<CancellationToken, Task> checkProvider) =>
        CreateClient(credential, new RequestHandler(credential, handlers.CreateHandler(ClientName), time, null, false,
            mode: RequestMode.Exchange, checkProvider: checkProvider));

    private static string Origin(Uri address) => address.GetLeftPart(UriPartial.Authority);

    private static bool ValidAuthorization(string value) =>
        value.Length <= MaxAuthorizationLength && AuthenticationHeaderValue.TryParse(value, out _);

    private static HttpClient CreateClient(ServerAccountCredential credential, HttpMessageHandler handler) =>
        new(handler) { BaseAddress = credential.Address, Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes };

    private enum RequestMode { Runtime, Verify, Exchange }

    private sealed class RequestHandler(ServerAccountCredential credential, HttpMessageHandler transport, TimeProvider time,
        Func<CancellationToken, Task>? rejected, bool needsUpdate, RequestMode mode = RequestMode.Runtime,
        Func<CancellationToken, Task>? checkProvider = null, Func<CancellationToken, Task<string>>? accessToken = null,
        Action? invalidateAccessToken = null) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _transport = new(transport, disposeHandler: false);
        private readonly AuthenticationHeaderValue? _authorization =
            credential.Authorization is { } value ? AuthenticationHeaderValue.Parse(value) : null;
        private readonly string _origin = Origin(credential.Address);
        private int _rejected = needsUpdate ? 1 : 0;
        private int _verified;
        public bool Verified => Volatile.Read(ref _verified) != 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (checkProvider is not null)
                await checkProvider(ct);

            if (Volatile.Read(ref _rejected) != 0 || credential.ExpiresAtUtc <= time.GetUtcNow())
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            if (mode == RequestMode.Verify && request.Method.Method is not ("GET" or "HEAD" or "PROPFIND" or "REPORT")
                || mode == RequestMode.Exchange && request.Method.Method is not ("GET" or "HEAD" or "POST"))
                throw new AccountProviderException(AccountProviderFailure.Incomplete);

            using var deadline = new CancellationTokenSource(Timeout, time);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var token = cancellation.Token;
            // Both URL credentials and Authorization must stay out of provider HTTP telemetry.
            using var suppression = SuppressInstrumentationScope.Begin();
            try
            {
                var address = request.RequestUri!;
                var authorization = _authorization;
                var needsToken = accessToken is not null;
                for (var redirects = 0; ; redirects++)
                {
                    if (!PublicDestinationPolicy.TryNormalize(address, requireHttps: true, out var normalized)
                        || normalized.IsLoopback || Origin(normalized) != _origin)
                        throw new AccountProviderException(AccountProviderFailure.Incomplete);
                    if (needsToken)
                    {
                        try
                        {
                            authorization = AuthenticationHeaderValue.Parse(await accessToken!(token));
                        }
                        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
                        {
                            await RejectAsync(token);
                            throw;
                        }
                        needsToken = false;
                        if (checkProvider is not null)
                            await checkProvider(token);
                    }
                    if (Volatile.Read(ref _rejected) != 0 || credential.ExpiresAtUtc <= time.GetUtcNow())
                        throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                    request.RequestUri = normalized;
                    request.Headers.Host = null;
                    request.Headers.Authorization = authorization;
                    request.Version = HttpVersion.Version11;
                    request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

                    var response = await _transport.SendAsync(request, token);
                    try
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            if (invalidateAccessToken is not null)
                            {
                                // The short-lived token was rejected, not the saved key. Let the next call renew; don't replay this request.
                                invalidateAccessToken();
                                throw new AccountProviderException(AccountProviderFailure.Transient);
                            }
                            await RejectAsync(token);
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

        private async Task RejectAsync(CancellationToken ct)
        {
            Interlocked.Exchange(ref _rejected, 1);
            if (rejected is not null)
                await rejected(ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _transport.Dispose();
            base.Dispose(disposing);
        }
    }
}
