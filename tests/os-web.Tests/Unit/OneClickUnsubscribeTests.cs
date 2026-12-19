using System.Net;
using System.Text.Json;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OneClickUnsubscribeTests
{
    private const string Url = "https://lists.example.test/u/synthetic?ref=encoded%2Bvalue";

    [Theory]
    [InlineData("<https://lists.example.test/u>", null)]
    [InlineData("<https://lists.example.test/u>", "List-Unsubscribe=Other")]
    [InlineData("<mailto:unsubscribe@example.test>", "List-Unsubscribe=One-Click")]
    [InlineData("<http://lists.example.test/unsubscribe>", "List-Unsubscribe=One-Click")]
    [InlineData("<https://lists.example.test:8443/unsubscribe>", "List-Unsubscribe=One-Click")]
    [InlineData("<https://127.0.0.1/unsubscribe>", "List-Unsubscribe=One-Click")]
    [InlineData("<https://one.example.test/u>, <https://two.example.test/u>", "List-Unsubscribe=One-Click")]
    public void UnsupportedHeadersNeverYieldAnEndpoint(string list, string? post)
    {
        var message = JsonSerializer.SerializeToElement(new
        {
            bodyPreview = $"Unsubscribe: {Url}",
            headers = new[] { new { name = "List-Unsubscribe", value = (string?)list }, new { name = "List-Unsubscribe-Post", value = post } }
        });
        Assert.Null(OneClickUnsubscribe.ReadEndpoint(message, "headers"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "Succeeded")]
    [InlineData(HttpStatusCode.Redirect, "Failed")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Attempting")]
    public async Task SendsExactlyOneCredentialFreeFormPostWithoutReadingTheResponse(HttpStatusCode status, string outcome)
    {
        var calls = 0;
        using var sender = new UnsubscribeSender(new HttpClient(new Transport(async (request, ct) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Url, request.RequestUri!.AbsoluteUri);
            Assert.Empty(request.Headers);
            var form = Assert.IsAssignableFrom<HttpContent>(request.Content);
            Assert.Equal("application/x-www-form-urlencoded", form.Headers.ContentType?.ToString());
            Assert.Equal("List-Unsubscribe=One-Click", await form.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status)
            {
                Headers = { Location = new Uri("https://elsewhere.example.test/") },
                Content = new UnreadableContent()
            };
        })));
        Assert.Equal(outcome, (await sender.SendAsync(new Uri(Url), default)).ToString());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task PolicyRejectionIsReportedWithoutRetrying()
    {
        var calls = 0;
        using var sender = new UnsubscribeSender(new HttpClient(new Transport((_, _) =>
        {
            calls++;
            throw new HttpRequestException("Synthetic rejection", new DestinationBlockedException("Not public"));
        })));
        Assert.Equal(CleanupUnsubscribeOutcome.Blocked, await sender.SendAsync(new Uri("https://127.0.0.1/unsubscribe"), default));
        Assert.Equal(0, calls);
        Assert.Equal(CleanupUnsubscribeOutcome.Blocked, await sender.SendAsync(new Uri(Url), default));
        Assert.Equal(1, calls);

        using var handler = UnsubscribeSender.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.NotNull(handler.ConnectCallback);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The result only needs the status code.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
