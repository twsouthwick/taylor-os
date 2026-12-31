using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class WsdotPassConditionsTests
{
    private const string PassProvider = "wsdot-pass-conditions";

    [Fact]
    public async Task JoinsReportsByIdAndKeepsTheThreeNearestWithinSixtyKilometres()
    {
        // Arrange
        var feed = new Feed();
        await using var host = Build(feed);
        var feature = await BindAsync(host.Services, new User(true, true), new(47.50));

        // Act
        var passes = (await feature!.ReadAsync(default))!.Passes;

        // Assert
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
        Assert.Equal(
            ["https://wsdot.wa.gov/traffic/api/MountainPassConditions/rss.aspx", "https://wsdot.wa.gov/traffic/api/MountainPassConditions/kml.aspx"],
            feed.Requests.Select(uri => uri.AbsoluteUri));
    }

    [Fact]
    public async Task ExcludesPassesBeyondSixtyKilometres()
    {
        // Arrange
        await using var host = Build(new Feed());
        var feature = await BindAsync(host.Services, new User(true, true), new(47.29));

        // Act
        var report = await feature!.ReadAsync(default);

        // Assert
        Assert.Equal(["First Pass", "Second Pass"], report!.Passes.Select(pass => pass.Name));
    }

    [Fact]
    public async Task DoesNotBindPassConditionsOutsideTheSupportedRegion()
    {
        // Arrange
        await using var host = Build(new Feed());
        var user = new User(true, true);

        // Act
        var feature = await BindAsync(host.Services, user, new(40));

        // Assert
        Assert.Null(feature);
    }

    [Fact]
    public async Task PassConditionsRequireSetupButWsdotDoesNot()
    {
        // Arrange
        await using var host = Build(new Feed());

        // Act
        var providers = host.Services.GetServices<IntegrationProvider>().ToDictionary(provider => provider.Id);

        // Assert
        Assert.True(providers[PassProvider].RequiresSetup);
        Assert.False(providers["wsdot"].RequiresSetup);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task RequiresPassOptInAndHonorsTheWsdotGate(bool wsdot, bool optedIn, bool hasStaleData)
    {
        // Arrange
        var feed = new Feed();
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        if (hasStaleData)
        {
            var enabled = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
            await enabled.ReadAsync(default);
            feed.Status = HttpStatusCode.ServiceUnavailable;
            clock.Advance(TimeSpan.FromMinutes(10));
            await enabled.ReadAsync(default);
        }
        var feature = await BindAsync(host.Services, new User(wsdot, optedIn), new(47.50));

        // Act
        var report = await feature!.ReadAsync(default);

        // Assert
        Assert.Equal([PassProvider], report!.SetupServiceIds);
        Assert.Empty(report.Passes);
        Assert.Equal(hasStaleData ? 4 : 0, feed.Requests.Count);
    }

    [Fact]
    public async Task OwnersShareTheSuccessfulRefreshUntilItExpires()
    {
        // Arrange
        var feed = new Feed();
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        var first = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var initial = (await first.ReadAsync(default))!.Passes;
        feed.Status = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));

        // Act
        var report = await second.ReadAsync(default);

        // Assert
        Assert.Equal(initial, report!.Passes);
        Assert.All(report.Passes, pass => Assert.False(pass.IsStale));
        Assert.Equal(2, feed.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnersKeepLastGoodDataAfterAFailedRefresh(bool alreadyFailed)
    {
        // Arrange
        var feed = new Feed();
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        var first = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var initial = (await first.ReadAsync(default))!.Passes;
        feed.Status = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromMinutes(10));
        if (alreadyFailed)
            await first.ReadAsync(default);

        // Act
        var report = await second.ReadAsync(default);

        // Assert
        Assert.Equal(initial.Select(pass => pass with { IsStale = true }), report!.Passes);
        Assert.Equal(4, feed.Requests.Count);
    }

    [Fact]
    public async Task ASuccessfulRefreshClearsStaleDataWhenTheRetryIntervalElapses()
    {
        // Arrange
        var feed = new Feed();
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        var first = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        await first.ReadAsync(default);
        feed.Status = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromMinutes(10));
        await first.ReadAsync(default);

        feed.Status = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromMinutes(10));

        // Act
        var report = await second.ReadAsync(default);

        // Assert
        Assert.Equal(3, report!.Passes.Count);
        Assert.All(report.Passes, pass => Assert.False(pass.IsStale));
        Assert.Equal(6, feed.Requests.Count);
    }

    [Fact]
    public async Task AnOwnerLeavingDoesNotCancelAnotherOwnersStalledRead()
    {
        // Arrange
        var feed = new Feed { Stall = true };
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        using var firstScreen = new CancellationTokenSource();
        var first = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var firstRead = first.ReadAsync(firstScreen.Token);
        var secondRead = second.ReadAsync(default);

        // Act
        firstScreen.Cancel();

        // Assert
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(secondRead.IsCompleted);
            Assert.Equal(2, feed.Requests.Count);
        }
        finally
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await secondRead.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AStalledResponseSharesOneDeadlineEvenWhenAnOwnerLeaves()
    {
        // Arrange
        var feed = new Feed { Stall = true };
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        using var firstScreen = new CancellationTokenSource();
        var first = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var second = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var firstRead = first.ReadAsync(firstScreen.Token);
        var secondRead = second.ReadAsync(default);
        firstScreen.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead.WaitAsync(TimeSpan.FromSeconds(5)));

        // Act
        clock.Advance(TimeSpan.FromSeconds(15));

        // Assert
        Assert.Null(await secondRead.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, feed.Requests.Count);
    }

    [Fact]
    public async Task AReadDoesNotRetryImmediatelyAfterTheSharedDeadline()
    {
        // Arrange
        var feed = new Feed { Stall = true };
        var clock = new FakeTimeProvider();
        await using var host = Build(feed, clock);
        var feature = (await BindAsync(host.Services, new User(true, true), new(47.50)))!;
        var pending = feature.ReadAsync(default);
        clock.Advance(TimeSpan.FromSeconds(15));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var report = await feature.ReadAsync(default).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Null(report);
        Assert.Equal(2, feed.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsDtdsAndOversizedFeeds(bool dtd)
    {
        // Arrange
        var feed = new Feed
        {
            Rss = dtd ? "<!DOCTYPE rss [<!ENTITY x 'test'>]><rss><channel>&x;</channel></rss>" :
                Fixture("pass-conditions.xml") + new string(' ', 128 * 1024),
        };
        await using var host = Build(feed);
        var feature = await BindAsync(host.Services, new User(true, true), new(47.50));

        // Act
        var report = await feature!.ReadAsync(default);

        // Assert
        Assert.Null(report);
    }

    private static async Task<IPassConditionsFeature?> BindAsync(IServiceProvider services, ITayOsUser user, Resort resort)
    {
        await services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, services, user), default);
        return resort.Features.Get<IPassConditionsFeature>();
    }

    private static TayOsTestHost Build(Feed feed, TimeProvider? clock = null) => new TayOsTestHost()
        .With<IHttpClientFactory>(feed)
        .With(clock ?? TimeProvider.System)
        .Configure(builder => builder.AddWsdot());

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private sealed class Feed : IHttpClientFactory
    {
        private readonly string _kml = Fixture("pass-locations.kml");
        public string Rss { get; init; } = Fixture("pass-conditions.xml");
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Stall { get; init; }
        public ConcurrentQueue<Uri> Requests { get; } = new();
        public HttpClient CreateClient(string name) => new(CreateHandler(this));

        private static ScriptedHttpHandler CreateHandler(Feed feed) => new(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            feed.Requests.Enqueue(uri);
            if (feed.Stall)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(feed.Status)
            {
                Content = new StringContent(uri.AbsolutePath.EndsWith("/kml.aspx", StringComparison.Ordinal) ? feed._kml : feed.Rss),
            };
        });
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
