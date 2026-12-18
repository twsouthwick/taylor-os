using System.Net;
using System.Net.Sockets;

namespace TayOs.Services;

/// <summary>Thrown when an outbound request would reach a destination that is not public.</summary>
public sealed class DestinationBlockedException(string message) : IOException(message);

/// <summary>
/// The outbound destination rules shared by the News fetcher and the publisher sign-in browser worker:
/// resolve, check and dial the same public address, and never let the socket resolve the name again.
/// </summary>
public static class PublicDestinationPolicy
{
    public const string BlockedHostname = "Destination blocked: the hostname resolves to a non-public address.";

    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint destination,
        Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(destination.Host, out var literal)
            ? [literal]
            : await resolve(destination.Host, ct);
        if (addresses.Any(address => !IsPublic(address)))
        {
            throw new DestinationBlockedException(BlockedHostname);
        }

        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            try
            {
                return await dial(new IPEndPoint(address, destination.Port), ct);
            }
            catch (SocketException ex)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    public static ValueTask<Stream> ConnectAsync(DnsEndPoint destination, CancellationToken ct) =>
        ConnectAsync(destination, (host, token) => new(Dns.GetHostAddressesAsync(host, token)), DialAsync, ct);

    public static async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out var length);
        var (a, b, c, d) = (bytes[0], bytes[1], bytes[2], bytes[3]);
        if (length == 4)
        {
            return a is not (0 or 10 or 127 or >= 224)
                && !(a == 100 && b is >= 64 and <= 127)
                && !(a == 169 && b == 254)
                && !(a == 172 && b is >= 16 and <= 31)
                && !(a == 192 && (b == 168 || (b == 0 && c is 0 or 2) || (b == 88 && c == 99)))
                && !(a == 198 && (b is 18 or 19 || (b == 51 && c == 100)))
                && !(a == 203 && b == 0 && c == 113)
                && (a, b, c, d) != (168, 63, 129, 16); // Azure platform virtual address
        }

        // Global unicast only; exclude protocol assignments, transition and documentation ranges.
        return address.ScopeId == 0 && (a & 0xE0) == 0x20
            && !(a == 0x20 && b == 0x01 && (c < 2 || (c == 0x0d && d == 0xb8)))
            && !(a == 0x20 && b == 0x02)
            && !(a == 0x3f && b == 0xff && c < 0x10);
    }

    /// <summary>
    /// Checks an absolute URL against the request rules: HTTP(S) only, no user information, a valid host,
    /// no literal non-public address and at most 2,048 characters once normalized.
    /// </summary>
    public static bool TryNormalize(Uri uri, bool requireHttps, out Uri normalized)
    {
        normalized = uri;
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || (requireHttps && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0 || uri.Port == 0 || uri.UserInfo.Length != 0
            || (IPAddress.TryParse(uri.IdnHost, out var ip) && !IsPublic(ip)))
        {
            return false;
        }
        var host = uri.IdnHost.TrimEnd('.');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            return false;
        }
        normalized = new UriBuilder(uri) { Host = host, Fragment = "" }.Uri;
        return normalized.AbsoluteUri.Length <= 2048;
    }

    /// <summary>The exact <c>scheme://host[:port]</c> origin of an HTTPS URL, or null.</summary>
    public static string? HttpsOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            && uri.Host.Length != 0 ? uri.GetLeftPart(UriPartial.Authority) : null;
}
