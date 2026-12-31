using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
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
    private readonly Lock _updates = new();

    internal readonly record struct Key(Guid Owner, string Provider, string Alias, Guid Revision);
    private sealed record Entry(string ProtectedAuthorization, DateTimeOffset ExpiresAtUtc, Guid Generation);

    public async Task<CredentialRequestAuthorization> GetAsync(Key key, ICredentialAccountTokenSource source, ServerAccountCredential credential,
        Func<CancellationToken, Task> check, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var protector = protection.CreateProtector("TaylorOS.CredentialAccessToken.v1", key.Owner.ToString("N"),
            key.Provider, key.Alias, key.Revision.ToString("N"));
        if (ReadCached() is { } cached)
            return cached;

        var gate = _gates[(uint)key.GetHashCode() % _gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (ReadCached() is { } current)
                return current;

            var token = await http.ExchangeAccessTokenAsync(source, credential, check, ct);
            var lifetime = token.ExpiresAtUtc - time.GetUtcNow();
            if (lifetime <= TimeSpan.Zero)
                throw new AccountProviderException(AccountProviderFailure.Incomplete);

            var entry = new Entry(protector.Protect(token.Authorization), token.ExpiresAtUtc, Guid.NewGuid());
            lock (_updates)
            {
                _cache.Set(key, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
            }
            return new(token.Authorization, entry.Generation);
        }
        finally
        {
            gate.Release();
        }

        CredentialRequestAuthorization? ReadCached() =>
            _cache.Get<Entry>(key) is { } entry && entry.ExpiresAtUtc > time.GetUtcNow()
                ? new(protector.Unprotect(entry.ProtectedAuthorization), entry.Generation) : null;
    }

    public void Remove(Key key, Guid? generation = null)
    {
        lock (_updates)
        {
            if (generation is null || _cache.Get<Entry>(key)?.Generation == generation)
                _cache.Remove(key);
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _gates)
            gate.Dispose();
    }
}

internal readonly record struct CredentialRequestAuthorization(string Value, Guid Generation)
{
    public override string ToString() => nameof(CredentialRequestAuthorization);
}

/// <summary>Sends a credential under the standard Authorization header or a provider-declared custom header.</summary>
internal static class CredentialHeaders
{
    private const int MaxNameLength = 64;

    // Names the transport, proxies or the browser security model own, plus the standard header that the default already uses.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Host", "Cookie", "Cookie2", "Set-Cookie", "Connection", "Keep-Alive", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Content-Length", "Content-Type", "Content-Encoding", "Expect", "Via", "Forwarded",
        "Origin", "Referer", "User-Agent", "Accept", "Accept-Encoding", "Range", "Date", "Max-Forwards", "Traceparent",
        "Tracestate", "Baggage", "X-Real-IP", "X-HTTP-Method-Override"
    };

    private static readonly string[] ReservedPrefixes = ["Proxy-", "Sec-", "X-Forwarded-", "Access-Control-", "If-"];

    internal static bool IsAllowed(string? name) => name is null
        || name.Length is > 0 and <= MaxNameLength && IsToken(name) && !Reserved.Contains(name)
            && !ReservedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool IsToken(string value) => value.All(c => char.IsAsciiLetterOrDigit(c)
        || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');

    internal static void Apply(HttpRequestMessage request, string? name, string? value)
    {
        request.Headers.Authorization = name is null && value is not null ? AuthenticationHeaderValue.Parse(value) : null;
        if (name is null)
            return;
        request.Headers.Remove(name);
        if (value is not null)
            request.Headers.TryAddWithoutValidation(name, value);
    }
}

internal sealed class CredentialPrivateNetworkOptions
{
    public bool Enabled { get; set; }
    public bool AllowCarrierGradeNat { get; set; }
    public bool AllowIpv6UniqueLocal { get; set; }
    public string[] AllowedRanges { get; set; } = [];
}

