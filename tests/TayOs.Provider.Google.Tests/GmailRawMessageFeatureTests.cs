using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailRawMessageFeatureTests
{
    [Fact]
    public async Task ReadsTheRawFormatWithOneGet()
    {
        var mime = Encoding.ASCII.GetBytes("From: a@example.test\r\nSubject: Hi\r\n\r\nBody\r\n");
        var (feature, transport) = Bind(_ => Json(new { id = "m1", raw = WebEncoders.Base64UrlEncode(mime) }));

        var result = await feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default);

        Assert.Equal(RawMessageStatus.Read, result.Status);
        Assert.Equal(mime, result.Content.ToArray());
        var request = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/gmail/v1/users/me/messages/m1", request.RequestUri!.AbsolutePath);
        Assert.Equal("raw", QueryHelpers.ParseQuery(request.RequestUri.Query)["format"]);
    }

    [Theory]
    [InlineData("""{"id":"m1","raw":"-_8"}""", new byte[] { 0xfb, 0xff })]
    [InlineData("""{"id":"m1","raw":"-A= "}""", new byte[] { 0xf8 })]
    [InlineData("""{"id":"m1","raw":"+ /8="}""", new byte[] { 0xfb, 0xff })]
    [InlineData("""{"raw":false,"r\u0061w":"\u002B\/8=","id":"m\u0031","extra":{"raw":null}}""", new byte[] { 0xfb, 0xff })]
    public async Task DecodesRawValuesAtTheByteCap(string response, byte[] expected)
    {
        var (feature, _) = Bind(_ => JsonText(response));

        var result = await feature.ReadAsync("m1", expected.Length, _ => Task.CompletedTask, default);

        Assert.Equal(RawMessageStatus.Read, result.Status);
        Assert.Equal(expected, result.Content.ToArray());
    }

    [Theory]
    [InlineData(1025)]
    [InlineData(2048)]
    [InlineData(64 * 1024 + 4096)]
    public async Task MessagesOverTheCapAreTooLarge(int size)
    {
        var (feature, _) = Bind(_ => Json(new { id = "m1", raw = WebEncoders.Base64UrlEncode(new byte[size]) }));

        var result = await feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default);

        Assert.Equal(RawMessageStatus.TooLarge, result.Status);
    }

    [Theory]
    [InlineData("""{"id":"m1","raw":"-_8","extra":[}""")]
    [InlineData("""{"id":"m1","raw":"-_8"} {}""")]
    [InlineData("""{"id":"m1","extra":{"raw":"-_8"}}""")]
    [InlineData("""{"id":"m1","raw":"-_8","raw":null}""")]
    [InlineData("""{"id":"m1","raw":"!!!!"}""")]
    [InlineData("{\"id\":\"m1\",\"raw\":\"\u00e9\u00e9\u00e9\u00e9\"}")]
    [InlineData("""{"id":"m1","raw":"\uD800"}""")]
    public async Task InvalidRawResponsesAreTransient(string response)
    {
        var (feature, _) = Bind(_ => JsonText(response));

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("m1", 2, _ => Task.CompletedTask, default));

        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
    }

    [Fact]
    public async Task MissingMessagesAreNotFoundAndMismatchedOrRejectedReadsFail()
    {
        var response = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        var (feature, _) = Bind(_ => response());
        Assert.Equal(RawMessageStatus.NotFound, (await feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default)).Status);

        response = () => Json(new { id = "other", raw = "AAAA" });
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);

        response = () => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, ex.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportAndBodyReadFailuresAreTransient(bool brokenBody)
    {
        var (feature, _) = Bind(_ => brokenBody
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }
            : throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default));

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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, cts.Token));
    }

    private static (IRawMessageFeature, Transport) Bind(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var transport = new Transport(respond);
        var host = GoogleTestServices.CreateBuilder().Build();
        return (GoogleTestServices.Bind<IRawMessageFeature>(host.Services, new HttpClient(transport)), transport);
    }

    private static HttpResponseMessage Json(object value) => JsonText(JsonSerializer.Serialize(value));

    private static HttpResponseMessage JsonText(string value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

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
