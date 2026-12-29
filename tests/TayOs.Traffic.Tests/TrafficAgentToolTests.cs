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
    public async Task ImageReadAttachesOnlyTheBoundCamerasCachedSnapshotWithACitation()
    {
        var images = new FakeImages();
        var key = images.Add(Jpeg(1024), "image/jpeg");
        var reader = new FakeReader { Snapshot = new(TrafficSnapshotState.Available, $"{FakeImages.Prefix}/{key:D}", Now.AddMinutes(-2)) };
        var traffic = await TrafficAsync(reader, images);
        var grant = await traffic.Scope().ResolveResourceAsync(traffic.User.Id, "1", default);

        Assert.Equal("Let this agent view camera images", traffic.Registration.ImageOptIn);
        var read = await traffic.Registration.ReadWithImageAsync(traffic.Services, traffic.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        Assert.Equal(["cam-summit"], reader.Reads);
        Assert.Equal([key], images.Reads);
        var image = Assert.IsType<AgentToolImage>(read.Image);
        Assert.Equal(("image/jpeg", 1024), (image.MediaType, image.Bytes.Length));
        Assert.Equal("Traffic camera Summit, snapshot captured 2026-12-26 07:58 UTC. Images by Example. " +
            "Conditions are interpreted from the image.", image.Citation);
        Assert.Equal("https://cameras.example.test/", image.Link);
        Assert.Equal("attached", read.Result.GetProperty("image").GetString());
        Assert.Equal(image.Citation, read.Result.GetProperty("imageCitation").GetString());
        Assert.DoesNotContain(FakeImages.Prefix, read.Result.GetRawText());

        // Status reads and briefings never touch the image cache.
        Assert.False((await traffic.Registration.ReadAsync(traffic.Services, traffic.User, grant.Resource,
            JsonSerializer.SerializeToElement(new { }), default)).TryGetProperty("image", out _));
        await traffic.Registration.ReadBriefingAsync(traffic.Services, traffic.User, grant.Resource, default);
        Assert.Single(images.Reads);
        await Assert.ThrowsAsync<AgentToolContractException>(() => traffic.Registration.ReadWithImageAsync(traffic.Services,
            traffic.User, grant.Resource, JsonSerializer.SerializeToElement(new { imageUrl = "https://elsewhere.example.test/a.jpg" }), default));
    }

    [Theory]
    [InlineData("too-large", "unsupported")]
    [InlineData("gif", "unsupported")]
    [InlineData("expired", "unavailable")]
    [InlineData("other-prefix", "unavailable")]
    [InlineData("not-listed", "unavailable")]
    public async Task ImageReadSendsNothingOutsideTheLimits(string scenario, string expected)
    {
        var images = new FakeImages();
        var key = scenario switch
        {
            "too-large" => images.Add(Jpeg(AgentToolImage.MaxBytes + 1), "image/jpeg"),
            "gif" => images.Add([.. "GIF89a"u8, 0, 0], "image/gif"),
            "expired" => Guid.NewGuid(),
            _ => images.Add(Jpeg(64), "image/jpeg"),
        };
        var prefix = scenario == "other-prefix" ? "/other/images" : FakeImages.Prefix;
        var reader = new FakeReader
        {
            Snapshot = scenario == "not-listed" ? TrafficSnapshot.NotListed
                : new(TrafficSnapshotState.Available, $"{prefix}/{key:D}", Now)
        };
        var traffic = await TrafficAsync(reader, images);
        var grant = await traffic.Scope().ResolveResourceAsync(traffic.User.Id, "1", default);

        var read = await traffic.Registration.ReadWithImageAsync(traffic.Services, traffic.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        Assert.Null(read.Image);
        Assert.Equal(expected, read.Result.GetProperty("image").GetString());
        Assert.False(read.Result.TryGetProperty("imageCitation", out _));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("paused")]
    [InlineData("provider-off")]
    public async Task ImageReadFailsClosedWhenTheCameraOrProviderChangesBeforeTheImageIsSent(string change)
    {
        var images = new FakeImages();
        var key = images.Add(Jpeg(64), "image/jpeg");
        var reader = new FakeReader { Snapshot = new(TrafficSnapshotState.Available, $"{FakeImages.Prefix}/{key:D}", Now) };
        var traffic = await TrafficAsync(reader, images);
        var grant = await traffic.Scope().ResolveResourceAsync(traffic.User.Id, "1", default);
        images.OnRead = () =>
        {
            if (change == "removed") traffic.Cameras.Saved = [.. traffic.Cameras.Saved.Skip(1)];
            if (change == "paused") traffic.Cameras.Saved = [traffic.Cameras.Saved[0] with { ResumeRequired = true }];
            if (change == "provider-off") traffic.Providers.Enabled = false;
        };

        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadWithImageAsync(traffic.Services,
            traffic.User, grant!.Resource, JsonSerializer.SerializeToElement(new { }), default));
        Assert.Single(images.Reads);

        reader.Disabled = true;
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadWithImageAsync(traffic.Services,
            traffic.User, grant!.Resource, JsonSerializer.SerializeToElement(new { }), default));
        Assert.Single(images.Reads);
    }

    private static byte[] Jpeg(int length)
    {
        var bytes = new byte[length];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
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

    private static async Task<TestTraffic> TrafficAsync(FakeReader reader, FakeImages? images = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic();
        builder.Services.AddSingleton<ICachedImageReader>(images ?? new FakeImages());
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

    private sealed class FakeImages : ICachedImageReader
    {
        public const string Prefix = "/traffic/cameras/images";
        private readonly Dictionary<Guid, CachedImage> _images = [];
        public List<Guid> Reads { get; } = [];
        public Action? OnRead { get; set; }
        public string RoutePrefix => Prefix;

        public Guid Add(byte[] bytes, string contentType)
        {
            var key = Guid.NewGuid();
            _images[key] = new(bytes, contentType);
            return key;
        }

        public CachedImage? Read(Guid key)
        {
            Reads.Add(key);
            OnRead?.Invoke();
            return _images.GetValueOrDefault(key);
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
        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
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
