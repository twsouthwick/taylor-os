using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class TrafficAgentToolTests
{
    private const string Tool = "tayos.traffic.snapshot";
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);
    private static readonly IntegrationProvider Cameras = new("cameras", "Example cameras");

    [Fact]
    public async Task ChoicesListSavedCamerasAndDisableOnesWithoutAReadableSource()
    {
        var traffic = await TrafficAsync(new FakeReader());
        var scope = traffic.Scope();

        Assert.True(traffic.Registration.HasBriefingReader);
        Assert.Equal("Traffic camera", scope.ToolLabel);
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Summit"), new("2", "Paused", Disabled: true), new("3", "Elsewhere", Disabled: true) },
            await scope.ListAsync(default));
        Assert.NotNull(await scope.ResolveResourceAsync(traffic.User.Id, "1", default));
        Assert.Null(await scope.ResolveResourceAsync(traffic.User.Id, "2", default));
        Assert.Null(await scope.ResolveResourceAsync(traffic.User.Id, "3", default));
    }

    [Fact]
    public async Task SnapshotStatusReadsOnlyTheBoundCameraWithoutItsImage()
    {
        var reader = new FakeReader { Snapshot = new(TrafficSnapshotState.Available, "/traffic/cameras/images/secret", Now.AddMinutes(-2)) };
        var traffic = await TrafficAsync(reader);
        var grant = await traffic.Scope().ResolveResourceAsync(traffic.User.Id, "1", default);

        var result = await traffic.Registration.ReadAsync(traffic.Services, traffic.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        Assert.Equal(["cam-summit"], reader.Reads);
        Assert.Equal(new[] { "camera", "status", "checkedAt", "capturedAt", "attribution" },
            result.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Summit", result.GetProperty("camera").GetString());
        Assert.Equal("available", result.GetProperty("status").GetString());
        Assert.Equal(Now.AddMinutes(-2), result.GetProperty("capturedAt").GetDateTimeOffset());
        Assert.Equal(Now, result.GetProperty("checkedAt").GetDateTimeOffset());
        Assert.Equal("Images by Example", result.GetProperty("attribution").GetProperty("text").GetString());
        Assert.DoesNotContain("/traffic/cameras/images", result.GetRawText());
        await Assert.ThrowsAsync<AgentToolContractException>(() => traffic.Registration.ReadAsync(traffic.Services, traffic.User,
            grant.Resource, JsonSerializer.SerializeToElement(new { cameraId = "cam-other" }), default));

        var briefing = Assert.Single(await traffic.Registration.ReadBriefingAsync(traffic.Services, traffic.User, grant.Resource, default));
        Assert.Equal("https://cameras.example.test/", briefing.Link);
        Assert.DoesNotContain("/traffic/cameras/images", briefing.Excerpt.Excerpt);

        reader.Snapshot = TrafficSnapshot.NotListed;
        Assert.Equal("not-listed", (await traffic.Registration.ReadAsync(traffic.Services, traffic.User, grant.Resource,
            JsonSerializer.SerializeToElement(new { }), default)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AccessFailsClosedForOtherOwnersRemovedCamerasAndATurnedOffProvider()
    {
        var reader = new FakeReader();
        var traffic = await TrafficAsync(reader);
        var scope = traffic.Scope();
        var grant = Assert.IsType<AgentToolResourceGrant<AgentToolResource>>(await scope.ResolveResourceAsync(traffic.User.Id, "1", default));

        Assert.Null(await scope.ResolveResourceAsync(Guid.NewGuid(), "1", default));
        Assert.Null(await scope.ResolveResourceAsync(traffic.User.Id, "01", default));

        // A camera saved again gets a new ID, so its earlier approvals don't apply.
        traffic.Cameras.Saved = [traffic.Cameras.Saved[0] with { Id = 4 }, .. traffic.Cameras.Saved.Skip(1)];
        Assert.Null(await scope.ResolveResourceAsync(traffic.User.Id, "1", default));
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadAsync(traffic.Services, traffic.User,
            grant.Resource, JsonSerializer.SerializeToElement(new { }), default));
        Assert.NotEqual(grant.Revision, (await scope.ResolveResourceAsync(traffic.User.Id, "4", default))?.Revision);

        traffic.Providers.Enabled = false;
        Assert.Null(await scope.ResolveResourceAsync(traffic.User.Id, "4", default));
        var moved = await AgentResource(traffic, "4", enabled: true);
        reader.Disabled = true;
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadAsync(traffic.Services, traffic.User,
            moved, JsonSerializer.SerializeToElement(new { }), default));
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task UserChainWatchesCameraChangesAndContributesCameraPresence()
    {
        var traffic = await TrafficAsync(new FakeReader());

        Assert.Contains(ITrafficCameras.Changed, traffic.Watched);
        Assert.NotNull(traffic.User.Features.Get<IUserPresence<OwnerTrafficCameras>>());
    }

    private static async Task<AgentToolResource> AgentResource(TestTraffic traffic, string value, bool enabled)
    {
        traffic.Providers.Enabled = enabled;
        return (await traffic.Scope().ResolveResourceAsync(traffic.User.Id, value, default))!.Resource;
    }

    private static async Task<TestTraffic> TrafficAsync(FakeReader reader)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic();
        builder.Services.AddSingleton<ITrafficSnapshotReader>(reader).AddSingleton<TimeProvider>(new FakeTimeProvider(Now))
            .AddSingleton<IOwnerChangePublisher>(new NoChanges());
        var root = builder.Services.BuildServiceProvider();
        var services = root.CreateScope().ServiceProvider;
        var user = new TestUser();
        var context = new Context(user, services);
        await services.GetRequiredService<IFeatureChain<IUserFeatureContext>>().AddFeaturesAsync(context, default);
        var cameras = new SavedCameras();
        var providers = new Choices();
        user.Features.Set<ITrafficCameras>(cameras);
        user.Features.Set<IUserProviders>(providers);
        return new(services, user, cameras, providers, context.Watched);
    }

    private sealed record TestTraffic(IServiceProvider Services, TestUser User, SavedCameras Cameras, Choices Providers,
        IReadOnlyList<ChangeTopic> Watched)
    {
        public AgentToolRegistration Registration => Services.GetRequiredKeyedService<AgentToolRegistration>(Tool);

        public AgentToolScopeProvider Scope() => User.GetAgentToolScope(Registration.ResourceType)
            ?? throw new InvalidOperationException("The Traffic owner link didn't set the scope.");
    }

    private sealed class FakeReader : ITrafficSnapshotReader
    {
        public TrafficSnapshot Snapshot { get; set; } = TrafficSnapshot.Unavailable;
        public bool Disabled { get; set; }
        public List<string> Reads { get; } = [];
        public IntegrationProvider Provider => Cameras;
        public TrafficImageCredit Credit { get; } = new("Images by Example", new("https://cameras.example.test/"));

        public Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
        {
            if (Disabled)
                throw new ProviderDisabledException(Cameras.DisplayName);
            Reads.Add(cameraId);
            return Task.FromResult(Snapshot);
        }
    }

    private sealed class SavedCameras : ITrafficCameras
    {
        public IReadOnlyList<SavedTrafficCamera> Saved { get; set; } =
        [
            new(1, Cameras.Id, "cam-summit", "Summit"),
            new(2, Cameras.Id, "cam-paused", "Paused") { ResumeRequired = true },
            new(3, "other", "cam-elsewhere", "Elsewhere"),
        ];

        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) => Task.FromResult(Saved);
        public Task<AddTrafficCameraResult> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Choices : IUserProviders
    {
        public bool Enabled { get; set; } = true;
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(Cameras, Enabled)]);
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled && providerId == Cameras.Id);
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class TestUser : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class NoChanges : IOwnerChangePublisher
    {
        public void Publish(Guid ownerId, ChangeTopic topic) { }
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public List<ChangeTopic> Watched { get; } = [];
        public void Watch(ChangeTopic topic) => Watched.Add(topic);
    }
}
