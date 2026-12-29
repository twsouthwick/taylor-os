using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class WsdotPassConditionsTests
{
    private const string PassProvider = "wsdot-pass-conditions";

    [Fact]
    public async Task JoinsReportsByIdAndKeepsTheThreeNearestWithinSixtyKilometres()
    {
        using var services = Services(new Feed());
        var user = new User(true, true);
        var feature = await BindAsync(services, user, new(47.50));

        var passes = (await feature!.ReadAsync(default))!.Passes;
        Assert.Equal(["First Pass", "Second Pass", "Third Pass"], passes.Select(pass => pass.Name));
        var first = passes[0];
        Assert.InRange(first.Distance, 1.11, 1.12);
        Assert.Equal(4102 * 0.3048, first.Elevation);
        Assert.Equal(-5, first.Temperature);
        Assert.Equal("Packed snow & ice.", first.RoadCondition);
        Assert.Equal("WSDOT", first.Credit.Name);
        Assert.Equal("https://wsdot.com/travel/real-time/mountainpasses/first", first.Link.AbsoluteUri);
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.FromHours(-8)), first.Updated);
        Assert.Equal([new("Northbound", "Chains required", PassRestrictionKind.Restricted),
            new("Southbound", "No restrictions", PassRestrictionKind.None)], first.Restrictions);
        Assert.Equal(PassRestrictionKind.Closed, passes[1].Restrictions[0].Kind);
        Assert.Null(passes[1].Temperature);
        Assert.Equal(TimeSpan.FromHours(-8), passes[1].Updated.Offset);

        var southern = await BindAsync(services, user, new(47.29));
        Assert.Equal(["First Pass", "Second Pass"], (await southern!.ReadAsync(default))!.Passes.Select(pass => pass.Name));
        Assert.Null(await BindAsync(services, user, new(40)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RequiresPassOptInAndHonorsTheWsdotGate(bool wsdot, bool optedIn)
    {
        var feed = new Feed();
        using var services = Services(feed);
        var providers = services.GetServices<IntegrationProvider>().ToDictionary(provider => provider.Id);
        Assert.True(providers[PassProvider].RequiresSetup);
        Assert.False(providers["wsdot"].RequiresSetup);
        var feature = await BindAsync(services, new User(wsdot, optedIn), new(47.50));
        Assert.Equal([PassProvider], (await feature!.ReadAsync(default))!.SetupServiceIds);
        Assert.Empty(feed.Requests);
    }

    [Fact]
    public async Task SharesSuccessfulAndFailedRefreshesAndKeepsLastGoodData()
    {
        var feed = new Feed();
        var clock = new FakeTimeProvider();
        using var services = Services(feed, clock);
        var first = (await BindAsync(services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(services, new User(true, true), new(47.50)))!;
        Assert.All(await Task.WhenAll(first.ReadAsync(default), second.ReadAsync(default)),
            result => Assert.All(result!.Passes, pass => Assert.False(pass.IsStale)));
        Assert.Equal(2, feed.Requests.Count);

        feed.Status = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.False((await second.ReadAsync(default))!.Passes[0].IsStale);
        Assert.Equal(2, feed.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.All((await second.ReadAsync(default))!.Passes, pass => Assert.True(pass.IsStale));
        Assert.Equal(4, feed.Requests.Count);
        var off = (await BindAsync(services, new User(true, false), new(47.50)))!;
        Assert.Equal([PassProvider], (await off.ReadAsync(default))!.SetupServiceIds);
        Assert.True((await first.ReadAsync(default))!.Passes[0].IsStale);
        Assert.Equal(4, feed.Requests.Count);

        feed.Status = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False((await second.ReadAsync(default))!.Passes[0].IsStale);
        Assert.Equal(6, feed.Requests.Count);
    }

    [Fact]
    public async Task AStalledResponseSharesOneDeadlineEvenWhenAnOwnerLeaves()
    {
        var feed = new Feed { Stall = true };
        var clock = new FakeTimeProvider();
        using var services = Services(feed, clock);
        using var firstScreen = new CancellationTokenSource();
        var first = (await BindAsync(services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(services, new User(true, true), new(47.50)))!;

        var firstRead = first.ReadAsync(firstScreen.Token);
        var secondRead = second.ReadAsync(default);
        Assert.Equal(2, feed.Requests.Count);
        firstScreen.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead);
        Assert.False(secondRead.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(await secondRead.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await second.ReadAsync(default));
        Assert.Equal(2, feed.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsDtdsAndOversizedFeeds(bool dtd)
    {
        var feed = new Feed
        {
            Rss = dtd ? "<!DOCTYPE rss [<!ENTITY x 'test'>]><rss><channel>&x;</channel></rss>" :
                Fixture("pass-conditions.xml") + new string(' ', 128 * 1024),
        };
        using var services = Services(feed);
        var feature = await BindAsync(services, new User(true, true), new(47.50));
        Assert.Null(await feature!.ReadAsync(default));
    }

    private static async Task<IPassConditionsFeature?> BindAsync(IServiceProvider services, ITayOsUser user, Resort resort)
    {
        await services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, services, user), default);
        return resort.Features.Get<IPassConditionsFeature>();
    }

    private static ServiceProvider Services(Feed feed, TimeProvider? clock = null)
    {
        var host = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        host.TayOs.AddWsdot();
        host.Services.AddLogging().AddSingleton<IHttpClientFactory>(feed).AddSingleton(clock ?? TimeProvider.System);
        return host.Services.BuildServiceProvider();
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private sealed class Feed : IHttpClientFactory
    {
        private readonly string _kml = Fixture("pass-locations.kml");
        public string Rss { get; init; } = Fixture("pass-conditions.xml");
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Stall { get; init; }
        public ConcurrentQueue<Uri> Requests { get; } = new();
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Feed feed) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var uri = request.RequestUri!;
                feed.Requests.Enqueue(uri);
                Assert.Equal("wsdot.wa.gov", uri.Host);
                Assert.Contains("/traffic/api/MountainPassConditions/", uri.AbsolutePath);
                if (feed.Stall)
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new HttpResponseMessage(feed.Status)
                {
                    Content = new StringContent(uri.AbsolutePath.EndsWith("/kml.aspx", StringComparison.Ordinal) ? feed._kml : feed.Rss),
                };
            }
        }
    }

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;

    private sealed record Resort(double Latitude) : ISkiResort
    {
        public long Id => 1;
        public string Name => "Fixture Resort";
        public double Longitude => -121.65;
        public double? Elevation => null;
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class User(bool wsdot, bool passConditions) : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(IUserProviders)] = new Choices(wsdot, passConditions) };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Choices(bool wsdot, bool passConditions) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string id, CancellationToken ct) => Task.FromResult(id switch
        {
            "wsdot" => wsdot,
            PassProvider => passConditions,
            _ => throw new ArgumentException("Unexpected provider.", nameof(id)),
        });

        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string id, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
