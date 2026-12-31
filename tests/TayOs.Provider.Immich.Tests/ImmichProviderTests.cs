using System.Net;
using System.Text.Json.Nodes;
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
        Assert.Equal(matchingProvider, account.Features.Get<IPhotoMemoriesFeature>() is not null);
        Assert.Equal(matchingProvider, account.Features.Get<IPhotoLibraryFeature>() is not null);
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

    [Fact]
    public async Task MemoriesReadOnlyOnThisDayPhotosThatImmichShowsWithoutPeopleOrPlaces()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Json(MemoriesJson) };
        var memories = (await BindAsync(host, fake)).Features.Get<IPhotoMemoriesFeature>()!;

        // Act
        var result = await memories.ReadOnThisDayAsync(new DateOnly(2026, 12, 30), default);

        // Assert
        Assert.Equal(["/immich/api/memories?for=2026-12-30&type=on_this_day&isTrashed=false"], fake.Urls);
        Assert.Equal([Key], fake.Keys);
        Assert.Collection(result,
            memory =>
            {
                Assert.Equal(2024, memory.Year);
                Assert.Equal([new MemoryPhoto(Asset, "1QcSHQRnh493V4dIh4eXh1h4kJUI")], memory.Photos);
            },
            memory =>
            {
                Assert.Equal(2019, memory.Year);
                Assert.Equal([new MemoryPhoto(ArchivedAsset)], memory.Photos);
            });
        var text = string.Join(" ", result.SelectMany(memory => memory.Photos).Select(photo => photo.ToString()));
        Assert.DoesNotContain("Alex", text);
        Assert.DoesNotContain("Seattle", text);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.TooManyRequests, AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.BadGateway, AccountProviderFailure.Transient)]
    [InlineData(HttpStatusCode.NotFound, AccountProviderFailure.Transient)]
    public async Task MemoryFailuresMapToProviderFailures(HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        await using var host = CreateHost();
        var memories = (await BindAsync(host, new FakeServer { Respond = _ => new(status) })).Features.Get<IPhotoMemoriesFeature>()!;

        // Act
        var failure = await Record.ExceptionAsync(() => memories.ReadOnThisDayAsync(new DateOnly(2026, 12, 30), default));

        // Assert
        Assert.Equal(expected, Assert.IsType<AccountProviderException>(failure).Failure);
    }

    [Theory]
    [InlineData(Server, Asset, $"https://photos.example.test/immich/photos/{Asset}")]
    [InlineData("http://immich.local:2283", Asset, null)]
    [InlineData(Server, "../server/version", null)]
    public async Task WebLinksOpenAnAssetOnlyOnAnHttpsServer(string server, string key, string? expected)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var memories = (await BindAsync(host, fake, server)).Features.Get<IPhotoMemoriesFeature>()!;

        // Act
        var link = memories.WebLink(key);

        // Assert
        Assert.Equal(expected, link?.AbsoluteUri);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task AlbumsReadOnlyTheirNameCountAndCover()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Json(AlbumsJson) };
        var library = (await BindAsync(host, fake)).Features.Get<IPhotoLibraryFeature>()!;

        // Act
        var albums = await library.ListAlbumsAsync(default);

        // Assert
        Assert.Equal(["/immich/api/albums"], fake.Urls);
        Assert.Equal([new PhotoAlbum(Album, "Summer", 12, Asset), new PhotoAlbum(EmptyAlbum, "Empty", 0)], albums);
        Assert.DoesNotContain("Alex", string.Join(" ", albums));
    }

    [Fact]
    public async Task RecentPhotosAskForShownAssetsNewestFirstWithoutExifOrPeople()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Json(SearchJson) };
        var library = (await BindAsync(host, fake)).Features.Get<IPhotoLibraryFeature>()!;

        // Act
        var page = await library.ReadPageAsync(PhotoCollection.Recent, "next-1", 60, default);

        // Assert
        Assert.Equal(["/immich/api/search/metadata"], fake.Urls);
        var body = JsonNode.Parse(fake.Bodies.Single())!;
        Assert.Equal(60, (int)body["size"]!);
        Assert.Equal("next-1", (string)body["cursor"]!);
        Assert.False((bool)body["withExif"]!);
        Assert.False((bool)body["withPeople"]!);
        Assert.Equal("""{"field":"fileCreatedAt","direction":"desc"}""", body["orderBy"]!.ToJsonString());
        Assert.Equal("""{"visibility":{"in":["timeline","archive"]}}""", body["filter"]!.ToJsonString());
        Assert.Equal(
            [
                new PhotoItem(Asset, PhotoKind.Photo, new DateOnly(2025, 7, 4), "1QcSHQRnh493V4dIh4eXh1h4kJUI"),
                new PhotoItem(ArchivedAsset, PhotoKind.Video, new DateOnly(2024, 1, 2))
            ],
            page.Items);
        Assert.Equal("next-2", page.NextCursor);
        Assert.DoesNotContain("Seattle", string.Join(" ", page.Items));
    }

    [Fact]
    public async Task AnAlbumPageFiltersToTheAlbumAndLeavesOutLockedAndHiddenAssets()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => Json("""{"assets":{"items":[],"nextCursor":null}}""") };
        var library = (await BindAsync(host, fake)).Features.Get<IPhotoLibraryFeature>()!;

        // Act
        var page = await library.ReadPageAsync(PhotoCollection.Album(Album), null, 60, default);

        // Assert
        var body = JsonNode.Parse(fake.Bodies.Single())!;
        Assert.Null(body["cursor"]);
        Assert.Equal($$$"""{"albumIds":{"any":["{{{Album}}}"]},"visibility":{"notIn":["locked","hidden"]}}""", body["filter"]!.ToJsonString());
        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task AnAlbumIdThatIsNotAUuidNeverReachesTheServer()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var library = (await BindAsync(host, fake)).Features.Get<IPhotoLibraryFeature>()!;
        fake.Requests.Clear();

        // Act
        var failure = await Record.ExceptionAsync(() => library.ReadPageAsync(PhotoCollection.Album("../users/me"), null, 60, default));

        // Assert
        Assert.Equal(AccountProviderFailure.NotFound, Assert.IsType<AccountProviderException>(failure).Failure);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.TooManyRequests, AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.BadRequest, AccountProviderFailure.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    public async Task LibraryFailuresMapToProviderFailures(HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        await using var host = CreateHost();
        var library = (await BindAsync(host, new FakeServer { Respond = _ => new(status) })).Features.Get<IPhotoLibraryFeature>()!;

        // Act
        var failure = await Record.ExceptionAsync(() => library.ReadPageAsync(PhotoCollection.Recent, null, 60, default));

        // Assert
        Assert.Equal(expected, Assert.IsType<AccountProviderException>(failure).Failure);
    }

    [Theory]
    [InlineData(Server, Album, $"https://photos.example.test/immich/albums/{Album}")]
    [InlineData("http://immich.local:2283", Album, null)]
    [InlineData(Server, "../server/version", null)]
    public async Task AlbumLinksOpenAnAlbumOnlyOnAnHttpsServer(string server, string albumId, string? expected)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var library = (await BindAsync(host, fake, server)).Features.Get<IPhotoLibraryFeature>()!;
        fake.Requests.Clear();

        // Act
        var link = library.AlbumLink(albumId);

        // Assert
        Assert.Equal(expected, link?.AbsoluteUri);
        Assert.Empty(fake.Requests);
    }

    private const string Album = "7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";
    private const string EmptyAlbum = "8b9c0d1e-2f3a-4b4c-9d5e-6f7a8b9c0d1e";

    // Synthetic albums with owners, shared users and descriptions the provider must not read, plus a malformed album.
    private const string AlbumsJson = $$$"""
        [
          {"id":"{{{Album}}}","albumName":"Summer","assetCount":12,"albumThumbnailAssetId":"{{{Asset}}}",
           "description":"Trip with Alex","owner":{"name":"Alex","email":"alex@example.test"},"albumUsers":[{"user":{"name":"Alex"}}]},
          {"id":"{{{EmptyAlbum}}}","albumName":"Empty","assetCount":-3,"albumThumbnailAssetId":null},
          {"id":"not-a-uuid","albumName":"Bad","assetCount":1},
          {"id":"9c0d1e2f-3a4b-4c5d-8e6f-7a8b9c0d1e2f","assetCount":1}
        ]
        """;

    // Synthetic search results: a photo taken on a July 4 evening west of UTC (so its UTC time is July 5) with EXIF and
    // people, an archived video with only its UTC time, and locked, hidden, trashed, audio and malformed assets.
    private const string SearchJson = $$$"""
        {"albums":{"items":[]},"assets":{"nextCursor":"next-2","items":[
          {"id":"{{{Asset}}}","type":"IMAGE","visibility":"timeline","isTrashed":false,"fileCreatedAt":"2025-07-05T02:00:00.000Z","localDateTime":"2025-07-04T19:00:00.000Z",
           "thumbhash":"1QcSHQRnh493V4dIh4eXh1h4kJUI","people":[{"name":"Alex"}],"exifInfo":{"city":"Seattle"},"originalFileName":"alex.jpg"},
          {"id":"{{{ArchivedAsset}}}","type":"VIDEO","visibility":"archive","isTrashed":false,"fileCreatedAt":"2024-01-02T08:00:00.000Z"},
          {"id":"11111111-1111-4111-8111-111111111111","type":"IMAGE","visibility":"locked","isTrashed":false},
          {"id":"22222222-2222-4222-8222-222222222222","type":"IMAGE","visibility":"hidden","isTrashed":false},
          {"id":"33333333-3333-4333-8333-333333333333","type":"IMAGE","visibility":"timeline","isTrashed":true},
          {"id":"44444444-4444-4444-8444-444444444444","type":"AUDIO","visibility":"timeline","isTrashed":false},
          {"id":"not-a-uuid","type":"IMAGE","visibility":"timeline","isTrashed":false}]
        }}
        """;

    private const string ArchivedAsset = "0b5f7a90-6f0c-4f5b-8f1e-2c3d4e5f6a7b";

    // Synthetic memories: one shown photo with people and places, plus locked, hidden, trashed and malformed photos and a
    // birthday memory that names a person.
    private const string MemoriesJson = $$$"""
        [
          {"id":"m1","type":"on_this_day","isTrashed":false,"data":{"year":2024},"assets":[
            {"id":"{{{Asset}}}","visibility":"timeline","isTrashed":false,"thumbhash":"1QcSHQRnh493V4dIh4eXh1h4kJUI",
             "people":[{"name":"Alex"}],"exifInfo":{"city":"Seattle","latitude":47.6}},
            {"id":"11111111-1111-4111-8111-111111111111","visibility":"locked","isTrashed":false},
            {"id":"22222222-2222-4222-8222-222222222222","visibility":"hidden","isTrashed":false},
            {"id":"33333333-3333-4333-8333-333333333333","visibility":"timeline","isTrashed":true},
            {"id":"not-a-uuid","visibility":"timeline","isTrashed":false}]},
          {"id":"m2","type":"birthday","isTrashed":false,"data":{"year":2023,"personName":"Alex"},"assets":[
            {"id":"44444444-4444-4444-8444-444444444444","visibility":"timeline","isTrashed":false}]},
          {"id":"m3","type":"on_this_day","isTrashed":true,"data":{"year":2022},"assets":[
            {"id":"55555555-5555-4555-8555-555555555555","visibility":"timeline","isTrashed":false}]},
          {"id":"m4","type":"on_this_day","isTrashed":false,"data":{"year":2019},"assets":[
            {"id":"{{{ArchivedAsset}}}","visibility":"archive","isTrashed":false,"thumbhash":"not a placeholder!"}]}
        ]
        """;

    private static async Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, FakeServer fake, string server = Server)
    {
        var credential = new ServerAccountCredential(new Uri(server + "/"), Key);
        var client = fake.Client(credential, "x-api-key");
        return await host.BindCredentialAsync(ProviderId, new("instance", "Immich"), credential, client, PhotosAccountAccess.Read);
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
        public List<string> Bodies { get; } = [];
        public string Version { get; init; } = """{"major":4,"minor":0,"patch":1,"prerelease":null,"featureLevel":1}""";
        public string Permissions { get; init; } = ReadPermissions;
        public string UserId { get; init; } = "synthetic-user";
        public Func<string, HttpResponseMessage>? Respond { get; init; }

        public HttpClient Client(ServerAccountCredential credential, string header) => new(this)
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { { header, credential.Authorization } }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            Urls.Add(request.RequestUri.PathAndQuery);
            Keys.Add(request.Headers.TryGetValues("x-api-key", out var values) ? values.Single() : null);
            // Searching is Immich's only read that takes a body; everything else is a GET.
            Assert.Equal(path.EndsWith("/api/search/metadata", StringComparison.Ordinal) ? HttpMethod.Post : HttpMethod.Get, request.Method);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            Assert.Null(request.Headers.Authorization);
            if (Respond is not null)
                return Respond(path);
            return (path switch
            {
                _ when path.EndsWith("/api/server/version", StringComparison.Ordinal) => Json(Version),
                _ when path.EndsWith("/api/api-keys/me", StringComparison.Ordinal) =>
                    Json($$"""{"id":"key-id","name":"Taylor OS","permissions":{{Permissions}}}"""),
                _ when path.EndsWith("/api/users/me", StringComparison.Ordinal) =>
                    Json($$"""{"id":"{{UserId}}","name":"Private","email":"private@example.test"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            })!;
        }
    }
}
