using System.Net;
using System.Text;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphRawMessageFeatureTests
{
    [Fact]
    public async Task ReadsTheMimeContentWithOneImmutableIdGet()
    {
        var mime = Encoding.ASCII.GetBytes("From: a@example.test\r\nSubject: Hi\r\n\r\nBody\r\n");
        var (feature, transport) = Bind(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mime) });
        var checks = 0;

        var result = await feature.ReadAsync("id/1", 1024, _ => { checks++; return Task.CompletedTask; }, default);

        Assert.Equal(RawMessageStatus.Read, result.Status);
        Assert.Equal(mime, result.Content.ToArray());
        var request = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
        Assert.Equal("/v1.0/me/messages/id%2F1/$value", request.RequestUri.AbsolutePath);
        Assert.Contains("IdType=\"ImmutableId\"", request.Headers.GetValues("Prefer"));
        Assert.Equal(2, checks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MessagesOverTheCapAreTooLarge(bool declareLength)
    {
        var (feature, _) = Bind(_ =>
        {
            var content = new StreamContent(new MemoryStream(new byte[2048]));
            if (declareLength) content.Headers.ContentLength = 2048;
            else content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var result = await feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default);

        Assert.Equal(RawMessageStatus.TooLarge, result.Status);
        Assert.True(result.Content.IsEmpty);
    }

    [Fact]
    public async Task MissingMessagesAreNotFoundAndRejectedGrantsNeedReconnect()
    {
        var status = HttpStatusCode.NotFound;
        var (feature, _) = Bind(_ => new HttpResponseMessage(status));
        Assert.Equal(RawMessageStatus.NotFound, (await feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default)).Status);

        status = HttpStatusCode.Unauthorized;
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, ex.Failure);

        status = HttpStatusCode.TooManyRequests;
        ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.Throttled, ex.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportAndBodyReadFailuresAreTransient(bool brokenBody)
    {
        var (feature, _) = Bind(_ => brokenBody
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }
            : throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default));

        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
    }

    [Fact]
    public async Task CallerCancellationIsNotTranslated()
    {
        using var cts = new CancellationTokenSource();
        var (feature, _) = Bind(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, cts.Token));
    }

    private static (IRawMessageFeature, Transport) Bind(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var transport = new Transport(respond);
        var host = MicrosoftTestServices.CreateBuilder().Build();
        return (MicrosoftTestServices.Bind<IRawMessageFeature>(host.Services, new HttpClient(transport)), transport);
    }

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromException<int>(new IOException("connection reset"));
    }
}
