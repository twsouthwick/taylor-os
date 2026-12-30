using System.Net;
using System.Text;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Provider.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphRawMessageFeatureTests
{
    [Fact]
    public async Task ReadsTheMimeContentWithOneImmutableIdGet()
    {
        // Arrange
        var mime = Encoding.ASCII.GetBytes("From: a@example.test\r\nSubject: Hi\r\n\r\nBody\r\n");
        var (feature, transport) = Bind(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mime) });
        var checks = 0;

        // Act
        var result = await feature.ReadAsync("id/1", 1024, _ => { checks++; return Task.CompletedTask; }, default);

        // Assert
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
        // Arrange
        var (feature, _) = Bind(_ =>
        {
            var content = new StreamContent(new MemoryStream(new byte[2048]));
            if (declareLength) content.Headers.ContentLength = 2048;
            else content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        // Act
        var result = await feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default);

        // Assert
        Assert.Equal(RawMessageStatus.TooLarge, result.Status);
        Assert.True(result.Content.IsEmpty);
    }

    [Fact]
    public async Task MissingMessagesAreNotFound()
    {
        // Arrange
        var (feature, _) = Bind(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        // Act
        var result = await feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default);

        // Assert
        Assert.Equal(RawMessageStatus.NotFound, result.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.TooManyRequests, AccountProviderFailure.Throttled)]
    public async Task GraphFailuresReportWhyTheRawMessageCannotBeRead(HttpStatusCode status, AccountProviderFailure failure)
    {
        // Arrange
        var (feature, _) = Bind(_ => new HttpResponseMessage(status));

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default));

        // Assert
        Assert.Equal(failure, ex.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportAndBodyReadFailuresAreTransient(bool brokenBody)
    {
        // Arrange
        var (feature, _) = Bind(_ => brokenBody
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }
            : throw new HttpRequestException("connection refused"));

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
    }

    [Fact]
    public async Task CallerCancellationIsNotTranslated()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var (feature, _) = Bind(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feature.ReadAsync("id", 1024, _ => Task.CompletedTask, cts.Token));
    }

    private static (IRawMessageFeature, ScriptedHttpHandler) Bind(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var transport = new ScriptedHttpHandler(respond);
        var host = MicrosoftTestServices.CreateBuilder().Build();
        return (MicrosoftTestServices.Bind<IRawMessageFeature>(host.Services, new HttpClient(transport)), transport);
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
