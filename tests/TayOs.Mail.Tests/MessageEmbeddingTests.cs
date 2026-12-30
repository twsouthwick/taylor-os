using System.Net;
using Microsoft.Extensions.AI;
using NSubstitute;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class MessageEmbeddingTests
{
    [Fact]
    public async Task IndexingPagesPastCurrentEntriesAndSendsOnlyMinimizedStaleContent()
    {
        // Arrange
        var generator = new ScriptedEmbeddings();
        await using var test = await CreateAsync(generator: generator);
        var current = new MessageEmbeddingStamp(1, ScriptedEmbeddings.Model, 4);
        test.EmbeddingStore.Put(Alias, [.. Enumerable.Range(0, 32).Select(i => Item($"a{i:00}") with { Indexed = current }),
            Item("b", "Re:   Invoice") with { ContentVersion = 2, Indexed = current },
            Item("c", "FWD: re: Invoice  copy") with { Indexed = current with { Model = "retired" } },
            Item("d", "Notice") with { Indexed = current with { Dimensions = 8 }, Sender = "e@example.test\u0007\nInjected", Preview = new string('p', 500) },
            Item("e", "New mail")]);
        test.EmbeddingStore.Put("other-mailbox", Item("b", "Private mailbox"));

        // Act
        var outcome = await test.RunAsync(MailJobKinds.EmbedMessages);

        // Assert
        Assert.Equal("4 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal([
            "Sender: sender@example.test\nSubject: Invoice\nSnippet: Preview",
            "Sender: sender@example.test\nSubject: Invoice copy\nSnippet: Preview",
            $"Sender: e@example.test  Injected\nSubject: Notice\nSnippet: {new string('p', 240)}",
            "Sender: sender@example.test\nSubject: New mail\nSnippet: Preview"
        ], Assert.Single(generator.Calls));
        Assert.Equal([(Alias, "b"), (Alias, "c"), (Alias, "d"), (Alias, "e")], test.EmbeddingStore.Vectors.Keys.OrderBy(key => key.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public async Task OnlyAnUnfixedDimensionRefreshesAlreadyCurrentEmbeddings(int? dimensions)
    {
        // Arrange
        var generator = new ScriptedEmbeddings(dimensions);
        await using var test = await CreateAsync(generator: generator);
        test.EmbeddingStore.Put(Alias, Item("a"), Item("b"));
        await test.RunAsync(MailJobKinds.EmbedMessages);
        generator.Calls.Clear();

        // Act
        var outcome = await test.RunAsync(MailJobKinds.EmbedMessages);

        // Assert
        if (dimensions is null)
        {
            Assert.Equal(2, Assert.Single(generator.Calls).Count);
            Assert.Equal("2 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        }
        else
        {
            Assert.Empty(generator.Calls);
            Assert.Equal("0 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        }
    }

    [Theory]
    [InlineData("count")]
    [InlineData("nan")]
    [InlineData("infinity")]
    [InlineData("size")]
    [InlineData("empty")]
    [InlineData("too-large")]
    public async Task AnInvalidGeneratorResultPreventsTheWholePageFromBeingSaved(string invalid)
    {
        // Arrange
        var generator = new ScriptedEmbeddings(invalid == "too-large" ? null : 4)
        {
            Respond = (_, _) => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(invalid == "count"
                ? [new(new float[] { 1, 0, 0, 0 })]
                : [new(new float[] { 1, 0, 0, 0 }), new(invalid switch
                {
                    "nan" => [1, float.NaN, 0, 0],
                    "infinity" => [1, float.PositiveInfinity, 0, 0],
                    "size" => [1, 0, 0],
                    "empty" => [],
                    "too-large" => new float[2001],
                    _ => throw new ArgumentOutOfRangeException(nameof(invalid))
                })]))
        };
        await using var test = await CreateAsync(generator: generator);
        test.EmbeddingStore.Put(Alias, Item("a"), Item("b"));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        Assert.Contains(invalid == "count" ? "unexpected number" : "invalid vector", Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.Empty(test.EmbeddingStore.Vectors);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, false, "embedding_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, "embedding_unavailable")]
    [InlineData(HttpStatusCode.RequestTimeout, false, "embedding_unavailable")]
    [InlineData(null, false, "embedding_unavailable")]
    [InlineData(null, true, "embedding_timeout")]
    [InlineData(HttpStatusCode.Unauthorized, false, "embedding_request_rejected")]
    [InlineData(HttpStatusCode.BadRequest, false, "embedding_request_rejected")]
    public async Task OnlyTransientProviderFailuresAreRetriedAndProviderDetailsStayPrivate(HttpStatusCode? status, bool timeout, string code)
    {
        // Arrange
        const string privateDetail = "Synthetic private provider detail";
        var generator = new ScriptedEmbeddings
        {
            Respond = (_, _) => throw (timeout ? new TaskCanceledException(privateDetail) : new HttpRequestException(privateDetail, null, status))
        };
        await using var test = await CreateAsync(generator: generator);
        test.EmbeddingStore.Put(Alias, Item("a"));

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        var failure = Assert.IsAssignableFrom<JobFailureException>(error);
        Assert.Equal(code, failure.ErrorCode);
        Assert.IsType(code == "embedding_request_rejected" ? typeof(JobFailedException) : typeof(TransientJobException), failure);
        Assert.DoesNotContain(privateDetail, failure.UserMessage, StringComparison.Ordinal);
        Assert.Single(generator.Calls);
        Assert.Empty(test.EmbeddingStore.Vectors);
    }

    [Fact]
    public async Task StoppingTheJobCancelsTheProviderCallWithoutSavingVectors()
    {
        // Arrange
        using var stop = new CancellationTokenSource();
        var generator = new ScriptedEmbeddings
        {
            Respond = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The provider call did not get the job's cancellation token.");
            }
        };
        await using var test = await CreateAsync(generator: generator);
        test.EmbeddingStore.Put(Alias, Item("a"));

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages, stop.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Single(generator.Calls);
        Assert.Empty(test.EmbeddingStore.Vectors);
    }

    [Fact]
    public async Task IndexingWithoutAnEmbeddingServiceFailsWithoutRetrying()
    {
        // Arrange
        await using var test = await CreateAsync();
        test.EmbeddingStore.Put(Alias, Item("a"));

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        Assert.Equal("embeddings_not_configured", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.EmbeddingStore.Vectors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCurrentEmbeddingChoiceControlsDispatchIndependentlyOfCopilot(bool embeddingsEnabled)
    {
        // Arrange
        var provider = new IntegrationProvider("embeddings", "Embeddings") { RequiresSetup = true };
        var choices = Substitute.For<IUserProviders>();
        choices.IsEnabledAsync(provider.Id, default).Returns(Task.FromResult(embeddingsEnabled));
        choices.IsEnabledAsync("copilot", default).Returns(Task.FromResult(!embeddingsEnabled));
        var generator = new ScriptedEmbeddings { Provider = provider };
        await using var test = await CreateAsync(generator: generator, providers: choices);
        test.EmbeddingStore.Put(Alias, Item("a"));

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        if (embeddingsEnabled)
        {
            Assert.Null(error);
            Assert.Single(generator.Calls);
            Assert.Single(test.EmbeddingStore.Vectors);
        }
        else
        {
            var disabled = Assert.IsType<ProviderDisabledException>(error);
            Assert.Equal(provider.DisplayName, disabled.ProviderName);
            Assert.Empty(generator.Calls);
            Assert.Empty(test.EmbeddingStore.Vectors);
        }
    }

    private static EmbeddingMessage Item(string id, string subject = "Message") =>
        new(id, 1, "sender@example.test", subject, null, "Preview");
}
