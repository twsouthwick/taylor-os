using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>
/// Internal feeds configured under <c>News:InternalFeeds</c>, with News's real network handler. The internal feed is
/// on <c>localhost</c>, so any request that isn't routed to its pinned LAN endpoint goes to the public transport,
/// which resolves loopback and blocks it without a network. Only <see cref="IInternalFeedDialer"/> is replaced.
/// </summary>
[Trait("Category", "Unit")]
public sealed class NewsInternalFeedTests
{
    private const string InternalUrl = "http://localhost:8080/rss";
    private static readonly IPEndPoint Pinned = new(IPAddress.Parse("192.168.10.20"), 8080);

    [Fact]
    public async Task AConfiguredInternalFeedIsDialedOnlyAtItsPinnedLanEndpoint()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var dialer = new RecordingDialer($"200 OK\r\nContent-Length: {Encoding.UTF8.GetByteCount(NewsSourceTestHost.RssFixture)}\r\n\r\n{NewsSourceTestHost.RssFixture}");
        await using var test = Host(owner, dialer);
        var (user, _) = await test.OpenAsync(id: owner);

        // Act
        var rows = (await PreviewAsync(user, InternalUrl)).Rows;

        // Assert
        Assert.Equal(ImportDisposition.New, Assert.Single(rows).Disposition);
        Assert.Equal(Pinned, Assert.Single(dialer.Dials));
        var request = Assert.Single(dialer.Requests);
        Assert.StartsWith("GET /rss HTTP/1.1\r\n", request);
        Assert.Contains("Host: localhost:8080\r\n", request);
    }

    [Fact]
    public async Task TheInternalRouteIsNotUsedForAnotherOwner()
    {
        // Arrange
        var dialer = new RecordingDialer("500 Unexpected\r\nContent-Length: 0\r\n\r\n");
        await using var test = Host(Guid.NewGuid(), dialer);
        var (other, _) = await test.OpenAsync();

        // Act
        var row = Assert.Single((await PreviewAsync(other, InternalUrl)).Rows);

        // Assert
        Assert.Equal(ImportDisposition.Rejected, row.Disposition);
        Assert.Contains("Destination blocked", row.Reason);
        Assert.Empty(dialer.Dials);
    }

    [Theory]
    [InlineData("http://localhost:8080/other")]
    [InlineData("http://localhost:9090/rss")]
    public async Task TheInternalRouteIsNotUsedForTheOwnersOtherFeeds(string url)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var dialer = new RecordingDialer("500 Unexpected\r\nContent-Length: 0\r\n\r\n");
        await using var test = Host(owner, dialer);
        var (user, _) = await test.OpenAsync(id: owner);

        // Act
        var row = Assert.Single((await PreviewAsync(user, url)).Rows);

        // Assert
        Assert.Equal(ImportDisposition.Rejected, row.Disposition);
        Assert.Contains("Destination blocked", row.Reason);
        Assert.Empty(dialer.Dials);
    }

    [Fact]
    public async Task TheInternalRouteIsNotUsedForAFetchThatIsntForAFeed()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var dialer = new RecordingDialer("500 Unexpected\r\nContent-Length: 0\r\n\r\n");
        await using var test = Host(owner, dialer, tayOs => tayOs.AddFeedSourceHelper<PageHelper>());
        var (user, _) = await test.OpenAsync(id: owner);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => user.News.SourceHelpers.ResolveAsync("page", "x", default));

        // Assert
        Assert.Contains("Destination blocked", error.Message);
        Assert.Empty(dialer.Dials);
    }

    [Fact]
    public async Task AnInternalFeedThatRedirectsIsRejectedWithoutAPublicFallback()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var dialer = new RecordingDialer("302 Found\r\nLocation: /other\r\nContent-Length: 0\r\n\r\n");
        await using var test = Host(owner, dialer);
        var (user, _) = await test.OpenAsync(id: owner);

        // Act
        var row = Assert.Single((await PreviewAsync(user, InternalUrl)).Rows);

        // Assert
        Assert.Equal(ImportDisposition.Rejected, row.Disposition);
        Assert.Contains("cannot redirect", row.Reason);
        Assert.Equal(Pinned, Assert.Single(dialer.Dials));
        Assert.StartsWith("GET /rss HTTP/1.1\r\n", Assert.Single(dialer.Requests));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("8.8.8.8")]
    [InlineData("::ffff:10.1.2.3")]
    public async Task InternalFeedsRejectAddressesOutsideThePrivateLanRanges(string address)
    {
        // Arrange
        await using var test = new NewsSourceTestHost((Func<HttpRequestMessage, HttpResponseMessage>?)null,
            tayOs => Configure(tayOs, Guid.NewGuid(), address), realTransport: true);

        // Act
        var error = await Record.ExceptionAsync(() => test.Host.Services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(default));

        // Assert
        Assert.Contains("News:InternalFeeds requires", Assert.IsType<OptionsValidationException>(error).Message);
    }

    private static NewsSourceTestHost Host(Guid owner, RecordingDialer dialer, Action<ITayOsBuilder>? configure = null) =>
        new((Func<HttpRequestMessage, HttpResponseMessage>?)null, tayOs =>
        {
            Configure(tayOs, owner, Pinned.Address.ToString());
            tayOs.Builder.Services.AddSingleton<IInternalFeedDialer>(dialer);
            configure?.Invoke(tayOs);
        }, realTransport: true);

    private static void Configure(ITayOsBuilder tayOs, Guid owner, string address)
    {
        var configuration = tayOs.Builder.Configuration;
        configuration["News:InternalFeeds:0:OwnerId"] = owner.ToString();
        configuration["News:InternalFeeds:0:Url"] = InternalUrl;
        configuration["News:InternalFeeds:0:Address"] = address;
    }

    private static async Task<NewsImportPreview> PreviewAsync(TayOsTestHost.OpenedUser user, string url)
    {
        using var file = new MemoryStream(Encoding.UTF8.GetBytes($"""<opml version="2.0"><body><outline xmlUrl="{url}"/></body></opml>"""));
        return await user.News.Subscriptions.PreviewAsync(file);
    }

    /// <summary>Answers each dial with one scripted HTTP/1.1 response and records what was written to it.</summary>
    private sealed class RecordingDialer(string response) : IInternalFeedDialer
    {
        private readonly ConcurrentQueue<IPEndPoint> _dials = new();
        private readonly ConcurrentQueue<string> _requests = new();

        public IReadOnlyCollection<IPEndPoint> Dials => _dials;

        public IReadOnlyCollection<string> Requests => _requests;

        public ValueTask<Stream> DialAsync(IPEndPoint pinned, CancellationToken ct)
        {
            _dials.Enqueue(pinned);
            return new(new WireStream(response, _requests));
        }
    }

    private sealed class WireStream(string response, ConcurrentQueue<string> requests)
        : MemoryStream(Encoding.UTF8.GetBytes($"HTTP/1.1 {response}"), writable: false)
    {
        public override bool CanSeek => false;
        public override bool CanWrite => true;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            requests.Enqueue(Encoding.ASCII.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A source helper that reads the internal feed's URL as a page, without a feed owner's route.</summary>
    private sealed class PageHelper : IFeedSourceHelper
    {
        public string Id => "page";
        public string Title => "Page";
        public string Prompt => "Page";
        public string? Placeholder => null;

        public async Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct)
        {
            await pages.ReadAsync(new Uri(InternalUrl), ct);
            return FeedSourceResolution.Found();
        }
    }
}
