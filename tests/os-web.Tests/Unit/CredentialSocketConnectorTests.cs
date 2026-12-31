using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CredentialSocketConnectorTests
{
    private const string Token = "synthetic-socket-token";
    private const string Pin = "192.168.10.15";
    private static readonly Uri PrivateServer = new("http://server.lan:8123/");

    [Fact]
    public async Task APinnedSocketDialsTheConfirmedAddressAndUpgradesWithoutTheCredential()
    {
        // Arrange
        await using var server = new SocketServer(async socket =>
        {
            var received = await socket.ReceiveTextAsync();
            await socket.SendTextAsync(received);
        });
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var hello = JsonDocument.Parse("""{"type":"hello"}""");

        // Act
        await socket.SendJsonAsync(hello.RootElement, default);
        var reply = await socket.ReceiveJsonAsync(default);

        // Assert
        Assert.Equal("hello", reply!.Value.GetProperty("type").GetString());
        Assert.Equal(new IPEndPoint(IPAddress.Parse(Pin), 8123), Assert.Single(server.Dials));
        Assert.Equal(0, server.Lookups);
        Assert.StartsWith("GET /api/websocket HTTP/1.1", server.Upgrade);
        Assert.DoesNotContain(Token, server.Upgrade);
        Assert.DoesNotContain("Authorization", server.Upgrade, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheHostWritesTheStoredCredentialIntoTheNamedProperty()
    {
        // Arrange
        string? sent = null;
        await using var server = new SocketServer(async socket => sent = await socket.ReceiveTextAsync());
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var auth = JsonDocument.Parse("""{"type":"auth"}""");

        // Act
        await socket.SendCredentialJsonAsync(auth.RootElement, "access_token", default);
        await server.Completed;

        // Assert
        Assert.Equal($$"""{"type":"auth","access_token":"{{Token}}"}""", sent);
    }

    [Theory]
    [InlineData("""{"echo":"synthetic-socket-token"}""")]
    [InlineData("""{"echo":"synthetic\u002Dsocket\u002Dtoken"}""")]
    [InlineData("""{"synthetic-socket-token":1}""")]
    public async Task AMessageThatEchoesTheCredentialIsRefused(string echo)
    {
        // Arrange
        await using var server = new SocketServer(async socket =>
        {
            await socket.ReceiveTextAsync();
            await socket.SendTextAsync(echo);
        });
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var auth = JsonDocument.Parse("""{"type":"auth"}""");
        await socket.SendCredentialJsonAsync(auth.RootElement, "access_token", default);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => socket.ReceiveJsonAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task AGreetingThatCarriesTheCredentialBeforeAuthenticationIsRefused()
    {
        // Arrange
        await using var server = new SocketServer(socket => socket.SendTextAsync($$"""{"type":"auth_required","echo":"{{Token}}"}"""));
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => socket.ReceiveJsonAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task EverySendRechecksTheConnection()
    {
        // Arrange
        var changed = false;
        await using var server = new SocketServer(socket => socket.ReceiveTextAsync());
        var connector = server.Connector(new FakeTimeProvider(),
            _ => changed ? throw new AccountProviderException(AccountProviderFailure.ConnectionChanged) : Task.CompletedTask);
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var request = JsonDocument.Parse("""{"type":"get_states"}""");
        changed = true;

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => socket.SendJsonAsync(request.RootElement, default));

        // Assert
        Assert.Equal(AccountProviderFailure.ConnectionChanged, error.Failure);
    }

    [Theory]
    [InlineData("""{"type":"auth","access_token":"mine"}""", "access_token")]
    [InlineData("""["not","an","object"]""", "access_token")]
    [InlineData("""{"type":"auth"}""", "access token")]
    public async Task ACredentialMessageMustBeAnObjectWithoutTheCredentialProperty(string json, string property)
    {
        // Arrange
        await using var server = new SocketServer(socket => socket.ReceiveTextAsync());
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var message = JsonDocument.Parse(json);

        // Act
        var error = await Record.ExceptionAsync(() => socket.SendCredentialJsonAsync(message.RootElement, property, default));

        // Assert
        Assert.IsType<ArgumentException>(error);
    }

    [Fact]
    public async Task AMessageOverTheCapIsRefused()
    {
        // Arrange
        var oversized = "\"" + new string('a', CredentialSocketConnector.MaxMessageBytes) + "\"";
        await using var server = new SocketServer(socket => socket.SendTextAsync(oversized));
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => socket.ReceiveJsonAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task TheTotalDeadlineEndsASilentSocketAsUnavailable()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        await using var server = new SocketServer(_ => Task.Delay(Timeout.Infinite));
        var connector = server.Connector(clock);
        await using var socket = await connector.OpenAsync("api/websocket", default);
        var receiving = socket.ReceiveJsonAsync(default);

        // Act
        clock.Advance(CredentialAccountHttp.Timeout);
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => receiving.WaitAsync(TimeSpan.FromSeconds(10)));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, error.Failure);
    }

    [Fact]
    public async Task CallerCancellationIsReportedAsCancellation()
    {
        // Arrange
        await using var server = new SocketServer(_ => Task.Delay(Timeout.Infinite));
        var connector = server.Connector(new FakeTimeProvider());
        await using var socket = await connector.OpenAsync("api/websocket", default);
        using var cancellation = new CancellationTokenSource();
        var receiving = socket.ReceiveJsonAsync(cancellation.Token);

        // Act
        await cancellation.CancelAsync();
        var error = await Record.ExceptionAsync(() => receiving.WaitAsync(TimeSpan.FromSeconds(10)));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task ABlockedDestinationIsReportedAsForHttp()
    {
        // Arrange
        var network = new CredentialPrivateNetwork(new() { Enabled = true }, (_, _) => ValueTask.FromResult(new[] { IPAddress.Parse(Pin) }),
            (_, _) => throw new DestinationBlockedException("blocked"));
        var http = new CredentialAccountHttp(new NoPublicTransport(), new FakeTimeProvider(), network);
        var connector = http.CreateSocketConnector(Credential(), _ => Task.CompletedTask, false, _ => Task.CompletedTask, null);

        // Act
        var error = await Record.ExceptionAsync(() => connector.OpenAsync("api/websocket", default));

        // Assert
        Assert.IsType<DestinationBlockedException>(error);
    }

    [Theory]
    [InlineData("10.0.0.5", "api/websocket", AccountProviderFailure.ReconnectRequired)]
    [InlineData(Pin, "http://other.lan:8123/api/websocket", AccountProviderFailure.Incomplete)]
    [InlineData(Pin, "//other.lan/api/websocket", AccountProviderFailure.Incomplete)]
    public async Task APinOutsideThePolicyOrAnotherOriginIsNotDialed(string pin, string path, AccountProviderFailure expected)
    {
        // Arrange
        var dials = 0;
        var network = new CredentialPrivateNetwork(new() { Enabled = true, AllowedRanges = ["192.168.10.0/24"] }, null, (_, _) =>
        {
            dials++;
            throw new InvalidOperationException("The socket must not dial.");
        });
        var http = new CredentialAccountHttp(new NoPublicTransport(), new FakeTimeProvider(), network);
        var connector = http.CreateSocketConnector(Credential() with { ConfirmedAddress = pin }, _ => Task.CompletedTask, false,
            _ => Task.CompletedTask, null);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => connector.OpenAsync(path, default));

        // Assert
        Assert.Equal(expected, error.Failure);
        Assert.Equal(0, dials);
    }

    [Fact]
    public async Task A401OnUpgradeMarksTheCredentialRejected()
    {
        // Arrange
        var rejected = 0;
        var upgrades = new ConcurrentQueue<Uri>();
        var transport = new ResponseTransport(request =>
        {
            upgrades.Enqueue(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var http = new CredentialAccountHttp(new PublicTransport(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var credential = new ServerAccountCredential(new Uri("https://server.example.test/"), $"Bearer {Token}");
        var connector = http.CreateSocketConnector(credential, _ => { rejected++; return Task.CompletedTask; }, false,
            _ => Task.CompletedTask, null);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => connector.OpenAsync("api/websocket", default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, error.Failure);
        Assert.Equal(1, rejected);
        var upgrade = Assert.Single(upgrades);
        Assert.Equal(("server.example.test", "/api/websocket"), (upgrade.Host, upgrade.AbsolutePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.NotFound, AccountProviderFailure.Incomplete)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    public async Task OtherUpgradeRefusalsKeepTheirProviderFailure(HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        var rejected = 0;
        var transport = new ResponseTransport(_ => new HttpResponseMessage(status));
        var http = new CredentialAccountHttp(new PublicTransport(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var credential = new ServerAccountCredential(new Uri("https://server.example.test/"), $"Bearer {Token}");
        var connector = http.CreateSocketConnector(credential, _ => { rejected++; return Task.CompletedTask; }, false,
            _ => Task.CompletedTask, null);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => connector.OpenAsync("api/websocket", default));

        // Assert
        Assert.Equal(expected, error.Failure);
        Assert.Equal(0, rejected);
    }

    [Fact]
    public async Task ProviderLinksSeeTheConnectorOnlyWhileTheyRun()
    {
        // Arrange
        var connector = new CredentialAccountHttp(new NoPublicTransport(), new FakeTimeProvider(), new CredentialPrivateNetwork())
            .CreateSocketConnector(Credential(), _ => Task.CompletedTask, false, _ => Task.CompletedTask, null);
        var account = new ConnectedAccount("home", new("synthetic", "Synthetic"), "Home", new FeatureCollection(),
            new CancellationChangeToken(CancellationToken.None));
        var grant = new AccountGrant("home", "synthetic", "id", Guid.NewGuid(), CalendarAccountAccess.Read, null, Credential(), false);
        var context = new AccountFeatureContext(account, grant, null, null, null!, null!, false) { Socket = connector };
        ICredentialSocketConnector? seen = null;

        // Act
        await new CredentialSocketLink().AddFeaturesAsync(context, () =>
        {
            seen = account.Features.Get<ICredentialSocketConnector>();
            return ValueTask.CompletedTask;
        }, default);

        // Assert
        Assert.Same(connector, seen);
        Assert.Null(account.Features.Get<ICredentialSocketConnector>());
    }

    private static ServerAccountCredential Credential() =>
        new(PrivateServer, $"Bearer {Token}") { ConfirmedAddress = Pin };

    private sealed class NoPublicTransport : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => throw new InvalidOperationException("Unexpected public transport.");
    }

    private sealed class PublicTransport(HttpMessageHandler handler) : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => handler;
    }

    private sealed class ResponseTransport(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(response(request));
    }

    /// <summary>A loopback WebSocket server that every pinned dial reaches, whatever the endpoint.</summary>
    private sealed class SocketServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;
        public readonly ConcurrentQueue<IPEndPoint> Dials = new();
        public int Lookups { get; private set; }
        public string Upgrade { get; private set; } = "";
        public Task Completed => _serving;

        public SocketServer(Func<WebSocket, Task> script)
        {
            _listener.Start();
            _serving = ServeAsync(script);
        }

        public CredentialSocketConnector Connector(TimeProvider clock, Func<CancellationToken, Task>? check = null)
        {
            var network = new CredentialPrivateNetwork(new() { Enabled = true }, (_, _) =>
            {
                Lookups++;
                return ValueTask.FromResult(new[] { IPAddress.Parse(Pin) });
            }, async (endpoint, ct) =>
            {
                Dials.Enqueue(endpoint);
                var client = new TcpClient();
                await client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
                return client.GetStream();
            });
            return new CredentialAccountHttp(new NoPublicTransport(), clock, network)
                .CreateSocketConnector(Credential(), _ => Task.CompletedTask, false, check ?? (_ => Task.CompletedTask), null);
        }

        private async Task ServeAsync(Func<WebSocket, Task> script)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            var stream = client.GetStream();
            var request = new StringBuilder();
            var one = new byte[1];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0)
                    return;
                request.Append((char)one[0]);
            }
            Upgrade = request.ToString();
            var key = Upgrade.Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                ["Sec-WebSocket-Key:".Length..].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),
                _stop.Token);
            using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            await script(socket).WaitAsync(_stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await Task.WhenAny(_serving);
            _stop.Dispose();
        }
    }
}

internal static class ServerWebSocketExtensions
{
    public static async Task<string> ReceiveTextAsync(this WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, default);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return Encoding.UTF8.GetString(message.ToArray());
    }

    public static Task SendTextAsync(this WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);
}
