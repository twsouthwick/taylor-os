using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Home;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.HomeAssistant.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAssistantProviderTests
{
    private const string ProviderId = "homeassistant";
    private const string Server = "https://assistant.example.test/house";
    private const string Token = "synthetic-token-1";

    [Theory]
    [InlineData(CalendarAccountAccess.ReadId)]
    [InlineData(TasksAccountAccess.ReadId)]
    [InlineData(HomeAccountAccess.ReadId)]
    public async Task VerifiesOnlyTheStatusAndVersionWithTheSuppliedAuthenticatedClient(string area)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        var credential = Assert.IsType<ServerAccountCredential>(provider.Validate(Fields(Server, Token)));
        var fake = new FakeServer();
        using var client = fake.Client(credential);

        // Act
        var result = await provider.CheckAsync(client, new(area), default);

        // Assert
        var profile = Assert.IsType<CredentialVerification.Accepted>(result).Profile;
        Assert.Equal("Home Assistant", profile.DisplayName);
        Assert.DoesNotContain("assistant.example.test", profile.Id);
        Assert.Equal([(HttpMethod.Get, "/house/api/", $"Bearer {Token}"),
            (HttpMethod.Get, "/house/api/config", $"Bearer {Token}")], fake.Requests);
    }

    [Fact]
    public async Task RotatingTheTokenKeepsTheIdentityForTheSameNormalizedAddress()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var original = new FakeServer().Client(Assert.IsType<ServerAccountCredential>(provider.Validate(Fields(Server, Token))));
        var existing = await provider.VerifyAsync(original, HomeAccountAccess.Read, default);
        using var rotated = new FakeServer().Client(Assert.IsType<ServerAccountCredential>(
            provider.Validate(Fields("https://ASSISTANT.example.test:443/house/", "rotated-synthetic-token"))));

        // Act
        var updated = await provider.VerifyAsync(rotated, TasksAccountAccess.Read, default);

        // Assert
        Assert.NotNull(existing);
        Assert.NotNull(updated);
        Assert.Equal(existing.Id, updated.Id);
    }

    [Theory]
    [InlineData("https://assistant.example.test/?secret=1", Token)]
    [InlineData("https://user:secret@assistant.example.test/", Token)]
    [InlineData(Server, "synthetic\r\nheader")]
    public async Task RejectsAddressesAndTokensThatCannotSafelyBeSent(string server, string token)
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        var credential = Provider(host).Validate(Fields(server, token));

        // Assert
        Assert.Null(credential);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ReportsAnUnavailableOrRestartingServerAsTransient(HttpStatusCode? status)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = _ => status is { } code ? new(code) : throw new AccountProviderException(AccountProviderFailure.Transient)
        };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(
            () => Provider(host).CheckAsync(client, HomeAccountAccess.Read, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, failure.Failure);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task ARejectedSubmittedTokenReturnsASafeReason()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => new(HttpStatusCode.Unauthorized) };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var result = await Provider(host).CheckAsync(client, HomeAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains("rejected the access token", reason);
        Assert.DoesNotContain(Token, reason);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task DoesNotAcceptAHealthyStatusWithNoVersionInTheConfigResponse()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = path => path.EndsWith("/config", StringComparison.Ordinal) ? Json("""{"location_name":"Private"}""") : Status()
        };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var result = await Provider(host).CheckAsync(client, HomeAccountAccess.Read, default);

        // Assert
        Assert.Null(result);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CalendarAccountAccess.WriteId)]
    [InlineData(TasksAccountAccess.WriteId)]
    public async Task DoesNotContactTheServerWithoutAnAllowedGrant(string? area)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));
        var access = area is null ? ConnectedAccountAccess.None : HomeAccountAccess.Read | new ConnectedAccountAccess(area);

        // Act
        var result = await Provider(host).CheckAsync(client, access, default);

        // Assert
        Assert.Null(result);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task OnlyAnOwnedProviderRowWithSelectedAccessBindsTheSavedConnectionCheck(
        bool matchingProvider, bool selected, bool canCheck)
    {
        // Arrange
        await using var host = CreateHost();
        var credential = new ServerAccountCredential(new Uri(Server + "/"), $"Bearer {Token}");
        var fake = new FakeServer();
        using var client = fake.Client(credential);

        // Act
        var account = await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, client,
            selected ? HomeAccountAccess.Read : ConnectedAccountAccess.None, matchingProvider: matchingProvider);

        // Assert
        Assert.Equal(canCheck, account.Features.Get<ICredentialConnectionCheck>() is not null);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OnlyHomeReadAccessBindsTheEntityCatalogAndStateReader(bool homeRead, bool bound)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();

        // Act
        var account = await BindAsync(host, fake, homeRead ? HomeAccountAccess.Read : CalendarAccountAccess.Read | TasksAccountAccess.Read);

        // Assert
        Assert.Equal(bound, account.Features.Get<IHomeEntityCatalog>() is not null);
        Assert.Equal(bound, account.Features.Get<IHomeStateReader>() is not null);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task SearchReturnsOnlyTheIdNameAndDomainOfMatchesUpToTheLimit()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = _ => Json("""
                [
                  {"entity_id":"sensor.kitchen_temperature","state":"21.5","attributes":{"friendly_name":"Kitchen temperature","unit_of_measurement":"°C","latitude":47.6}},
                  {"entity_id":"light.hall","state":"on","attributes":{"friendly_name":"Hall"}},
                  {"entity_id":"Bad.ID","state":"on","attributes":{"friendly_name":"Kitchen bad"}},
                  {"entity_id":"switch.kitchen_fan","state":"off","attributes":{}},
                  {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen light"}}
                ]
                """)
        };
        var catalog = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeEntityCatalog>()!;

        // Act
        var matches = await catalog.SearchAsync("KITCHEN", 2, default);

        // Assert
        Assert.Equal([new HomeEntityInfo("sensor.kitchen_temperature", "Kitchen temperature", "sensor", HomeEntitySensitivity.None),
            new HomeEntityInfo("switch.kitchen_fan", "switch.kitchen_fan", "switch", HomeEntitySensitivity.None)], matches);
        Assert.Equal([(HttpMethod.Get, "/house/api/states", $"Bearer {Token}")], fake.Requests);
    }

    [Theory]
    [InlineData("person.alex", null, HomeEntitySensitivity.Presence)]
    [InlineData("device_tracker.phone", null, HomeEntitySensitivity.Presence)]
    [InlineData("zone.home", null, HomeEntitySensitivity.Presence)]
    [InlineData("binary_sensor.office", "occupancy", HomeEntitySensitivity.Presence)]
    [InlineData("binary_sensor.hall", "presence", HomeEntitySensitivity.Presence)]
    [InlineData("binary_sensor.door", "door", HomeEntitySensitivity.None)]
    [InlineData("camera.porch", null, HomeEntitySensitivity.Camera)]
    [InlineData("sensor.power", "power", HomeEntitySensitivity.None)]
    public async Task DescribingAnEntityClassifiesPeoplePresenceAndCamerasAsPrivate(string entityId, string? deviceClass,
        HomeEntitySensitivity sensitivity)
    {
        // Arrange
        await using var host = CreateHost();
        var attributes = deviceClass is null ? "{}" : $$"""{"device_class":"{{deviceClass}}"}""";
        var fake = new FakeServer { Respond = _ => Json($$"""{"entity_id":"{{entityId}}","state":"on","attributes":{{attributes}}}""") };
        var catalog = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeEntityCatalog>()!;

        // Act
        var entity = await catalog.FindAsync(entityId, default);

        // Assert
        Assert.Equal(sensitivity, entity!.Sensitivity);
        Assert.Equal([(HttpMethod.Get, $"/house/api/states/{entityId}", $"Bearer {Token}")], fake.Requests);
    }

    [Theory]
    [InlineData("person.alex", "home", null, HomeReadingKind.Home)]
    [InlineData("person.alex", "Work", null, HomeReadingKind.Away)]
    [InlineData("device_tracker.phone", "not_home", null, HomeReadingKind.Away)]
    [InlineData("zone.home", "2", null, HomeReadingKind.Home)]
    [InlineData("zone.home", "0", null, HomeReadingKind.Away)]
    [InlineData("binary_sensor.office", "on", "occupancy", HomeReadingKind.Home)]
    [InlineData("binary_sensor.office", "off", "occupancy", HomeReadingKind.Away)]
    [InlineData("binary_sensor.office", "unavailable", "occupancy", HomeReadingKind.Unavailable)]
    [InlineData("person.alex", "unavailable", null, HomeReadingKind.Unavailable)]
    public async Task PresenceReadingsAreOnlyHomeAwayOrUnavailable(string entityId, string state, string? deviceClass,
        HomeReadingKind kind)
    {
        // Arrange
        await using var host = CreateHost();
        var deviceClassJson = deviceClass is null ? "" : $$""","device_class":"{{deviceClass}}" """;
        var fake = new FakeServer
        {
            Respond = _ => Json($$$"""
                {"entity_id":"{{{entityId}}}","state":"{{{state}}}","last_changed":"2026-12-30T17:00:00+00:00",
                 "attributes":{"friendly_name":"Alex","latitude":47.6,"longitude":-122.3,"unit_of_measurement":"m"{{{deviceClassJson}}}}}
                """)
        };
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var reading = await reader.ReadAsync(entityId, default);

        // Assert
        Assert.Equal(new HomeEntityReading(kind) { Sensitivity = HomeEntitySensitivity.Presence }, reading);
        Assert.Equal([(HttpMethod.Get, $"/house/api/states/{entityId}", $"Bearer {Token}")], fake.Requests);
    }

    [Theory]
    [InlineData("streaming", HomeReadingKind.Value, "streaming")]
    [InlineData("unavailable", HomeReadingKind.Unavailable, null)]
    public async Task ACameraReadingStaysSensitiveEvenWhenUnavailable(string state, HomeReadingKind kind, string? value)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = _ => Json($$$"""
                {"entity_id":"camera.porch","state":"{{{state}}}","attributes":{"access_token":"synthetic-private","unit_of_measurement":"m"}}
                """)
        };
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var reading = await reader.ReadAsync("camera.porch", default);

        // Assert
        Assert.Equal(new HomeEntityReading(kind, value) { Sensitivity = HomeEntitySensitivity.Camera }, reading);
        Assert.Equal([(HttpMethod.Get, "/house/api/states/camera.porch", $"Bearer {Token}")], fake.Requests);
    }

    [Fact]
    public async Task AValueReadingKeepsItsStateUnitAndLastChange()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = _ => Json("""
                {"entity_id":"sensor.kitchen","state":"21.5","last_changed":"2026-12-30T17:00:00+00:00",
                 "attributes":{"friendly_name":"Kitchen","unit_of_measurement":"°C"}}
                """)
        };
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var reading = await reader.ReadAsync("sensor.kitchen", default);

        // Assert
        Assert.Equal(new HomeEntityReading(HomeReadingKind.Value, "21.5", "°C",
            new DateTimeOffset(2026, 12, 30, 17, 0, 0, TimeSpan.Zero)), reading);
    }

    [Fact]
    public async Task AnEntityTheServerDoesNotHaveReadsAsUnavailable()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => new(HttpStatusCode.NotFound) };
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var reading = await reader.ReadAsync("sensor.kitchen", default);

        // Assert
        Assert.Equal(HomeEntityReading.Unavailable, reading);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    [InlineData(HttpStatusCode.Forbidden, AccountProviderFailure.Incomplete)]
    public async Task ServerFailuresAreReportedWithoutTheResponse(HttpStatusCode status, AccountProviderFailure failure)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => new(status) { Content = new StringContent("secret server detail") } };
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadAsync("sensor.kitchen", default));

        // Assert
        Assert.Equal(failure, error.Failure);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task AnInvalidEntityIdIsNeverRequested()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var reader = (await BindAsync(host, fake, HomeAccountAccess.Read)).Features.Get<IHomeStateReader>()!;

        // Act
        var reading = await reader.ReadAsync("sensor.kitchen/../../config", default);

        // Assert
        Assert.Equal(HomeEntityReading.Unavailable, reading);
        Assert.Empty(fake.Requests);
    }

    private static async Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, FakeServer fake, ConnectedAccountAccess access)
    {
        var credential = new ServerAccountCredential(new Uri(Server + "/"), $"Bearer {Token}");
        return await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, fake.Client(credential), access);
    }

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddHomeAssistant());

    private static ICredentialAccountProvider Provider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountProvider>(host.Services.GetRequiredKeyedService<IAccountProvider>(ProviderId));

    private static Dictionary<string, string> Fields(string server, string token) => new()
    {
        ["server"] = server,
        ["token"] = token
    };

    private static HttpResponseMessage Status() => Json("""{"message":"API running."}""");

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class FakeServer : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Authorization)> Requests { get; } = [];
        public Func<string, HttpResponseMessage> Respond { get; init; } = path =>
            path.EndsWith("/config", StringComparison.Ordinal) ? Json("""{"version":"2026.12.0","location_name":"Private"}""") : Status();

        public HttpClient Client(ServerAccountCredential credential) => new(this)
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { Authorization = AuthenticationHeaderValue.Parse(credential.Authorization!) }
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Headers.Authorization?.ToString()));
            return Task.FromResult(Respond(path));
        }
    }
}
