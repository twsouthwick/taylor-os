using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Media;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.Jellyfin.Tests;

[Trait("Category", "Unit")]
public sealed class JellyfinProviderTests
{
    private const string Server = "https://media.example.test/jellyfin";
    private const string Username = "synthetic-viewer";
    private const string Password = " synthetic-sign-in ";
    private const string Token = "synthetic-token";
    private const string ServerId = "481bad4b1636438788693b538dd4fb10";
    private const string UserId = "b33f1674-ac25-4637-8785-ef072672d412";
    private const string Episode = "7e0d1c3a-6a59-4d0c-9a3f-2f2f8a1b9c01";
    private const string Series = "0f4b6e0e-1d2c-4b8a-9a77-5c1f3d2e4b02";
    private const string Movie = "c3a5e7f1-2b4d-4f6a-8c0e-1a3b5c7d9e03";
    private const string Library = "9d8c7b6a-5f4e-4d3c-2b1a-0f9e8d7c6b04";

    [Fact]
    public async Task ExchangesThePasswordForAnAuthorizationTokenWithoutSavingSignInFields()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var client = Client(provider.Validate(Fields())!, async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"{Server}/Users/AuthenticateByName", request.RequestUri!.AbsoluteUri);
            Assert.Equal("MediaBrowser", request.Headers.Authorization?.Scheme);
            Assert.Matches("DeviceId=\"[a-f0-9]{32}\"", request.Headers.Authorization!.Parameter!);
            Assert.DoesNotContain("Token=", request.Headers.Authorization.Parameter);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(Username, payload.GetProperty("username").GetString());
            Assert.Equal(Password, payload.GetProperty("pw").GetString());
            return Json(new { AccessToken = Token });
        });

        // Act
        var saved = await provider.ExchangeAsync(client, Fields(), default);

        // Assert
        var credential = Assert.IsType<ServerAccountCredential>(saved);
        Assert.Equal($"{Server}/", credential.Address.AbsoluteUri);
        Assert.Contains($"Token=\"{Token}\"", credential.Authorization);
        Assert.DoesNotContain(Username, credential.Authorization);
        Assert.DoesNotContain(Password.Trim(), credential.Authorization);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task VerifiesTheTokenAndRequiresAnExplicitDecisionForAdministrators(bool? isAdministrator)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"{Server}/Users/Me", request.RequestUri!.AbsoluteUri);
            Assert.Contains($"Token=\"{Token}\"", request.Headers.Authorization?.Parameter);
            Assert.Null(request.Content);
            return Task.FromResult(Json(new { Id = UserId, ServerId, Policy = new { IsAdministrator = isAdministrator } }));
        });

        // Act
        var decision = await Provider(host).CheckAsync(client, MediaAccountAccess.Read, default);

        // Assert
        if (isAdministrator is null)
        {
            Assert.Null(decision);
            return;
        }

        ProviderAccount profile;
        if (isAdministrator.Value)
        {
            var confirm = Assert.IsType<CredentialVerification.Confirm>(decision);
            Assert.Contains("isn't limited to read access", confirm.Warning);
            Assert.DoesNotContain(Token, confirm.Warning);
            profile = confirm.Profile;
        }
        else
        {
            profile = Assert.IsType<CredentialVerification.Accepted>(decision).Profile;
        }

        Assert.Equal(new ProviderAccount($"{ServerId}:{Guid.Parse(UserId):N}", "Jellyfin"), profile);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    public async Task RejectedSignInRequiresNewCredentialsButServerDowntimeIsTemporary(
        HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var client = Client(provider.Validate(Fields())!,
            (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Password) }));

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(
            () => provider.ExchangeAsync(client, Fields(), default));

        // Assert
        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain(Password.Trim(), failure.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAJellyfinRowGetsAConnectionCheck(bool ownRow)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(CurrentUser()));

        // Act
        var account = await BindAsync(host, client, ownRow);

        // Assert
        Assert.Equal(ownRow, account.Features.Get<ICredentialConnectionCheck>() is not null);
    }

    [Fact]
    public async Task CheckingASavedTokenReadsTheCurrentUser()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<string>();
        using var client = Client(SavedToken(), (request, _) =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(CurrentUser());
        });
        var check = (await BindAsync(host, client)).Features.GetRequiredFeature<ICredentialConnectionCheck>();

        // Act
        var ok = await check.CheckAsync(default);

        // Assert
        Assert.True(ok);
        Assert.Equal(["GET /jellyfin/Users/Me"], requests);
    }

    [Fact]
    public async Task CheckingARejectedSavedTokenRequiresSigningInAgain()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var check = (await BindAsync(host, client)).Features.GetRequiredFeature<ICredentialConnectionCheck>();

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => check.CheckAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, failure.Failure);
    }

    [Fact]
    public async Task ContinueWatchingMapsProgressPostersAndAnOpenLinkOnTheOwnersServer()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<string>();
        using var client = Client(SavedToken(), (request, _) =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(Json(new
            {
                Items = new object[]
                {
                    new
                    {
                        Id = Episode, ServerId, Name = "Pilot", Type = "Episode", SeriesName = "Synthetic Show", SeriesId = Series,
                        SeriesPrimaryImageTag = "tag", ParentIndexNumber = 1, IndexNumber = 2, UserData = new { PlayedPercentage = 42.5 },
                        DateCreated = "2026-12-01T08:30:00.0000000Z"
                    },
                    new { Id = Movie, ServerId, Name = "Synthetic Movie", Type = "Movie", ProductionYear = 2024,
                        ImageTags = new Dictionary<string, string> { ["Primary"] = "tag" } },
                    new { Id = "not-a-guid", ServerId, Name = "Broken", Type = "Movie" }
                }
            }));
        });
        var reader = (await BindAsync(host, client)).Features.GetRequiredFeature<IMediaLibraryReader>();

        // Act
        var items = await reader.ReadContinueWatchingAsync(12, default);

        // Assert
        Assert.Equal([$"/jellyfin/UserItems/Resume?userId={Guid.Parse(UserId):N}&Limit=12&MediaTypes=Video&Fields=DateCreated,DateLastMediaAdded&EnableUserData=true&EnableImageTypes=Primary&ImageTypeLimit=1"],
            requests);
        Assert.Collection(items,
            episode =>
            {
                Assert.Equal((Guid.Parse(Episode).ToString("N"), "Pilot", MediaItemKind.Episode), (episode.Id, episode.Title, episode.Kind));
                Assert.Equal("Synthetic Show · S1 · E2", episode.Subtitle);
                Assert.Equal(0.425, episode.Progress);
                Assert.Equal(("Synthetic Show", 1, 2), (episode.SeriesName, episode.SeasonNumber, episode.EpisodeNumber));
                Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero), episode.AddedAt);
                Assert.Equal(Guid.Parse(Series).ToString("N"), episode.Poster?.Key);
                Assert.Equal($"{Server}/web/#/details?id={Guid.Parse(Episode):N}&serverId={ServerId}", episode.OpenUrl.AbsoluteUri);
            },
            movie =>
            {
                Assert.Equal(("2024", null), (movie.Subtitle, movie.Progress));
                Assert.Equal((null, null, null), (movie.SeriesName, movie.SeasonNumber, movie.EpisodeNumber));
                Assert.Equal(Guid.Parse(Movie).ToString("N"), movie.Poster?.Key);
            });
    }

    [Fact]
    public async Task RecentlyAddedListsOnlyVideoLibrariesAndAnEmptyLibraryHasNoTitles()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<string>();
        using var client = Client(SavedToken(), (request, _) =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("/UserViews", StringComparison.Ordinal)
                ? Json(new
                {
                    Items = new object[]
                    {
                        new { Id = Library, Name = "Movies", CollectionType = "movies" },
                        new { Id = Series, Name = "Music", CollectionType = "music" }
                    }
                })
                : Json(Array.Empty<object>()));
        });
        var reader = (await BindAsync(host, client)).Features.GetRequiredFeature<IMediaLibraryReader>();

        // Act
        var libraries = await reader.ReadLibrariesAsync(default);
        var recent = await reader.ReadRecentlyAddedAsync(libraries.Single().Id, 12, default);

        // Assert
        Assert.Equal(new MediaLibrary(Guid.Parse(Library).ToString("N"), "Movies"), Assert.Single(libraries));
        Assert.Empty(recent);
        Assert.Equal($"/jellyfin/Items/Latest?userId={Guid.Parse(UserId):N}&ParentId={Guid.Parse(Library):N}&Limit=12&GroupItems=true&Fields=DateCreated,DateLastMediaAdded&EnableUserData=true&EnableImageTypes=Primary&ImageTypeLimit=1",
            requests[1]);
    }

    [Fact]
    public async Task AGroupedSeriesIsDatedByItsNewestEpisode()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(Json(new object[]
        {
            new { Id = Series, Name = "Long-running show", Type = "Series", DateCreated = "2020-01-01T00:00:00Z",
                DateLastMediaAdded = "2026-12-30T07:00:00Z" }
        })));
        var reader = (await BindAsync(host, client)).Features.GetRequiredFeature<IMediaLibraryReader>();

        // Act
        var item = Assert.Single(await reader.ReadRecentlyAddedAsync(Guid.Parse(Library).ToString("N"), 12, default));

        // Assert
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 7, 0, 0, TimeSpan.Zero), item.AddedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.BadGateway, AccountProviderFailure.Transient)]
    [InlineData(HttpStatusCode.NotFound, AccountProviderFailure.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, AccountProviderFailure.Incomplete)]
    public async Task AnUnavailableServerOrRejectedTokenIsATypedFailure(HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Token) }));
        var reader = (await BindAsync(host, client)).Features.GetRequiredFeature<IMediaLibraryReader>();

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadContinueWatchingAsync(12, default));

        // Assert
        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain(Token, failure.Message);
    }

    [Fact]
    public async Task AnUnreadableListIsAFailureRatherThanAnEmptyList()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>not json</html>")
        }));
        var reader = (await BindAsync(host, client)).Features.GetRequiredFeature<IMediaLibraryReader>();

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadLibrariesAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, failure.Failure);
    }

    [Fact]
    public async Task PostersAreReadAsServerSizedPrimaryImagesAndOnlyForGuidKeys()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<string>();
        using var client = Client(SavedToken(), (request, _) =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        });
        var images = (await BindAsync(host, client)).Features.GetRequiredFeature<IAccountImageFeature>();

        // Act
        await using var poster = await images.OpenAsync(new(Guid.Parse(Movie).ToString("N")), default);
        var rejected = await images.OpenAsync(new("..%2FSystem%2FInfo"), default);

        // Assert
        Assert.NotNull(poster);
        Assert.Null(rejected);
        Assert.Equal([$"/jellyfin/Items/{Guid.Parse(Movie):N}/Images/Primary?fillHeight=300&quality=90"], requests);
    }

    private static ProviderAccountTestHost CreateHost() => new(builder => builder.AddJellyfin());

    private static ICredentialAccountExchange Provider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountExchange>(host.Services.GetRequiredKeyedService<IAccountProvider>("jellyfin"));

    private static Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, HttpClient client, bool ownRow = true) =>
        host.BindCredentialAsync("jellyfin", new($"{ServerId}:{Guid.Parse(UserId):N}", "Jellyfin"), SavedToken(), client,
            MediaAccountAccess.Read, ownRow);

    private static HttpResponseMessage CurrentUser() =>
        Json(new { Id = UserId, ServerId, Policy = new { IsAdministrator = false } });

    private static Dictionary<string, string> Fields() => new()
    {
        ["server"] = Server,
        ["username"] = Username,
        ["password"] = Password
    };

    private static ServerAccountCredential SavedToken() => new(new Uri($"{Server}/"), $"MediaBrowser Token=\"{Token}\"");

    private static HttpClient Client(ServerAccountCredential credential,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
        new(new FakeServer(respond))
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { Authorization = AuthenticationHeaderValue.Parse(credential.Authorization!) }
        };

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class FakeServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
}
