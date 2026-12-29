using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsSourceHelperTests
{
    [Fact]
    public void HelpersAreListedInRegistrationOrderAndTheFirstOfAnIdIsKept()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddFeedSourceHelper<SecondHelper>().AddFeedSourceHelper<FirstHelper>()
            .AddFeedSourceHelper<SecondHelper>().AddFeedSourceHelper<DuplicateOfFirst>();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();

        var registered = scope.ServiceProvider.GetServices<IFeedSourceHelper>().ToArray();
        Assert.Equal([typeof(SecondHelper), typeof(FirstHelper), typeof(DuplicateOfFirst)], registered.Select(helper => helper.GetType()));
        Assert.Equal([typeof(SecondHelper), typeof(FirstHelper)], registered.InDisplayOrder().Select(helper => helper.GetType()));

        var view = Assert.Single(Create(new FirstHelper()).Helpers);
        Assert.Equal(new NewsSourceHelperView("first", "First site", "Name", "e.g. dotnet"), view);
    }

    [Fact]
    public async Task CandidatesAreNormalizedDeduplicatedAndBlockedAddressesAreNotReflected()
    {
        var helper = new FakeHelper((_, _, _) => Task.FromResult(FeedSourceResolution.Found(
            new(new Uri("https://Feeds.Example./a.xml#top"), "Releases"),
            new(new Uri("https://feeds.example/a.xml"), "Duplicate"),
            new(new Uri("https://feeds.example/b.xml"), " "),
            new(new Uri("http://127.0.0.1/internal.xml"), "Internal"),
            new(new Uri("https://user:secret@feeds.example/c.xml"), "With credentials"))));

        var candidates = await Create(helper).ResolveAsync("fake", "  name  ", default);

        Assert.Equal("name", helper.Inputs.Single());
        Assert.Equal(
        [
            new("Releases", "https://feeds.example/a.xml"),
            new("Fake site", "https://feeds.example/b.xml"),
            new("Internal", null, "Destination blocked: the address is not public."),
            new("With credentials", null, "Feed URLs cannot contain user information."),
        ], candidates);
    }

    [Fact]
    public async Task FailuresAndEmptyResultsBecomeActionableMessages()
    {
        var failed = Create(new FakeHelper((_, _, _) => Task.FromResult(FeedSourceResolution.Failed("Enter a channel handle such as @news."))));
        Assert.Equal("Enter a channel handle such as @news.",
            (await Assert.ThrowsAsync<FeedInputException>(() => failed.ResolveAsync("fake", "x", default))).Message);

        var empty = Create(new FakeHelper((_, _, _) => Task.FromResult(FeedSourceResolution.Found())));
        Assert.Contains("No feed was found with Fake site",
            (await Assert.ThrowsAsync<FeedInputException>(() => empty.ResolveAsync("fake", "x", default))).Message);

        var broken = Create(new FakeHelper((_, _, _) => throw new InvalidOperationException("internal detail")));
        var error = await Assert.ThrowsAsync<FeedInputException>(() => broken.ResolveAsync("fake", "x", default));
        Assert.Equal("Fake site couldn't look that up. Check what you entered and try again.", error.Message);

        await Assert.ThrowsAsync<FeedInputException>(() => empty.ResolveAsync("missing", "x", default));
        await Assert.ThrowsAsync<FeedInputException>(() => empty.ResolveAsync("fake", "   ", default));
        await Assert.ThrowsAsync<FeedInputException>(() => empty.ResolveAsync("fake", new string('a', 2049), default));
    }

    [Fact]
    public async Task HelpersReadPagesThroughThePolicyCheckedFetch()
    {
        var requests = new List<Uri>();
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            requests.Add(url);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.Latin1.GetBytes("<meta itemprop=\"channelId\" content=\"Café\">"))
                {
                    Headers = { ContentType = new("text/html") { CharSet = "iso-8859-1" } },
                },
            };
        });
        var helper = new FakeHelper(async (input, pages, ct) =>
        {
            var page = await pages.ReadAsync(new Uri($"https://site.example/{input}"), ct);
            var id = page.Text.Split("content=\"")[1].Split('"')[0];
            return FeedSourceResolution.Found(new FeedSourceCandidate(new Uri($"https://site.example/feeds?id={id}"), id));
        });

        var candidate = Assert.Single(await Create(helper, fetcher).ResolveAsync("fake", "channel", default));
        Assert.Equal("Café", candidate.Label);
        Assert.Equal([new Uri("https://site.example/channel")], requests);

        var blocked = Create(new FakeHelper(async (_, pages, ct) =>
        {
            await pages.ReadAsync(new Uri("http://10.0.0.5/admin"), ct);
            return FeedSourceResolution.Found();
        }), fetcher);
        var error = await Assert.ThrowsAsync<FeedInputException>(() => blocked.ResolveAsync("fake", "x", default));
        Assert.Equal("Destination blocked: the address is not public.", error.Message);
        Assert.Single(requests);
    }

    [Fact]
    public async Task PageReadsHonorAByteOrderMarkWithoutACharset()
    {
        var body = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("<p>Café</p>")).ToArray();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body) { Headers = { ContentType = new("text/html") } },
        });
        string? text = null;
        var helper = new FakeHelper(async (_, pages, ct) =>
        {
            text = (await pages.ReadAsync(new Uri("https://site.example/page"), ct)).Text;
            return FeedSourceResolution.Failed("Read only.");
        });

        await Assert.ThrowsAsync<FeedInputException>(() => Create(helper, fetcher).ResolveAsync("fake", "x", default));
        Assert.Equal("<p>Café</p>", text);
    }

    [Fact]
    public async Task ProviderHelperIsDiscoverableButNeverInvokedWhileDisabled()
    {
        var user = TestUsers.Features(Guid.NewGuid());
        var provider = new IntegrationProvider("synthetic", "Synthetic feed provider");
        await user.Providers.SetEnabledAsync(provider.Id, false, default);
        var helper = new FakeHelper((_, _, _) => throw new InvalidOperationException("Provider helper must not run."))
            { Provider = provider };
        var helpers = Create(helper, user: user);

        Assert.Equal(helper.Id, Assert.Single(helpers.Helpers).Id);
        var denied = await Assert.ThrowsAsync<FeedInputException>(() => helpers.ResolveAsync(helper.Id, "Feed query", default));
        Assert.Contains("Synthetic feed provider isn't available.", denied.Message, StringComparison.Ordinal);
        Assert.Contains("Settings under Connections", denied.Message, StringComparison.Ordinal);
        Assert.Empty(helper.Inputs);
    }

    private static NewsSourceHelpers Create(IFeedSourceHelper helper, PublicHttpFetcher? fetcher = null, ITayOsUser? user = null) =>
        new([helper], fetcher!, null!, null!, NullLogger<NewsSourceHelpers>.Instance, user ?? TestUsers.Features(Guid.NewGuid()));

    private sealed class FakeHelper(Func<string, IFeedSourcePageReader, CancellationToken, Task<FeedSourceResolution>> resolve)
        : IFeedSourceHelper
    {
        public List<string> Inputs { get; } = [];
        public IntegrationProvider? Provider { get; init; }
        public string Id => "fake";
        public string Title => "Fake site";
        public string Prompt => "Name";
        public string? Placeholder => null;

        public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct)
        {
            Inputs.Add(input);
            return resolve(input, pages, ct);
        }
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
