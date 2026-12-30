using System.Net;
using System.Net.Sockets;
using TayOs.Feeds;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Core.Tests;

/// <summary>The outbound rules News's fetcher enforces: public addresses only, checked on the address that's dialed.</summary>
[Trait("Category", "Unit")]
public sealed class PublicDestinationPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.31.0.1")]
    [InlineData("192.168.10.1")]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("100.100.100.200")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("::")]
    public void NonPublicAddressesAreRejected(string ip)
    {
        // Arrange
        var address = IPAddress.Parse(ip);

        // Act
        var isPublic = PublicDestinationPolicy.IsPublic(address);

        // Assert
        Assert.False(isPublic);
    }

    [Fact]
    public async Task ConnectDialsTheCheckedAddressRatherThanTheHost()
    {
        // Arrange
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();

        // Act
        await PublicDestinationPolicy.ConnectAsync(new DnsEndPoint("feed.example", 443),
            (_, _) => new([IPAddress.Parse("8.8.8.8")]), (endpoint, _) => Dial(dials, endpoint, stream), default);

        // Assert
        Assert.Equal(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 443), Assert.Single(dials));
    }

    [Fact]
    public async Task AHostThatAlsoResolvesToANonPublicAddressIsBlockedBeforeAnyDial()
    {
        // Arrange
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();

        // Act
        var blocked = await Assert.ThrowsAsync<DestinationBlockedException>(async () => await PublicDestinationPolicy.ConnectAsync(
            new DnsEndPoint("feed.example", 443), (_, _) => new([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("169.254.169.254")]),
            (endpoint, _) => Dial(dials, endpoint, stream), default));

        // Assert
        Assert.StartsWith("Destination blocked", blocked.Message, StringComparison.Ordinal);
        Assert.Empty(dials);
    }

    [Fact]
    public async Task ConnectTriesEachCheckedAddressInTurn()
    {
        // Arrange
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();
        IPAddress[] addresses = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4")];

        // Act
        var connected = await PublicDestinationPolicy.ConnectAsync(new DnsEndPoint("feed.example", 443), (_, _) => new(addresses),
            (endpoint, _) => dials.Count == 0
                ? RefuseAfterRecording(dials, endpoint)
                : Dial(dials, endpoint, stream), default);

        // Assert
        Assert.Same(stream, connected);
        Assert.Equal([new IPEndPoint(addresses[0], 443), new IPEndPoint(addresses[1], 443)], dials);
    }

    [Fact]
    public async Task ALiteralAddressIsDialedWithoutResolving()
    {
        // Arrange
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();

        // Act
        await PublicDestinationPolicy.ConnectAsync(new DnsEndPoint("1.1.1.1", 80),
            (_, _) => throw new InvalidOperationException("Literal addresses must not be resolved."),
            (endpoint, _) => Dial(dials, endpoint, stream), default);

        // Assert
        Assert.Equal([new IPEndPoint(IPAddress.Parse("1.1.1.1"), 80)], dials);
    }

    [Fact]
    public async Task AConnectionThatNoAddressAcceptsFails()
    {
        // Arrange
        IPAddress[] addresses = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4")];

        // Act
        var failure = await Record.ExceptionAsync(async () => await PublicDestinationPolicy.ConnectAsync(
            new DnsEndPoint("feed.example", 443), (_, _) => new(addresses),
            (_, _) => throw new SocketException((int)SocketError.ConnectionRefused), default));

        // Assert
        Assert.IsType<SocketException>(failure);
    }

    [Theory]
    [InlineData("file:///fixture", "valid HTTP")]
    [InlineData("http://[", "valid HTTP")]
    [InlineData("http://./", "valid HTTP")]
    [InlineData("http://127.1/", "blocked")]
    [InlineData("http://0x7f000001/", "blocked")]
    [InlineData("http://[::ffff:127.0.0.1]/", "blocked")]
    [InlineData("https://fixture@feeds.example/", "user information")]
    public void AFeedAddressSaysWhyItIsRejected(string url, string reason)
    {
        // Arrange
        var input = url;

        // Act
        var error = Assert.Throws<FeedInputException>(() => FeedAddress.Parse(input));

        // Assert
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://www.youtube.com/feeds/videos.xml?channel_id=UC1", true)]
    [InlineData("https://WWW.YouTube.com/feeds/videos.xml?playlist_id=PL1", true)]
    [InlineData("https://www.youtube.com/feeds/videos.xml/extra", false)]
    [InlineData("https://www.youtube.com/feeds/videos.xmlx", false)]
    [InlineData("http://www.youtube.com/feeds/videos.xml", false)]
    [InlineData("https://www.youtube.com:8443/feeds/videos.xml", false)]
    [InlineData("https://youtube.com/feeds/videos.xml", false)]
    [InlineData("https://www.youtube.com.evil.example/feeds/videos.xml", false)]
    [InlineData("https://user@www.youtube.com/feeds/videos.xml", false)]
    public void AnExactPathRobotsExemptionMatchesOnlyThatPathOnItsOrigin(string url, bool matches)
    {
        // Arrange
        var exemption = new FeedRobotsExemption(new Uri("https://www.youtube.com/feeds/videos.xml"));

        // Act
        var matched = exemption.Matches(new Uri(url));

        // Assert
        Assert.Equal(matches, matched);
    }

    [Theory]
    [InlineData("http://feeds.example/feeds/")]
    [InlineData("https://feeds.example/")]
    [InlineData("https://feeds.example/feeds?x=1")]
    [InlineData("https://user@feeds.example/feeds/")]
    public void RobotsExemptionsNeedAnHttpsPathPrefix(string prefix)
    {
        // Arrange
        var uri = new Uri(prefix);

        // Act
        var error = Record.Exception(() => new FeedRobotsExemption(uri));

        // Assert
        Assert.IsType<ArgumentException>(error);
    }

    private static ValueTask<Stream> Dial(List<IPEndPoint> dials, IPEndPoint endpoint, Stream stream)
    {
        dials.Add(endpoint);
        return new(stream);
    }

    private static ValueTask<Stream> RefuseAfterRecording(List<IPEndPoint> dials, IPEndPoint endpoint)
    {
        dials.Add(endpoint);
        throw new SocketException((int)SocketError.ConnectionRefused);
    }
}
