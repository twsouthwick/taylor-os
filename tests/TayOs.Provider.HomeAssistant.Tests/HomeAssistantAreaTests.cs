using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Home;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.HomeAssistant.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAssistantAreaTests
{
    private const string Server = "https://assistant.example.test/house";

    private const string Entities = """
        {"entity_categories":{"0":"config"},"entities":[
          {"ei":"sensor.kitchen_temperature","di":"device-kitchen","en":"Temperature","pl":"zha"},
          {"ei":"light.kitchen","di":"device-kitchen","ai":"porch","pl":"hue"},
          {"ei":"sensor.no_device","pl":"template"},
          {"ei":"sensor.unplaced","di":"device-unplaced"},
          {"ei":"lock.bedroom","di":"device-bedroom"}
        ]}
        """;

    private const string Devices = """
        [{"id":"device-kitchen","area_id":"kitchen","name":"Kitchen sensor","manufacturer":"Private"},
         {"id":"device-unplaced","area_id":null,"name":"Spare"},
         {"id":"device-bedroom","area_id":"bedroom","name":"Bedroom lock"}]
        """;

    private const string Areas = """
        [{"area_id":"kitchen","name":"Kitchen","floor_id":"ground"},
         {"area_id":"porch","name":"Porch"},
         {"area_id":"bedroom","name":"Bedroom"}]
        """;

    [Fact]
    public async Task AreasResolveThroughTheDeviceWithAnEntityOverrideAndOnlyForTheListedEntities()
    {
        // Arrange
        var server = new FakeHomeSocket(Entities, Devices, Areas);
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        var areas = await reader.ReadAreasAsync(["sensor.kitchen_temperature", "light.kitchen", "sensor.no_device",
            "sensor.unplaced", "sensor.missing"], default);

        // Assert
        Assert.Equal(new Dictionary<string, string>
        {
            ["sensor.kitchen_temperature"] = "Kitchen",
            ["light.kitchen"] = "Porch"
        }, areas);
    }

    [Theory]
    [InlineData("child-left", "Kitchen")]
    [InlineData("child-right", "Porch")]
    [InlineData("sensor-zigbee", null)]
    public async Task OnlyAChildDeviceWithoutItsOwnAreaUsesItsParentsAreaAndAHubIsNeverFollowed(string device, string? expected)
    {
        // Arrange
        var entities = $$"""
            {"entities":[{"ei":"sensor.entity","di":"{{device}}"}]}
            """;
        var devices = """
            [{"id":"child-left","parent_device_id":"speaker","area_id":null},
             {"id":"child-right","parent_device_id":"speaker","area_id":"porch"},
             {"id":"sensor-zigbee","via_device_id":"coordinator","area_id":null},
             {"id":"speaker","via_device_id":null,"area_id":"kitchen"},
             {"id":"coordinator","via_device_id":null,"area_id":"bedroom"}]
            """;
        var server = new FakeHomeSocket(entities, devices, Areas);
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        var areas = await reader.ReadAreasAsync(["sensor.entity"], default);

        // Assert
        Assert.Equal(expected, areas.GetValueOrDefault("sensor.entity"));
    }

    [Fact]
    public async Task ItLogsInThroughTheHostThenSendsOnlyTheThreeRegistryListsAndCloses()
    {
        // Arrange
        var server = new FakeHomeSocket(Entities, Devices, Areas);
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        await reader.ReadAreasAsync(["sensor.kitchen_temperature"], default);

        // Assert
        Assert.Equal(["api/websocket"], server.Opened);
        Assert.Equal([
            """{"type":"auth"} +access_token""",
            """{"id":1,"type":"config/entity_registry/list_for_display"}""",
            """{"id":2,"type":"config/device_registry/list"}""",
            """{"id":3,"type":"config/area_registry/list"}"""
        ], server.Sent);
        Assert.True(server.Disposed);
    }

    [Fact]
    public async Task ARejectedTokenRequiresReconnecting()
    {
        // Arrange
        var server = new FakeHomeSocket(Entities, Devices, Areas) { Auth = """{"type":"auth_invalid","message":"Invalid access"}""" };
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadAreasAsync(["light.kitchen"], default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, error.Failure);
        Assert.Equal(["""{"type":"auth"} +access_token"""], server.Sent);
        Assert.True(server.Disposed);
    }

    [Theory]
    [InlineData("""{"id":1,"type":"result","success":false,"error":{"code":"unauthorized"}}""")]
    [InlineData("""{"id":7,"type":"result","success":true,"result":{"entities":[]}}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":[]}""")]
    public async Task AFailedOrUnexpectedReplyIsIncomplete(string reply)
    {
        // Arrange
        var server = new FakeHomeSocket(Entities, Devices, Areas) { EntityReply = reply };
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadAreasAsync(["light.kitchen"], default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task ARegistryLongerThanItsBoundIsIncomplete()
    {
        // Arrange
        var devices = JsonSerializer.Serialize(Enumerable.Range(0, 5_001)
            .Select(index => new { id = $"device-{index}" }));
        var server = new FakeHomeSocket(Entities, devices, Areas);
        await using var host = CreateHost();
        var reader = await AreaReaderAsync(host, server);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadAreasAsync(["sensor.kitchen_temperature"], default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task NoAreaReaderIsBoundWithoutTheHostsSocketConnector()
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        var account = await BindAsync(host, null);

        // Assert
        Assert.Null(account.Features.Get<IHomeAreaReader>());
        Assert.NotNull(account.Features.Get<IHomeStateReader>());
    }

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddHomeAssistant());

    private static async Task<IHomeAreaReader> AreaReaderAsync(ProviderAccountTestHost host, FakeHomeSocket server)
    {
        var account = await BindAsync(host, server);
        return account.Features.Get<IHomeAreaReader>()!;
    }

    private static Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, ICredentialSocketConnector? sockets)
    {
        var credential = new ServerAccountCredential(new Uri(Server + "/"), "Bearer synthetic-token");
        var client = new HttpClient(new NoHttp()) { BaseAddress = credential.Address };
        return host.BindCredentialAsync("homeassistant", new("instance", "Home Assistant"), credential, client,
            HomeAccountAccess.Read, sockets: sockets);
    }

    private sealed class NoHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }

    /// <summary>
    /// Scripts Home Assistant's socket: auth, then one result per list command by its type. Credential sends are recorded with
    /// the property the host would write; the fake never holds a token.
    /// </summary>
    private sealed class FakeHomeSocket(string entities, string devices, string areas) : ICredentialSocketConnector, ICredentialSocket
    {
        private readonly Queue<string> _replies = new(["""{"type":"auth_required","ha_version":"2026.12.0"}"""]);

        public string Auth { get; init; } = """{"type":"auth_ok","ha_version":"2026.12.0"}""";
        public string? EntityReply { get; init; }
        public List<string> Opened { get; } = [];
        public List<string> Sent { get; } = [];
        public bool Disposed { get; private set; }

        public Task<ICredentialSocket> OpenAsync(string relativePath, CancellationToken ct)
        {
            Opened.Add(relativePath);
            return Task.FromResult<ICredentialSocket>(this);
        }

        public Task SendCredentialJsonAsync(JsonElement message, string credentialProperty, CancellationToken ct)
        {
            Sent.Add($"{message.GetRawText()} +{credentialProperty}");
            _replies.Enqueue(Auth);
            return Task.CompletedTask;
        }

        public Task SendJsonAsync(JsonElement message, CancellationToken ct)
        {
            Sent.Add(message.GetRawText());
            var id = message.GetProperty("id").GetInt32();
            _replies.Enqueue(message.GetProperty("type").GetString() switch
            {
                "config/entity_registry/list_for_display" => EntityReply ?? Result(id, entities),
                "config/device_registry/list" => Result(id, devices),
                "config/area_registry/list" => Result(id, areas),
                _ => """{"type":"result","success":false}"""
            });
            return Task.CompletedTask;
        }

        public Task<JsonElement?> ReceiveJsonAsync(CancellationToken ct) => Task.FromResult<JsonElement?>(
            _replies.TryDequeue(out var reply) ? JsonDocument.Parse(reply).RootElement.Clone() : null);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private static string Result(int id, string result) => $$"""{"id":{{id}},"type":"result","success":true,"result":{{result}}}""";
    }
}
