using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace TayOs.Google.Tests;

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
    [InlineData(2048)]
    [InlineData(64 * 1024 + 4096)]
    public async Task MessagesOverTheCapAreTooLargeBeforeDecoding(int size)
    {
        var (feature, _) = Bind(_ => Json(new { id = "m1", raw = WebEncoders.Base64UrlEncode(new byte[size]) }));

        var result = await feature.ReadAsync("m1", 1024, _ => Task.CompletedTask, default);

        Assert.Equal(RawMessageStatus.TooLarge, result.Status);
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

    private static (IRawMessageFeature, Transport) Bind(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var transport = new Transport(respond);
        var host = GoogleTestServices.CreateBuilder().Build();
        return (GoogleTestServices.Bind<IRawMessageFeature>(host.Services, new HttpClient(transport)), transport);
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}
