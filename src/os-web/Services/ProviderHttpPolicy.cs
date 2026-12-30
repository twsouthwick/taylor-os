using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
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

    internal ServerAccountCredential? Normalize(ServerAccountCredential credential)
    {
        var address = credential.Address;
        if (address.IsAbsoluteUri && address.Scheme == "webcal")
            address = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps }.Uri;
        if (!TryNormalize(address, network.Enabled, out var normalized)
            || IPAddress.TryParse(normalized.IdnHost, out var literal) && !PublicDestinationPolicy.IsPublic(literal)
                && !network.Allows(literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal)
            || credential.Authorization is { } value && !AuthenticationHeaderValue.TryParse(value, out _))
            return null;
        return credential with { Address = normalized, ConfirmedAddress = null };
    }

    private static bool TryNormalize(Uri address, bool allowPrivate, out Uri normalized)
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
        bool needsUpdate = false, Func<CancellationToken, Task>? checkProvider = null) =>
        CreateClient(credential, CreateHandler(credential, rejected, needsUpdate, false, checkProvider));

    public async Task<ProviderAccount?> VerifyAsync(ICredentialAccountProvider provider, ServerAccountCredential credential,
        ConnectedAccountAccess access, CancellationToken ct, Func<CancellationToken, Task>? checkProvider = null)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var handler = CreateHandler(credential, null, false, true, checkProvider);
        using var client = CreateClient(credential, handler);
        var profile = await provider.VerifyAsync(client, access, cancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        return handler.Verified ? profile : null;
    }

    private RequestHandler CreateHandler(ServerAccountCredential credential, Func<CancellationToken, Task>? rejected,
        bool needsUpdate, bool verifying, Func<CancellationToken, Task>? checkProvider)
    {
        if (credential.ConfirmedAddress is null)
            return new(credential, handlers.CreateHandler(ClientName), time, rejected, needsUpdate, verifying, checkProvider);

        var allowed = IPAddress.TryParse(credential.ConfirmedAddress, out var pin) && network.Allows(pin);
        var transport = CreateTransport((endpoint, token) => network.ConnectAsync(credential.Address, pin!, endpoint, token));
        return new(credential, transport, time, rejected, needsUpdate || !allowed, verifying, checkProvider, pinned: true);
    }

    private static HttpClient CreateClient(ServerAccountCredential credential, HttpMessageHandler handler) =>
        new(handler) { BaseAddress = credential.Address, Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes };

    private sealed class RequestHandler(ServerAccountCredential credential, HttpMessageHandler transport, TimeProvider time,
        Func<CancellationToken, Task>? rejected, bool needsUpdate, bool verifying,
        Func<CancellationToken, Task>? checkProvider, bool pinned = false) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _transport = new(transport, disposeHandler: pinned);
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
                    if (!TryNormalize(address, pinned, out var normalized)
                        || normalized.GetLeftPart(UriPartial.Authority) != _origin)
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
