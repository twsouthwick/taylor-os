using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using TayOs.Ai;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class ScriptedClientTests
{
    [Fact]
    public async Task HttpResponsesAreServedInOrderAndTheRequestSurvivesDisposal()
    {
        // Arrange
        using var handler = new ScriptedHttpHandler(new(HttpStatusCode.Accepted), new(HttpStatusCode.NoContent));
        using var client = new HttpClient(handler);
        var uri = new Uri("https://provider.example.test/jobs");
        using var first = await SendJobAsync();

        // Act
        using var second = await client.GetAsync(uri);

        // Assert
        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.NoContent), (first.StatusCode, second.StatusCode));
        Assert.Collection(handler.Requests,
            request => Assert.Equal((HttpMethod.Post, uri, "job"),
                (request.Method, request.RequestUri, Encoding.UTF8.GetString(request.Body!))),
            request => Assert.Equal((HttpMethod.Get, uri, null), (request.Method, request.RequestUri, request.Body)));

        async Task<HttpResponseMessage> SendJobAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent("job") };
            return await client.SendAsync(request);
        }
    }

    [Fact]
    public async Task ARejectedDispatchDoesNotConsumeTheNextChatReply()
    {
        // Arrange
        using var chat = new ScriptedChatClient("next");
        ChatMessage[] messages = [new(ChatRole.User, "hello")];
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                [AiChatOptions.BeforeDispatch] = (Func<CancellationToken, Task>)(_ => throw new InvalidOperationException("denied"))
            }
        };

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => chat.GetResponseAsync(messages, options));

        // Assert
        Assert.Equal("denied", failure.Message);
        Assert.Empty(chat.Runs);
        Assert.Equal("next", (await chat.GetResponseAsync(messages)).Text);
        Assert.Equal("hello", Assert.Single(Assert.Single(chat.Runs).Messages).Text);
    }
}
