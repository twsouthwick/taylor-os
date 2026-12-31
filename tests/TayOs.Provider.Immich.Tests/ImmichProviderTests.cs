using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Photos;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.Immich.Tests;

[Trait("Category", "Unit")]
public sealed class ImmichProviderTests
{
    private const string ProviderId = "immich";
    private const string Server = "https://photos.example.test/immich";
    private const string Key = "syntheticImmichKey1";
    private const string ReadPermissions = """["user.read","memory.read","album.read","asset.read","asset.view"]""";

    [Fact]
    public async Task VerifiesTheVersionThenTheKeyPermissionsThenTheUserWithTheKeyHeader()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        var credential = Assert.IsType<ServerAccountCredential>(provider.Validate(Fields(Server + "/api/", Key)));
        var fake = new FakeServer();
        using var client = fake.Client(credential, provider.CredentialHeader!);

        // Act
        var result = await provider.CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var profile = Assert.IsType<CredentialVerification.Accepted>(result).Profile;
        Assert.Equal("Immich", profile.DisplayName);
        Assert.DoesNotContain("photos.example.test", profile.Id);
        Assert.DoesNotContain("synthetic-user", profile.Id);
        Assert.Equal("x-api-key", provider.CredentialHeader);
        Assert.Equal(["/immich/api/server/version", "/immich/api/api-keys/me", "/immich/api/users/me"], fake.Requests);
        Assert.All(fake.Keys, key => Assert.Equal(Key, key));
    }

    [Fact]
    public async Task RotatingTheKeyKeepsTheIdentityForTheSameUserOnTheSameServer()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var original = new FakeServer().Client(provider.Validate(Fields(Server, Key))!, "x-api-key");
        var existing = await provider.VerifyAsync(original, PhotosAccountAccess.Read, default);
        using var rotated = new FakeServer().Client(provider.Validate(Fields("https://PHOTOS.example.test:443/immich/", "rotatedKey"))!,
            "x-api-key");
        using var otherUser = new FakeServer { UserId = "another-user" }.Client(provider.Validate(Fields(Server, Key))!, "x-api-key");

        // Act
        var updated = await provider.VerifyAsync(rotated, PhotosAccountAccess.Read, default);
        var other = await provider.VerifyAsync(otherUser, PhotosAccountAccess.Read, default);

        // Assert
        Assert.NotNull(existing);
        Assert.Equal(existing.Id, updated?.Id);
        Assert.NotEqual(existing.Id, other?.Id);
    }

    [Theory]
    [InlineData("""["all"]""", "all")]
    [InlineData("""["user.read","memory.read","album.read","asset.read","asset.view","adminUser.read"]""", "adminUser.read")]
    [InlineData("""["user.read","memory.read","album.read","asset.read","asset.view","asset.delete","album.share"]""",
        "asset.delete, album.share")]
    [InlineData("""["user.read","memory.read","album.read","asset.read","asset.view","asset.download"]""", "asset.download")]
    public async Task RefusesAKeyWithMoreThanTheReadPermissionsAndNamesTheExtraOnes(string permissions, string extra)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Permissions = permissions };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains($"more access than Taylor OS needs ({extra})", reason);
        Assert.Contains("user.read, memory.read, album.read, asset.read, asset.view", reason);
        Assert.DoesNotContain(Key, reason);
        Assert.DoesNotContain("/immich/api/users/me", fake.Requests);
    }

    [Fact]
    public async Task RefusesAKeyMissingReadPermissionsAndListsWhatToGrant()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Permissions = """["user.read","album.read"]""" };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains("missing permissions Taylor OS needs: memory.read, asset.read, asset.view", reason);
        Assert.DoesNotContain(Key, reason);
    }

    [Fact]
    public async Task DoesNotEchoUnexpectedPermissionTextFromTheServer()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Permissions = """["user.read","memory.read","album.read","asset.read","asset.view","<b>x</b>"]""" };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains("(other permissions)", reason);
        Assert.DoesNotContain("<b>", reason);
    }

    [Theory]
    [InlineData("""{"major":3,"minor":2,"patch":1}""", "3.2.1")]
    [InlineData("""{"major":5,"minor":0,"patch":0,"prerelease":null}""", "5.0.0")]
    public async Task AnUnsupportedVersionIsAClearStateCheckedBeforeTheKeyEndpoints(string version, string shown)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Version = version };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Equal($"This Immich server runs version {shown}, which Taylor OS doesn't support. Taylor OS supports Immich 4.x.", reason);
        Assert.Equal(["/immich/api/server/version"], fake.Requests);
    }

    [Theory]
    [InlineData("""{"major":"4","minor":0,"patch":1}""")]
    [InlineData("""{"major":4,"minor":null,"patch":1}""")]
    [InlineData("""{"major":4.5,"minor":0,"patch":1}""")]
    [InlineData("""[4,0,1]""")]
    public async Task AMalformedVersionResponseFailsVerificationWithoutSendingTheKeyFurther(string version)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Version = version };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        Assert.Null(result);
        Assert.Equal(["/immich/api/server/version"], fake.Requests);
    }

    [Theory]
    [InlineData(null, "temporarily unavailable")]
    [InlineData(HttpStatusCode.BadGateway, "temporarily unavailable")]
    [InlineData(HttpStatusCode.Unauthorized, "rejected the API key")]
    public async Task DistinguishesAnUnreachableServerFromARejectedKey(HttpStatusCode? status, string expected)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = path => path.EndsWith("/server/version", StringComparison.Ordinal) ? Json("""{"major":4,"minor":0,"patch":1}""")
                : status is { } code ? new(code) : throw new AccountProviderException(AccountProviderFailure.Transient)
        };
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");

        // Act
        var result = await Provider(host).CheckAsync(client, PhotosAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains(expected, reason);
        Assert.DoesNotContain(Key, reason);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CalendarAccountAccess.ReadId)]
    public async Task DoesNotContactTheServerWithoutExactlyThePhotosGrant(string? extra)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        using var client = fake.Client(new(new Uri(Server + "/"), Key), "x-api-key");
        var access = extra is null ? ConnectedAccountAccess.None : PhotosAccountAccess.Read | new ConnectedAccountAccess(extra);

        // Act
        var result = await Provider(host).CheckAsync(client, access, default);

        // Assert
        Assert.Null(result);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("https://photos.example.test/?secret=1", Key)]
    [InlineData("https://user:secret@photos.example.test/", Key)]
    [InlineData("ftp://photos.example.test/", Key)]
    [InlineData(Server, "key with spaces")]
    [InlineData(Server, "key\r\nx-injected: 1")]
    [InlineData(Server, "")]
    public async Task RejectsAddressesAndKeysThatCannotSafelyBeSent(string server, string key)
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        var credential = Provider(host).Validate(Fields(server, key));

        // Assert
        Assert.Null(credential);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingAccessBindsImagesOnlyForTheMatchingRowTypeWithoutContactingTheServer(bool matchingProvider)
    {
        // Arrange
        await using var host = CreateHost();
        var credential = new ServerAccountCredential(new Uri(Server + "/"), Key);
        var fake = new FakeServer();
        using var client = fake.Client(credential, "x-api-key");

        // Act
        var account = await host.BindCredentialAsync(ProviderId, new("instance", "Immich"), credential, client, PhotosAccountAccess.Read,
            matchingProvider: matchingProvider);

        // Assert
        Assert.Equal(PhotosAccountAccess.Read, account.Access);
        Assert.Null(account.Features.Get<IPhotosReadFeature>());
        Assert.Equal(matchingProvider, account.Features.Get<IAccountImageFeature>() is not null);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(ImageVariant.Thumbnail, "?size=thumbnail")]
    [InlineData(ImageVariant.Preview, "?size=preview")]
    public async Task ImagesRequestOnlyTheThumbnailOrPreviewWithTheKeyHeader(ImageVariant variant, string query)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Jpeg() };
        var images = await BindImagesAsync(host, fake);

        // Act
        await using var content = await images.OpenAsync(new(Asset, variant), default);

        // Assert
        Assert.NotNull(content);
        Assert.Equal("image/jpeg", content.DeclaredType);
        Assert.Equal(4, content.DeclaredLength);
        Assert.Equal([$"/immich/api/assets/{Asset}/thumbnail{query}"], fake.Urls);
        Assert.Equal([Key], fake.Keys);
        Assert.DoesNotContain(fake.Urls, url => url.Contains("original", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("../server/version")]
    [InlineData("not-an-asset")]
    [InlineData("00000000-0000-0000-0000-000000000000/original")]
    public async Task ImagesNeverSendAKeyThatIsNotAnAssetId(string key)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Jpeg() };
        var images = await BindImagesAsync(host, fake);

        // Act
        var content = await images.OpenAsync(new(key), default);

        // Assert
        Assert.Null(content);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(HttpStatusCode.BadRequest, null)]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.TooManyRequests, AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.BadGateway, AccountProviderFailure.Transient)]
    public async Task ImageFailuresMapToProviderFailures(HttpStatusCode status, AccountProviderFailure? expected)
    {
        // Arrange
        await using var host = CreateHost();
        var images = await BindImagesAsync(host, new FakeServer { Respond = _ => new(status) });

        // Act
        AccountImageContent? content = null;
        var failure = await Record.ExceptionAsync(async () => content = await images.OpenAsync(new(Asset), default));

        // Assert
        Assert.Null(content);
        if (expected is null)
            Assert.Null(failure);
        else
            Assert.Equal(expected, Assert.IsType<AccountProviderException>(failure).Failure);
    }

    private const string Asset = "6f1c2f0e-2b7d-4b8e-9a3c-1d2e3f4a5b6c";

    private static async Task<IAccountImageFeature> BindImagesAsync(ProviderAccountTestHost host, FakeServer fake)
    {
        var credential = new ServerAccountCredential(new Uri(Server + "/"), Key);
        var client = fake.Client(credential, "x-api-key");
        var account = await host.BindCredentialAsync(ProviderId, new("instance", "Immich"), credential, client, PhotosAccountAccess.Read);
        return Assert.IsAssignableFrom<IAccountImageFeature>(account.Features.Get<IAccountImageFeature>());
    }

    private static HttpResponseMessage Jpeg() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]) { Headers = { ContentType = new("image/jpeg") } }
    };

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddImmich());

    private static ICredentialAccountProvider Provider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountProvider>(host.Services.GetRequiredKeyedService<IAccountProvider>(ProviderId));

    private static Dictionary<string, string> Fields(string server, string key) => new()
    {
        ["server"] = server,
        ["key"] = key
    };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class FakeServer : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Urls { get; } = [];
        public List<string?> Keys { get; } = [];
        public string Version { get; init; } = """{"major":4,"minor":0,"patch":1,"prerelease":null,"featureLevel":1}""";
        public string Permissions { get; init; } = ReadPermissions;
        public string UserId { get; init; } = "synthetic-user";
        public Func<string, HttpResponseMessage>? Respond { get; init; }

        public HttpClient Client(ServerAccountCredential credential, string header) => new(this)
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { { header, credential.Authorization } }
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            Urls.Add(request.RequestUri.PathAndQuery);
            Keys.Add(request.Headers.TryGetValues("x-api-key", out var values) ? values.Single() : null);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            if (Respond is not null)
                return Task.FromResult(Respond(path));
            return Task.FromResult(path switch
            {
                _ when path.EndsWith("/api/server/version", StringComparison.Ordinal) => Json(Version),
                _ when path.EndsWith("/api/api-keys/me", StringComparison.Ordinal) =>
                    Json($$"""{"id":"key-id","name":"Taylor OS","permissions":{{Permissions}}}"""),
                _ when path.EndsWith("/api/users/me", StringComparison.Ordinal) =>
                    Json($$"""{"id":"{{UserId}}","name":"Private","email":"private@example.test"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        }
    }
}