internal sealed class CredentialPrivateNetwork
{
    internal const string Section = "Accounts:PrivateNetwork";
    private static readonly IPNetwork[] Lan =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];
    private static readonly IPNetwork CarrierGradeNat = IPNetwork.Parse("100.64.0.0/10");
    private static readonly IPNetwork UniqueLocal = IPNetwork.Parse("fc00::/7");
    private static readonly IPAddress[] Metadata = [IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd20:ce::254")];

    private readonly IPNetwork[] _ranges;
    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>> _resolve;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _dial;

    public CredentialPrivateNetwork(IOptions<CredentialPrivateNetworkOptions> options) : this(options.Value) { }

    internal CredentialPrivateNetwork(CredentialPrivateNetworkOptions? options = null,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? resolve = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? dial = null)
    {
        _ranges = options is null ? [] : ParseRanges(options)
            ?? throw new InvalidOperationException("Accounts:PrivateNetwork contains a range outside the enabled private address families.");
        _resolve = resolve ?? ((host, ct) => new(Dns.GetHostAddressesAsync(host, ct)));
        _dial = dial ?? PublicDestinationPolicy.DialAsync;
    }

    internal bool Enabled => _ranges.Length != 0;
    internal static bool IsValid(CredentialPrivateNetworkOptions options) => ParseRanges(options) is not null;

    private static IPNetwork[]? ParseRanges(CredentialPrivateNetworkOptions options)
    {
        var families = new List<IPNetwork>(Lan);
        if (options.AllowCarrierGradeNat)
            families.Add(CarrierGradeNat);
        if (options.AllowIpv6UniqueLocal)
            families.Add(UniqueLocal);
        if (options.AllowedRanges.Length == 0)
            return options.Enabled ? [.. families] : [];

        var ranges = new List<IPNetwork>();
        foreach (var value in options.AllowedRanges)
        {
            if (!IPNetwork.TryParse(value, out var range) || !families.Any(family =>
                family.BaseAddress.AddressFamily == range.BaseAddress.AddressFamily
                && family.PrefixLength <= range.PrefixLength && family.Contains(range.BaseAddress)))
                return null;
            ranges.Add(range);
        }
        return options.Enabled ? [.. ranges] : [];
    }

    internal bool Allows(IPAddress address) =>
        !address.IsIPv4MappedToIPv6 && !IsScoped(address)
        && !Metadata.Contains(address) && _ranges.Any(range => range.Contains(address));

    private static bool IsScoped(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0;

    internal async ValueTask<IPAddress?> ResolveAsync(Uri address, CancellationToken ct)
    {
        if (!Enabled)
            return null;

        var answers = IPAddress.TryParse(address.IdnHost, out var literal)
            ? [literal]
            : await _resolve(address.IdnHost, ct);
        var addresses = answers.Select(ip => ip.IsIPv4MappedToIPv6 && !IsScoped(ip) ? ip.MapToIPv4() : ip).ToArray();
        if (addresses.Length != 0 && addresses.All(Allows))
            return addresses[0];
        if (address.Scheme == Uri.UriSchemeHttps && addresses.Length != 0
            && addresses.All(ip => !IsScoped(ip) && PublicDestinationPolicy.IsPublic(ip)))
            return null;

        throw new DestinationBlockedException("The credential destination is outside the configured private network policy.");
    }

    internal ValueTask<Stream> ConnectAsync(Uri origin, IPAddress pin, DnsEndPoint destination, CancellationToken ct)
    {
        // The socket endpoint can include the brackets from an IPv6 URI literal.
        var hostMatches = string.Equals(origin.IdnHost, destination.Host, StringComparison.OrdinalIgnoreCase)
            || origin.HostNameType == UriHostNameType.IPv6 && string.Equals(origin.Host, destination.Host, StringComparison.OrdinalIgnoreCase);
        if (!Allows(pin) || !hostMatches || origin.Port != destination.Port)
            throw new DestinationBlockedException("The credential destination does not match the confirmed endpoint.");
        return _dial(new IPEndPoint(pin, origin.Port), ct);
    }
}

internal sealed class CredentialAccountHttp(IHttpMessageHandlerFactory handlers, TimeProvider time, CredentialPrivateNetwork network)
{
    internal const string ClientName = "TaylorOS.CredentialAccount";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    internal const int MaxResponseBytes = 16 * 1024 * 1024;
    private const int MaxAuthorizationLength = 16 * 1024;

    internal static SocketsHttpHandler CreateTransport() => CreateTransport(PublicDestinationPolicy.ConnectAsync);

    private static SocketsHttpHandler CreateTransport(Func<DnsEndPoint, CancellationToken, ValueTask<Stream>> connect) => new()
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
        ConnectCallback = (context, ct) => connect(context.DnsEndPoint, ct)
    };

    internal ServerAccountCredential? Normalize(ServerAccountCredential credential, string? header = null)
    {
        if (!CredentialHeaders.IsAllowed(header))
            return null;
        var address = credential.Address;
        if (address.IsAbsoluteUri && address.Scheme == "webcal")
            address = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps }.Uri;
        if (!TryNormalize(address, network.Enabled, out var normalized)
            || IPAddress.TryParse(normalized.IdnHost, out var literal) && !PublicDestinationPolicy.IsPublic(literal)
                && !network.Allows(literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal)
            || credential.Authorization is { } value && !ValidAuthorization(value, header))
            return null;
        return credential with { Address = normalized, ConfirmedAddress = null };
    }

    internal static bool TryNormalize(Uri address, bool allowPrivate, out Uri normalized)
    {
        if (PublicDestinationPolicy.TryNormalize(address, requireHttps: true, out normalized))
            return !normalized.IsLoopback;
        if (!allowPrivate || !address.IsAbsoluteUri || address.Scheme is not ("http" or "https")
            || address.IsLoopback || address.Port == 0 || address.UserInfo.Length != 0
            || address.DnsSafeHost.Contains('%') || address.IdnHost.Contains('%'))
            return false;
        var host = address.IdnHost.TrimEnd('.');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            return false;
        normalized = new UriBuilder(address) { Host = host, Fragment = "" }.Uri;
        return normalized.AbsoluteUri.Length <= 2048;
    }

    internal async ValueTask<IPAddress?> ResolveAsync(ServerAccountCredential credential, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var suppression = SuppressInstrumentationScope.Begin();
        return await network.ResolveAsync(credential.Address, cancellation.Token);
    }

    public HttpClient Create(ServerAccountCredential credential, Func<CancellationToken, Task>? rejected = null,
        bool needsUpdate = false, Func<CancellationToken, Task>? checkProvider = null,
        Func<CancellationToken, Task<CredentialRequestAuthorization>>? accessToken = null, Action<Guid>? invalidateAccessToken = null,
        string? header = null) =>
        CreateClient(credential, CreateHandler(credential, rejected, needsUpdate, RequestMode.Runtime, checkProvider, header,
            accessToken, invalidateAccessToken));

    public async Task<(ServerAccountCredential Credential, CredentialVerification Verification)?> VerifyAsync(
        ICredentialAccountProvider provider, ServerAccountCredential credential, IReadOnlyDictionary<string, string> input,
        ConnectedAccountAccess access, CancellationToken ct, Func<CancellationToken, Task> checkProvider)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await VerifyWithinAsync(provider, credential, input, access, checkProvider, cancellation.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The host's deadline, not the owner, ended verification, so the server is slow or unreachable.
            return (credential, new CredentialVerification.Refused(
                $"{provider.Kind.Label} didn't respond in time. Try again when the server is reachable."));
        }
    }

    private async Task<(ServerAccountCredential Credential, CredentialVerification Verification)?> VerifyWithinAsync(
        ICredentialAccountProvider provider, ServerAccountCredential credential, IReadOnlyDictionary<string, string> input,
        ConnectedAccountAccess access, Func<CancellationToken, Task> checkProvider, CancellationToken token)
    {
        var header = provider.CredentialHeader;
        if (!CredentialHeaders.IsAllowed(header))
            return null;
        if (provider is ICredentialAccountExchange exchange)
        {
            using var exchangeClient = CreateExchangeClient(credential, checkProvider, header);
            var exchanged = await exchange.ExchangeAsync(exchangeClient, input, token);
            if (exchanged is null || Normalize(exchanged, header) is not { } normalized
                || Origin(normalized.Address) != Origin(credential.Address))
                return null;
            // The exchanged key keeps the owner-confirmed pin of the address it was exchanged at.
            credential = normalized with { ConfirmedAddress = credential.ConfirmedAddress };
        }

        if (credential.ExpiresAtUtc <= time.GetUtcNow())
            return null;

        var verificationCredential = provider is ICredentialAccountTokenSource source
            ? credential with { Authorization = (await ExchangeAccessTokenAsync(source, credential, checkProvider, token)).Authorization }
            : credential;
        var handler = CreateHandler(verificationCredential, null, false, RequestMode.Verify, checkProvider, header);
        using var client = CreateClient(verificationCredential, handler);
        var verification = await provider.CheckAsync(client, access, token);
        token.ThrowIfCancellationRequested();
        if (verification is CredentialVerification.Refused)
            return (credential, verification);
        if (verification is null || !handler.Verified)
            return null;

        var reportedExpiry = verification switch
        {
            CredentialVerification.Accepted accepted => accepted.ExpiresAtUtc,
            CredentialVerification.Confirm confirm => confirm.ExpiresAtUtc,
            _ => null,
        };
        if (reportedExpiry is { } expiry && (credential.ExpiresAtUtc is null || expiry < credential.ExpiresAtUtc))
            credential = credential with { ExpiresAtUtc = expiry };
        return credential.ExpiresAtUtc <= time.GetUtcNow() ? null : (credential, verification);
    }

    internal async Task<CredentialAccessToken> ExchangeAccessTokenAsync(ICredentialAccountTokenSource source,
        ServerAccountCredential credential, Func<CancellationToken, Task> checkProvider, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var client = CreateExchangeClient(credential, checkProvider, source.CredentialHeader);
        var access = await source.GetAccessTokenAsync(client, cancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        if (access.ExpiresAtUtc <= time.GetUtcNow() || !ValidAuthorization(access.Authorization, source.CredentialHeader))
            throw new AccountProviderException(AccountProviderFailure.Incomplete);
        return access;
    }

    private HttpClient CreateExchangeClient(ServerAccountCredential credential, Func<CancellationToken, Task> checkProvider,
        string? header) =>
        CreateClient(credential, CreateHandler(credential, null, false, RequestMode.Exchange, checkProvider, header));

    internal static string Origin(Uri address) => address.GetLeftPart(UriPartial.Authority);

    internal static bool ValidAuthorization(string value, string? header) => header is null
        ? value.Length <= MaxAuthorizationLength && AuthenticationHeaderValue.TryParse(value, out _)
        : value.Length is > 0 and <= MaxAuthorizationLength && CredentialHeaders.IsToken(value);

    /// <summary>A socket connector over the same transport as <see cref="Create"/>: the confirmed pin or the public policy.</summary>
    public CredentialSocketConnector CreateSocketConnector(ServerAccountCredential credential, Func<CancellationToken, Task> rejected,
        bool needsUpdate, Func<CancellationToken, Task> checkProvider, string? header)
    {
        if (credential.ConfirmedAddress is null)
            return new(credential, header, time, rejected, needsUpdate, checkProvider, () => handlers.CreateHandler(ClientName),
                pinned: false);

        var allowed = IPAddress.TryParse(credential.ConfirmedAddress, out var pin) && network.Allows(pin);
        return new(credential, header, time, rejected, needsUpdate || !allowed, checkProvider,
            () => CreateTransport((endpoint, token) => network.ConnectAsync(credential.Address, pin!, endpoint, token)), pinned: true);
    }

    private RequestHandler CreateHandler(ServerAccountCredential credential, Func<CancellationToken, Task>? rejected,
        bool needsUpdate, RequestMode mode, Func<CancellationToken, Task>? checkProvider, string? header,
        Func<CancellationToken, Task<CredentialRequestAuthorization>>? accessToken = null, Action<Guid>? invalidateAccessToken = null)
    {
        if (credential.ConfirmedAddress is null)
            return new(credential, handlers.CreateHandler(ClientName), time, rejected, needsUpdate, mode, checkProvider,
                header, accessToken, invalidateAccessToken);

        var allowed = IPAddress.TryParse(credential.ConfirmedAddress, out var pin) && network.Allows(pin);
        var transport = CreateTransport((endpoint, token) => network.ConnectAsync(credential.Address, pin!, endpoint, token));
        return new(credential, transport, time, rejected, needsUpdate || !allowed, mode, checkProvider,
            header, accessToken, invalidateAccessToken, pinned: true);
    }

    private static HttpClient CreateClient(ServerAccountCredential credential, HttpMessageHandler handler) =>
        new(handler) { BaseAddress = credential.Address, Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes };

    private enum RequestMode { Runtime, Verify, Exchange }

    private sealed class RequestHandler(ServerAccountCredential credential, HttpMessageHandler transport, TimeProvider time,
        Func<CancellationToken, Task>? rejected, bool needsUpdate, RequestMode mode = RequestMode.Runtime,
        Func<CancellationToken, Task>? checkProvider = null, string? header = null,
        Func<CancellationToken, Task<CredentialRequestAuthorization>>? accessToken = null,
        Action<Guid>? invalidateAccessToken = null, bool pinned = false) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _transport = new(transport, disposeHandler: pinned);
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
            if (!CredentialHeaders.IsAllowed(header)
                || credential.Authorization is { } saved && !ValidAuthorization(saved, header))
                throw new AccountProviderException(AccountProviderFailure.Incomplete);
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
                var authorization = credential.Authorization;
                Guid? generation = null;
                for (var redirects = 0; ; redirects++)
                {
                    if (!TryNormalize(address, pinned, out var normalized) || Origin(normalized) != _origin)
                        throw new AccountProviderException(AccountProviderFailure.Incomplete);
                    if (accessToken is not null && generation is null)
                    {
                        try
                        {
                            var exchanged = await accessToken(token);
                            if (!ValidAuthorization(exchanged.Value, header))
                                throw new AccountProviderException(AccountProviderFailure.Incomplete);
                            authorization = exchanged.Value;
                            generation = exchanged.Generation;
                        }
                        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
                        {
                            await RejectAsync(token);
                            throw;
                        }
                        if (checkProvider is not null)
                            await checkProvider(token);
                    }
                    if (Volatile.Read(ref _rejected) != 0 || credential.ExpiresAtUtc <= time.GetUtcNow())
                        throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                    request.RequestUri = normalized;
                    request.Headers.Host = null;
                    CredentialHeaders.Apply(request, header, authorization);
                    request.Version = HttpVersion.Version11;
                    request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

                    var response = await _transport.SendAsync(request, token);
                    try
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            if (generation is { } rejectedGeneration)
                            {
                                // The short-lived token was rejected, not the saved key. Let the next call renew; don't replay this request.
                                invalidateAccessToken?.Invoke(rejectedGeneration);
                                throw new AccountProviderException(AccountProviderFailure.Transient);
                            }
                            await RejectAsync(token);
                            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                        }
                        if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                        {
                            // WebDAV discovery (RFC 6764) redirects PROPFIND, which reads like GET.
                            if (pinned || redirects == 3 || request.Method != HttpMethod.Get && request.Method != HttpMethod.Head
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
            catch (HttpRequestException ex)
            {
                if (ex.GetBaseException() is DestinationBlockedException)
                    throw new DestinationBlockedException("The credential destination is outside the allowed network policy.");
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }

        private async Task RejectAsync(CancellationToken ct)
        {
            if (rejected is not null)
                await rejected(ct);
            Interlocked.Exchange(ref _rejected, 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _transport.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Opens WebSockets for one credential account over the same transport and origin checks as its HTTP client. The upgrade
/// carries no credential; the host writes it into an outbound JSON message only when the provider asks.
/// </summary>
internal sealed class CredentialSocketConnector(ServerAccountCredential credential, string? header, TimeProvider time,
    Func<CancellationToken, Task> rejected, bool needsUpdate, Func<CancellationToken, Task> checkProvider,
    Func<HttpMessageHandler> transport, bool pinned) : ICredentialSocketConnector, IAsyncDisposable
{
    internal const int MaxMessageBytes = 1024 * 1024;
    private const int MaxCredentialPropertyLength = 64;
    private readonly string _origin = CredentialAccountHttp.Origin(credential.Address);
    private int _rejected = needsUpdate ? 1 : 0;
    private int _disposed;

    public async Task<ICredentialSocket> OpenAsync(string relativePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await CheckAsync(ct);
        if (!TryResolve(relativePath, out var address))
            throw new AccountProviderException(AccountProviderFailure.Incomplete);

        // One total deadline covers the upgrade and every message on the socket.
        var deadline = new CancellationTokenSource(CredentialAccountHttp.Timeout, time);
        var socket = new ClientWebSocket();
        socket.Options.HttpVersion = HttpVersion.Version11;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        socket.Options.CollectHttpResponseDetails = true;
        var invoker = new HttpMessageInvoker(transport(), disposeHandler: pinned);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            // The URL can itself be secret, so the upgrade stays out of HTTP telemetry like every account request.
            using (SuppressInstrumentationScope.Begin())
                await socket.ConnectAsync(address, invoker, cancellation.Token);
            return new CredentialSocket(this, socket, invoker, deadline);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            invoker.Dispose();
            deadline.Dispose();
            if (status == HttpStatusCode.Unauthorized && !ct.IsCancellationRequested
                && ex.GetBaseException() is not DestinationBlockedException)
            {
                await RejectAsync(ct);
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            }
            if (status == HttpStatusCode.TooManyRequests && !ct.IsCancellationRequested)
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            if (status is > 0 and < HttpStatusCode.InternalServerError and not HttpStatusCode.SwitchingProtocols
                && !ct.IsCancellationRequested)
                throw new AccountProviderException(AccountProviderFailure.Incomplete);
            throw Map(ex, ct);
        }
        catch
        {
            socket.Dispose();
            invoker.Dispose();
            deadline.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        await checkProvider(ct);
        if (Volatile.Read(ref _rejected) != 0 || credential.ExpiresAtUtc <= time.GetUtcNow())
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
    }

    /// <summary>The bare secret: the Authorization parameter without its scheme, or a custom header's value.</summary>
    internal string ReadSecret() => TryReadSecret() ?? throw new AccountProviderException(AccountProviderFailure.Incomplete);

    internal string? TryReadSecret()
    {
        if (credential.Authorization is not { } value || !CredentialAccountHttp.ValidAuthorization(value, header))
            return null;
        var secret = header is null ? AuthenticationHeaderValue.Parse(value).Parameter : value;
        return string.IsNullOrEmpty(secret) ? null : secret;
    }

    internal static bool IsCredentialProperty(string? name) =>
        name is { Length: > 0 and <= MaxCredentialPropertyLength }
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool IsTransportFailure(Exception ex) =>
        ex is WebSocketException or HttpRequestException or OperationCanceledException or IOException;

    internal static Exception Map(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new OperationCanceledException(ct);
        if (ex.GetBaseException() is DestinationBlockedException)
            return new DestinationBlockedException("The credential destination is outside the allowed network policy.");
        // The host's deadline, a refused connection or a dropped socket: the server is slow or unreachable.
        return new AccountProviderException(AccountProviderFailure.Transient);
    }

    private async Task RejectAsync(CancellationToken ct)
    {
        await rejected(ct);
        Interlocked.Exchange(ref _rejected, 1);
    }

    private bool TryResolve(string relativePath, out Uri address)
    {
        address = null!;
        if (relativePath.Length > 2048 || relativePath.Any(c => char.IsControl(c) || c == '\\')
            || relativePath.StartsWith("//", StringComparison.Ordinal)
            || !Uri.TryCreate(relativePath, UriKind.Relative, out var relative)
            || !Uri.TryCreate(credential.Address, relative, out var target)
            || !CredentialAccountHttp.TryNormalize(target, pinned, out var normalized)
            || CredentialAccountHttp.Origin(normalized) != _origin)
            return false;

        address = new UriBuilder(normalized)
        {
            Scheme = normalized.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Fragment = ""
        }.Uri;
        return true;
    }
}

internal sealed class CredentialSocket(CredentialSocketConnector owner, ClientWebSocket socket, HttpMessageInvoker invoker,
    CancellationTokenSource deadline) : ICredentialSocket
{
    private const int ReceiveChunk = 16 * 1024;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly SemaphoreSlim _receive = new(1, 1);
    // Every received message is checked for the stored secret, including any the server sends before authentication.
    private readonly string? _secret = owner.TryReadSecret();
    private int _disposed;

    public Task SendJsonAsync(JsonElement message, CancellationToken ct) => SendAsync(message, null, ct);

    public Task SendCredentialJsonAsync(JsonElement message, string credentialProperty, CancellationToken ct)
    {
        if (!CredentialSocketConnector.IsCredentialProperty(credentialProperty))
            throw new ArgumentException("The credential property name is not valid.", nameof(credentialProperty));
        if (message.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The message must be a JSON object.", nameof(message));
        if (message.EnumerateObject().Any(property => property.NameEquals(credentialProperty)))
            throw new ArgumentException("The message already contains the credential property.", nameof(message));
        return SendAsync(message, credentialProperty, ct);
    }

    private async Task SendAsync(JsonElement message, string? credentialProperty, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _send.WaitAsync(ct);
        var buffer = new ArrayBufferWriter<byte>(4096);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            // The grant can change, be rejected or expire while the socket is open.
            await owner.CheckAsync(cancellation.Token);
            var secret = credentialProperty is null ? null : owner.ReadSecret();

            using (var writer = new Utf8JsonWriter(buffer))
            {
                if (secret is null)
                {
                    message.WriteTo(writer);
                }
                else
                {
                    writer.WriteStartObject();
                    foreach (var property in message.EnumerateObject())
                        property.WriteTo(writer);
                    writer.WriteString(credentialProperty!, secret);
                    writer.WriteEndObject();
                }
            }
            if (buffer.WrittenCount > CredentialSocketConnector.MaxMessageBytes)
                throw new AccountProviderException(AccountProviderFailure.Incomplete);

            using (SuppressInstrumentationScope.Begin())
                await socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, endOfMessage: true, cancellation.Token);
        }
        catch (Exception ex) when (CredentialSocketConnector.IsTransportFailure(ex))
        {
            socket.Abort();
            throw CredentialSocketConnector.Map(ex, ct);
        }
        finally
        {
            // Clear the written bytes, which can include the credential.
            buffer.Clear();
            _send.Release();
        }
    }

    public async Task<JsonElement?> ReceiveJsonAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _receive.WaitAsync(ct);
        var buffer = new ArrayBufferWriter<byte>(ReceiveChunk);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            while (true)
            {
                // Read at most one byte past the cap, so an oversized message is refused without buffering it.
                var room = CredentialSocketConnector.MaxMessageBytes + 1 - buffer.WrittenCount;
                var memory = buffer.GetMemory(Math.Min(ReceiveChunk, room));
                memory = memory[..Math.Min(memory.Length, room)];
                ValueWebSocketReceiveResult result;
                using (SuppressInstrumentationScope.Begin())
                    result = await socket.ReceiveAsync(memory, cancellation.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                if (result.MessageType != WebSocketMessageType.Text)
                    throw Refuse();
                buffer.Advance(result.Count);
                if (buffer.WrittenCount > CredentialSocketConnector.MaxMessageBytes)
                    throw Refuse();
                if (result.EndOfMessage)
                    break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(buffer.WrittenMemory);
            }
            catch (JsonException)
            {
                throw Refuse();
            }
            using (document)
            {
                if (_secret is { } secret && Echoes(buffer.WrittenSpan, document.RootElement, secret))
                    throw Refuse();
                return document.RootElement.Clone();
            }
        }
        catch (Exception ex) when (CredentialSocketConnector.IsTransportFailure(ex))
        {
            socket.Abort();
            throw CredentialSocketConnector.Map(ex, ct);
        }
        finally
        {
            buffer.Clear();
            _receive.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            socket.Dispose();
            invoker.Dispose();
            deadline.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    private AccountProviderException Refuse()
    {
        socket.Abort();
        return new AccountProviderException(AccountProviderFailure.Incomplete);
    }

    // A message that repeats the credential, raw or through JSON escapes, is refused so the provider never reads it.
    private static bool Echoes(ReadOnlySpan<byte> raw, JsonElement root, string secret)
    {
        if (raw.IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0)
            return true;

        var pending = new Stack<JsonElement>();
        pending.Push(root);
        while (pending.TryPop(out var element))
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String when element.GetString()!.Contains(secret, StringComparison.Ordinal):
                    return true;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        pending.Push(item);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name.Contains(secret, StringComparison.Ordinal))
                            return true;
                        pending.Push(property.Value);
                    }
                    break;
            }
        }
        return false;
    }
}
