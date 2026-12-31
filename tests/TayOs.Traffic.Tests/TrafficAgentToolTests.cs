using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class TrafficAgentToolTests
{
    private const string Tool = "tayos.traffic.snapshot";
    private static readonly JsonElement NoArguments = JsonSerializer.SerializeToElement(new { });
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);
    private static readonly IntegrationProvider Cameras = new("cameras", "Example cameras");

    [Fact]
    public async Task ChoicesListSavedCamerasAndDisableOnesWithoutAReadableSource()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var scope = traffic.Scope();

        // Act
        var choices = await scope.ListAsync(default);

        // Assert
        Assert.Equal("Traffic camera", scope.ToolLabel);
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Summit"), new("3", "Elsewhere", Disabled: true) }, choices);
    }

    [Fact]
    public async Task TheSnapshotToolOffersBriefingsAndLetsOwnersOptInToImages()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);

        // Act
        var registration = traffic.Registration;

        // Assert
        Assert.True(registration.HasBriefingReader);
        Assert.Equal("Let this agent view camera images", registration.ImageOptIn);
    }

    [Theory]
    [InlineData("1", false, true)]
    [InlineData("2", false, false)]
    [InlineData("3", false, false)]
    [InlineData("01", false, false)]
    [InlineData("1", true, false)]
    public async Task OnlyTheOwnerCanResolveACanonicalIdForASavedCameraWithAReadableSource(
        string cameraId, bool otherOwner, bool canResolve)
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var scope = traffic.Scope();
        var owner = otherOwner ? Guid.NewGuid() : traffic.User.Id;

        // Act
        var grant = await scope.ResolveResourceAsync(owner, cameraId, default);

        // Assert
        Assert.Equal(canResolve, grant is not null);
    }

    [Fact]
    public async Task SnapshotStatusReadsOnlyTheBoundCameraWithoutItsImage()
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _) = CacheSnapshot(images);
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);

        // Act
        var result = await traffic.Registration.ReadAsync(traffic.Handlers, traffic.User, grant.Resource, NoArguments, default);

        // Assert
        Assert.Equal(["cam-summit"], reader.Reads);
        Assert.Empty(images.Reads);
        Assert.Equal(new[] { "camera", "status", "checkedAt", "capturedAt", "attribution" },
            result.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Summit", result.GetProperty("camera").GetString());
        Assert.Equal("available", result.GetProperty("status").GetString());
        Assert.Equal(Now.AddMinutes(-2), result.GetProperty("capturedAt").GetDateTimeOffset());
        Assert.Equal(Now, result.GetProperty("checkedAt").GetDateTimeOffset());
        Assert.Equal("Images by Example", result.GetProperty("attribution").GetProperty("text").GetString());
        Assert.DoesNotContain(FakeImages.Prefix, result.GetRawText());
    }

    [Fact]
    public async Task SnapshotStatusReportsWhenTheProviderNoLongerListsTheCamera()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader { Snapshot = TrafficSnapshot.NotListed });
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);

        // Act
        var result = await traffic.Registration.ReadAsync(traffic.Handlers, traffic.User, grant.Resource, NoArguments, default);

        // Assert
        Assert.Equal("not-listed", result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task SnapshotStatusRejectsAnArgumentThatOverridesTheBoundCamera()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);
        var arguments = JsonSerializer.SerializeToElement(new { cameraId = "cam-other" });

        // Act & Assert
        await Assert.ThrowsAsync<AgentToolContractException>(() => traffic.Registration.ReadAsync(traffic.Handlers, traffic.User, grant.Resource, arguments, default));
    }

    [Fact]
    public async Task ABriefingCreditsTheSourceWithoutExposingTheImageOrReadingTheImageCache()
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _) = CacheSnapshot(images);
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);

        // Act
        var briefings = await traffic.Registration.ReadBriefingAsync(traffic.Handlers, traffic.User, grant.Resource, default);

        // Assert
        var briefing = Assert.Single(briefings);
        Assert.Equal("https://cameras.example.test/", briefing.Link);
        Assert.DoesNotContain(FakeImages.Prefix, briefing.Excerpt.Excerpt);
        Assert.Empty(images.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopeResolutionFailsClosedAfterTheCameraIsRemovedOrTheProviderIsTurnedOff(bool removeCamera)
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var scope = traffic.Scope();
        if (removeCamera)
            ResaveCamera(traffic);
        else
            traffic.Providers.Enabled = false;

        // Act
        var grant = await scope.ResolveResourceAsync(traffic.User.Id, "1", default);

        // Assert
        Assert.Null(grant);
    }

    [Fact]
    public async Task SavingTheSameCameraAgainGivesItANewGrantRevision()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var original = await GrantAsync(traffic);
        var scope = traffic.Scope();
        ResaveCamera(traffic);

        // Act
        var replacement = await scope.ResolveResourceAsync(traffic.User.Id, "4", default);

        // Assert
        Assert.NotNull(replacement);
        Assert.NotEqual(original.Revision, replacement.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnapshotStatusRejectsAnExistingGrantAfterTheCameraIsRemovedOrTheReaderIsDisabled(bool removeCamera)
    {
        // Arrange
        var reader = new FakeReader();
        await using var host = CreateHost(reader);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);
        if (removeCamera)
            ResaveCamera(traffic);
        else
            reader.Disabled = true;

        // Act
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadAsync(traffic.Handlers, traffic.User,
            grant.Resource, NoArguments, default));

        // Assert
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task ImageReadAttachesOnlyTheBoundCamerasCachedSnapshotWithACitation()
    {
        // Arrange
        var images = new FakeImages();
        var (reader, key) = CacheSnapshot(images, length: 1024);
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);

        // Act
        var read = await traffic.Registration.ReadWithImageAsync(traffic.Handlers, traffic.User, grant.Resource, NoArguments, default);

        // Assert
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
    }

    [Fact]
    public async Task ImageReadRejectsAnArgumentThatSuppliesAnImageUrl()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);
        var arguments = JsonSerializer.SerializeToElement(new { imageUrl = "https://elsewhere.example.test/a.jpg" });

        // Act & Assert
        await Assert.ThrowsAsync<AgentToolContractException>(() => traffic.Registration.ReadWithImageAsync(traffic.Handlers, traffic.User, grant.Resource, arguments, default));
    }

    [Theory]
    [InlineData("too-large", "unsupported")]
    [InlineData("gif", "unsupported")]
    [InlineData("expired", "unavailable")]
    [InlineData("other-prefix", "unavailable")]
    [InlineData("not-listed", "unavailable")]
    public async Task ImageReadSendsNothingOutsideTheLimits(string scenario, string expected)
    {
        // Arrange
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
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);

        // Act
        var read = await traffic.Registration.ReadWithImageAsync(traffic.Handlers, traffic.User, grant.Resource, NoArguments, default);

        // Assert
        Assert.Null(read.Image);
        Assert.Equal(expected, read.Result.GetProperty("image").GetString());
        Assert.False(read.Result.TryGetProperty("imageCitation", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageReadFailsClosedWhenTheCameraOrProviderChangesBeforeTheImageIsSent(bool removeCamera)
    {
        // Arrange
        var images = new FakeImages();
        var (reader, key) = CacheSnapshot(images);
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);
        images.OnRead = () =>
        {
            if (removeCamera)
                traffic.Cameras.Saved = [.. traffic.Cameras.Saved.Skip(1)];
            else
                traffic.Providers.Enabled = false;
        };

        // Act
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadWithImageAsync(traffic.Handlers,
            traffic.User, grant.Resource, NoArguments, default));

        // Assert
        Assert.Equal(key, Assert.Single(images.Reads));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageReadFailsClosedBeforeOpeningTheCacheWhenTheCameraIsRemovedOrTheReaderIsDisabled(bool removeCamera)
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _) = CacheSnapshot(images);
        await using var host = CreateHost(reader, images);
        var traffic = await TrafficAsync(host);
        var grant = await GrantAsync(traffic);
        if (removeCamera)
            ResaveCamera(traffic);
        else
            reader.Disabled = true;

        // Act
        await Assert.ThrowsAsync<AgentToolAccessException>(() => traffic.Registration.ReadWithImageAsync(traffic.Handlers,
            traffic.User, grant.Resource, NoArguments, default));

        // Assert
        Assert.Empty(images.Reads);
    }

    [Fact]
    public async Task TheUserChainWatchesCameraChanges()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());
        var user = await host.OpenUserAsync();
        var watch = user.ChangeToken;

        // Act
        host.Changes.Publish(user.Id, ITrafficCameras.Changed);

        // Assert
        Assert.True(watch.HasChanged);
    }

    [Fact]
    public async Task TheUserChainContributesCameraPresence()
    {
        // Arrange
        await using var host = CreateHost(new FakeReader());

        // Act
        var user = await host.OpenUserAsync();

        // Assert
        Assert.NotNull(user.Features.Get<IUserPresence<OwnerTrafficCameras>>());
    }

    private static byte[] Jpeg(int length)
    {
        var bytes = new byte[length];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
    }

    private static (FakeReader Reader, Guid Key) CacheSnapshot(FakeImages images, int length = 64)
    {
        var key = images.Add(Jpeg(length), "image/jpeg");
        return (new FakeReader
        {
            Snapshot = new(TrafficSnapshotState.Available, $"{FakeImages.Prefix}/{key:D}", Now.AddMinutes(-2))
        }, key);
    }

    private static void ResaveCamera(TestTraffic traffic) =>
        traffic.Cameras.Saved = [traffic.Cameras.Saved[0] with { Id = 4 }, .. traffic.Cameras.Saved.Skip(1)];

    private static async Task<AgentToolResourceGrant<AgentToolResource>> GrantAsync(TestTraffic traffic) =>
        (await traffic.Scope().ResolveResourceAsync(traffic.User.Id, "1", default))!;

    private static TayOsTestHost CreateHost(FakeReader reader, FakeImages? images = null) =>
        new TayOsTestHost().With<ICachedImageReader>(images ?? new FakeImages())
            .With<ITrafficSnapshotReader>(reader)
            .With<TimeProvider>(new FakeTimeProvider(Now))
            .Configure(builder => builder.AddTraffic());

    private static async Task<TestTraffic> TrafficAsync(TayOsTestHost host)
    {
        var cameras = new SavedCameras();
        var providers = new Choices();
        var user = await host.OpenUserAsync(seed: features => features.Set<IUserProviders>(providers));
        user.Features.Set<ITrafficCameras>(cameras);
        return new(user, cameras, providers);
    }

    private sealed record TestTraffic(TayOsTestHost.OpenedUser User, SavedCameras Cameras, Choices Providers)
    {
        public AgentToolRegistration Registration => User.Services.GetRequiredKeyedService<AgentToolRegistration>(Tool);
        public IAgentToolHandlerResolver Handlers => User.Services.GetRequiredService<IAgentToolHandlerResolver>();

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
            new(3, "other", "cam-elsewhere", "Elsewhere"),
        ];

        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) => Task.FromResult(Saved);
        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Choices : IUserProviders
    {
        public bool Enabled { get; set; } = true;
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(Cameras, Enabled)]);
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled && providerId == Cameras.Id);
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
