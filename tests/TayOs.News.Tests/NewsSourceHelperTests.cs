using System.Net;
using System.Text;
using NSubstitute;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>Feed source helpers, used through <c>user.News.SourceHelpers</c> with helpers registered on the host.</summary>
[Trait("Category", "Unit")]
public sealed class NewsSourceHelperTests
{
    [Fact]
    public async Task HelpersAreListedInRegistrationOrderAndTheFirstOfAnIdIsKept()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(configure: tayOs => tayOs.AddFeedSourceHelper<SecondHelper>()
            .AddFeedSourceHelper<FirstHelper>().AddFeedSourceHelper<SecondHelper>().AddFeedSourceHelper<DuplicateOfFirst>(),
            rss: false);
        var (user, _) = await test.OpenAsync();

        // Act
        var helpers = user.News.SourceHelpers.Helpers;

        // Assert
        Assert.Equal(
        [
            new NewsSourceHelperView("second", "First site", "Name", "e.g. dotnet"),
            new NewsSourceHelperView("first", "First site", "Name", "e.g. dotnet"),
        ], helpers);
    }

    [Fact]
    public async Task CandidatesAreNormalizedDeduplicatedAndBlockedAddressesAreNotReflected()
    {
        // Arrange
        var script = new HelperScript((_, _, _) => Task.FromResult(FeedSourceResolution.Found(
            new(new Uri("https://Feeds.Example./a.xml#top"), "Releases"),
            new(new Uri("https://feeds.example/a.xml"), "Duplicate"),
            new(new Uri("https://feeds.example/b.xml"), " "),
            new(new Uri("http://127.0.0.1/internal.xml"), "Internal"),
            new(new Uri("https://user:secret@feeds.example/c.xml"), "With credentials"))));
        await using var test = Host(script);
        var (user, _) = await test.OpenAsync();

        // Act
        var candidates = await user.News.SourceHelpers.ResolveAsync("fake", "  name  ", default);

        // Assert
        Assert.Equal("name", script.Inputs.Single());
        Assert.Equal(
        [
            new("Releases", "https://feeds.example/a.xml"),
            new("Fake site", "https://feeds.example/b.xml"),
            new("Internal", null, "Destination blocked: the address is not public."),
            new("With credentials", null, "Feed URLs cannot contain user information."),
        ], candidates);
        Assert.Empty(test.Http.Requests);
    }

    [Theory]
    [InlineData("failed", "fake", "x", "Enter a channel handle such as @news.")]
    [InlineData("empty", "fake", "x", "No feed was found with Fake site")]
    [InlineData("broken", "fake", "x", "Fake site couldn't look that up. Check what you entered and try again.")]
    [InlineData("empty", "missing", "x", "This source helper isn't available. Choose another one.")]
    [InlineData("empty", "fake", "   ", "Enter what Fake site should look up, up to 2,048 characters.")]
    [InlineData("empty", "fake", null, "Enter what Fake site should look up, up to 2,048 characters.")]
    public async Task FailuresAndEmptyResultsBecomeActionableMessages(string outcome, string helperId, string? input, string message)
    {
        // Arrange
        await using var test = Host(new HelperScript((_, _, _) => outcome switch
        {
            "failed" => Task.FromResult(FeedSourceResolution.Failed("Enter a channel handle such as @news.")),
            "broken" => throw new InvalidOperationException("internal detail"),
            _ => Task.FromResult(FeedSourceResolution.Found())
        }));
        var (user, _) = await test.OpenAsync();

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(
            () => user.News.SourceHelpers.ResolveAsync(helperId, input ?? new string('a', 2049), default));

        // Assert
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("internal detail", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpersReadPagesThroughThePolicyCheckedFetch()
    {
        // Arrange
        await using var test = Host(new HelperScript(async (input, pages, ct) =>
        {
            var page = await pages.ReadAsync(new Uri($"https://site.example/{input}"), ct);
            var id = page.Text.Split("content=\"")[1].Split('"')[0];
            return FeedSourceResolution.Found(new FeedSourceCandidate(new Uri($"https://site.example/feeds?id={id}"), id));
        }), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.Latin1.GetBytes("<meta itemprop=\"channelId\" content=\"Café\">"))
            {
                Headers = { ContentType = new("text/html") { CharSet = "iso-8859-1" } },
            },
        });
        var (user, _) = await test.OpenAsync();

        // Act
        var candidates = await user.News.SourceHelpers.ResolveAsync("fake", "channel", default);

        // Assert
        Assert.Equal("Café", Assert.Single(candidates).Label);
        Assert.Equal(["https://site.example/channel"], Pages(test));
    }

    [Fact]
    public async Task AHelperCannotReadAPageAtABlockedAddress()
    {
        // Arrange
        await using var test = Host(new HelperScript(async (_, pages, ct) =>
        {
            await pages.ReadAsync(new Uri("http://10.0.0.5/admin"), ct);
            return FeedSourceResolution.Found();
        }));
        var (user, _) = await test.OpenAsync();

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => user.News.SourceHelpers.ResolveAsync("fake", "x", default));

        // Assert
        Assert.Equal("Destination blocked: the address is not public.", error.Message);
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task PageReadsHonorAByteOrderMarkWithoutACharset()
    {
        // Arrange
        string? text = null;
        var body = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("<p>Café</p>")).ToArray();
        await using var test = Host(new HelperScript(async (_, pages, ct) =>
        {
            text = (await pages.ReadAsync(new Uri("https://site.example/page"), ct)).Text;
            return FeedSourceResolution.Failed("Read only.");
        }), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body) { Headers = { ContentType = new("text/html") } },
        });
        var (user, _) = await test.OpenAsync();

        // Act
        await Assert.ThrowsAsync<FeedInputException>(() => user.News.SourceHelpers.ResolveAsync("fake", "x", default));

        // Assert
        Assert.Equal("<p>Café</p>", text);
    }

    [Fact]
    public async Task ProviderHelperIsDiscoverableButNeverInvokedWhileDisabled()
    {
        // Arrange
        var provider = new IntegrationProvider("synthetic", "Synthetic feed provider");
        var script = new HelperScript((_, _, _) => throw new InvalidOperationException("Provider helper must not run."))
        {
            Provider = provider
        };
        await using var test = Host(script);
        test.Providers.IsEnabledAsync(provider.Id, Arg.Any<CancellationToken>()).Returns(false);
        var (user, _) = await test.OpenAsync();

        // Act
        var denied = await Assert.ThrowsAsync<FeedInputException>(() => user.News.SourceHelpers.ResolveAsync("fake", "Feed query", default));

        // Assert
        Assert.Equal("fake", Assert.Single(user.News.SourceHelpers.Helpers).Id);
        Assert.Contains("Synthetic feed provider isn't available.", denied.Message, StringComparison.Ordinal);
        Assert.Contains("setup in Connections", denied.Message, StringComparison.Ordinal);
        Assert.Empty(script.Inputs);
    }

    private static NewsSourceTestHost Host(HelperScript script, Func<HttpRequestMessage, HttpResponseMessage>? respond = null) =>
        new(respond ?? (_ => throw new InvalidOperationException("Unexpected request.")), tayOs =>
        {
            tayOs.Builder.Services.AddSingleton(script);
            tayOs.AddFeedSourceHelper<FakeHelper>();
        }, rss: false);

    private static string[] Pages(NewsSourceTestHost test) => [.. test.Http.Requests
        .Where(request => request.RequestUri!.AbsolutePath != "/robots.txt")
        .Select(request => request.RequestUri!.AbsoluteUri)];

    private sealed class HelperScript(Func<string, IFeedSourcePageReader, CancellationToken, Task<FeedSourceResolution>> resolve)
    {
        public List<string> Inputs { get; } = [];
        public IntegrationProvider? Provider { get; init; }

        public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct)
        {
            Inputs.Add(input);
            return resolve(input, pages, ct);
        }
    }

    private sealed class FakeHelper(HelperScript script) : IFeedSourceHelper
    {
        public IntegrationProvider? Provider => script.Provider;
        public string Id => "fake";
        public string Title => "Fake site";
        public string Prompt => "Name";
        public string? Placeholder => null;

        public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
            script.ResolveAsync(input, pages, ct);
    }

    private class FirstHelper : IFeedSourceHelper
    {
        public virtual string Id => "first";
        public string Title => "First site";
        public string Prompt => "Name";
        public string? Placeholder => "e.g. dotnet";

        public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
            Task.FromResult(FeedSourceResolution.Found());
    }

    private sealed class DuplicateOfFirst : FirstHelper;

    private sealed class SecondHelper : FirstHelper
    {
        public override string Id => "second";
    }
}
