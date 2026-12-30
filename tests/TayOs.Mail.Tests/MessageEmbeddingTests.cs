using System.Net;
using Microsoft.Extensions.AI;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

/// <summary>
/// The EmbedMessages job's decisions: which messages it embeds, what it sends for them, which generator results it keeps and
/// how provider failures, cancellation and a lost lease end the job. Vectors are saved to an in-memory store.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MessageEmbeddingTests
{
    [Fact]
    public async Task EveryPageIsEmbeddedFromTheCleanedSenderTheSubjectWithoutReplyPrefixesAndAShortSnippet()
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator();
        await using var test = await CreateAsync(generator: generator);
        Add(test, "a", "Re:   Invoice");
        Add(test, "b", "FWD: re: Invoice  copy");
        test.Embeddings.Add(Alias, "e", "e@example.test\u0007\nInjected", "Notice", new string('p', 500));
        foreach (var i in Enumerable.Range(0, 30))
            Add(test, $"f{i:00}", $"Filler {i}");

        // Act
        var outcome = await test.RunAsync(MailJobKinds.EmbedMessages);

        // Assert
        Assert.Equal("33 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal(2, generator.Calls.Count);
        Assert.Contains("Sender: Sender a <a@example.test>\nSubject: Invoice\nSnippet: Preview of Re:   Invoice", generator.Inputs);
        Assert.Contains("Sender: Sender b <b@example.test>\nSubject: Invoice copy\nSnippet: Preview of FWD: re: Invoice  copy", generator.Inputs);
        Assert.Contains($"Sender: e@example.test  Injected\nSubject: Notice\nSnippet: {new string('p', 240)}", generator.Inputs);
        Assert.Equal(33, test.Embeddings.Vectors(Alias).Count);
        Assert.All(test.Embeddings.Vectors(Alias).Values, saved => Assert.Equal(ScriptedEmbeddingGenerator.Model, saved.Model));
    }

    [Fact]
    public async Task AMessageIsEmbeddedAgainOnlyWhenItsContentTheModelOrTheSizeChanged()
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator();
        await using var test = await CreateAsync(generator: generator);
        foreach (var (id, subject) in new[] { ("a", "Invoice"), ("b", "Invoice copy"), ("e", "Notice"), ("z", "Unchanged") })
        {
            Add(test, id, subject);
            test.Embeddings.SetVector(Alias, id, ScriptedEmbeddingGenerator.Model, [1, 0, 0, 0]);
        }
        Add(test, "a", "Revised invoice");
        test.Embeddings.SetVector(Alias, "b", "retired-model", [1, 0, 0, 0]);
        test.Embeddings.SetVector(Alias, "e", ScriptedEmbeddingGenerator.Model, new float[8]);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.EmbedMessages);

        // Assert
        Assert.Equal("3 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal(["Revised invoice", "Invoice copy", "Notice"], generator.Inputs.Select(Subject));
        Assert.Equal([1f, 0, 0, 0], test.Embeddings.Vectors(Alias)["z"].Vector);
    }

    [Fact]
    public async Task WithoutAFixedSizeEveryMessageIsEmbeddedAgain()
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator(dimensions: null);
        await using var test = await CreateAsync(generator: generator);
        Add(test, "a", "First");
        Add(test, "b", "Second");
        await test.RunAsync(MailJobKinds.EmbedMessages);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.EmbedMessages);

        // Assert
        Assert.Equal("2 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal(2, generator.Calls.Count);
    }

    public static TheoryData<string> InvalidResults => ["count", "nan", "infinity", "size", "empty", "too-large"];

    [Theory]
    [MemberData(nameof(InvalidResults))]
    public async Task AnInvalidGeneratorResultSavesNothing(string result)
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator(dimensions: result == "too-large" ? null : 4)
        {
            Respond = (values, _) => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Skip(result == "count" ? 1 : 0)
                .Select(_ => new Embedding<float>(result switch
                {
                    "nan" => [1, float.NaN, 0, 0],
                    "infinity" => [1, float.PositiveInfinity, 0, 0],
                    "size" => [1, 0, 0],
                    "empty" => [],
                    "too-large" => new float[2001],
                    _ => [1, 0, 0, 0]
                }))))
        };
        await using var test = await CreateAsync(generator: generator);
        Add(test, "a", "First");
        Add(test, "b", "Second");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Empty(test.Embeddings.Vectors(Alias));
    }

    public static TheoryData<int?, bool, string> Failures => new()
    {
        { (int)HttpStatusCode.TooManyRequests, false, "embedding_unavailable" },
        { (int)HttpStatusCode.ServiceUnavailable, false, "embedding_unavailable" },
        { (int)HttpStatusCode.RequestTimeout, false, "embedding_unavailable" },
        { null, false, "embedding_unavailable" },
        { null, true, "embedding_timeout" },
        { (int)HttpStatusCode.Unauthorized, false, "embedding_request_rejected" },
        { (int)HttpStatusCode.BadRequest, false, "embedding_request_rejected" }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task OnlyTransientProviderFailuresAreRetriedAndDetailsAreNotExposed(int? status, bool timeout, string errorCode)
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator
        {
            Respond = (_, _) => timeout
                ? Task.FromException<GeneratedEmbeddings<Embedding<float>>>(new TaskCanceledException("Synthetic private timeout detail"))
                : Task.FromException<GeneratedEmbeddings<Embedding<float>>>(new HttpRequestException(
                    "Synthetic private provider detail", null, (HttpStatusCode?)status))
        };
        await using var test = await CreateAsync(generator: generator);
        Add(test, "a", "Synthetic Inbox item");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        var error = Assert.IsAssignableFrom<JobFailureException>(failure);
        Assert.Equal(errorCode, error.ErrorCode);
        Assert.IsType(errorCode == "embedding_request_rejected" ? typeof(JobFailedException) : typeof(TransientJobException), error);
        Assert.DoesNotContain("Synthetic private", error.UserMessage, StringComparison.Ordinal);
        Assert.Single(generator.Calls);
        Assert.Empty(test.Embeddings.Vectors(Alias));
    }

    [Fact]
    public async Task StoppingTheJobCancelsTheProviderCallWithoutSavingVectors()
    {
        // Arrange
        using var stop = new CancellationTokenSource();
        var generator = new ScriptedEmbeddingGenerator
        {
            Respond = async (_, ct) =>
            {
                await stop.CancelAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("The provider call should have been cancelled.");
            }
        };
        await using var test = await CreateAsync(generator: generator);
        Add(test, "a", "First");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages, stop.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Single(generator.Calls);
        Assert.Empty(test.Embeddings.Vectors(Alias));
    }

    [Fact]
    public async Task ARefusedCommitStopsTheJobBeforeTheNextPageIsSent()
    {
        // Arrange
        var generator = new ScriptedEmbeddingGenerator();
        await using var test = await CreateAsync(generator: generator);
        foreach (var i in Enumerable.Range(0, 40))
            Add(test, $"m{i:00}", $"Message {i}");
        test.Embeddings.LeaseLost = true;

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Single(generator.Calls);
        Assert.Empty(test.Embeddings.Vectors(Alias));
    }

    [Fact]
    public async Task IndexingWithoutAnEmbeddingServiceFailsWithoutRetrying()
    {
        // Arrange
        await using var test = await CreateAsync();
        Add(test, "a", "First");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.EmbedMessages));

        // Assert
        Assert.Equal("embeddings_not_configured", Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Empty(test.Embeddings.Vectors(Alias));
    }

    private static void Add(MailTestHost test, string id, string subject) =>
        test.Embeddings.Add(Alias, id, $"Sender {id} <{id}@example.test>", subject, $"Preview of {subject}");

    private static string Subject(string input) => input.Split('\n')[1]["Subject: ".Length..];
}
