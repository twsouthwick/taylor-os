using System.Net;
using Microsoft.Extensions.AI;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class EmbedMessagesJobHandlerTests
{
    private const string Alias = "alice-gmail";
    private static readonly DashboardJobPayload Payload = new("mail", "Index Inbox", null);
    private static readonly EmbeddingSettings Settings = new("https://unused.example.test/embeddings", "synthetic-v1", "synthetic", 8);
    private readonly IMessageEmbeddingStore _store = Substitute.For<IMessageEmbeddingStore>();
    private readonly JobExecution _execution = new(new JobSnapshot
    {
        Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = JobKind.EmbedMessages, ConnectionAlias = Alias, LeaseToken = Guid.NewGuid()
    }, queue: null!);
    private readonly List<(JobLease Lease, string Alias, string Model, int? Dimensions, IReadOnlyList<EmbeddingMessage> Pending, IReadOnlyList<ReadOnlyMemory<float>> Vectors)> _saved = [];

    public EmbedMessagesJobHandlerTests() =>
        _store.SavePageAsync(default, default!, default!, default, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            var pending = call.ArgAt<IReadOnlyList<EmbeddingMessage>>(4);
            if (pending is null)
            {
                // Reconfiguring the substitute in a test replays this callback with placeholder arguments.
                return 0;
            }
            _saved.Add((call.Arg<JobLease>(), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<int?>(3), pending, call.ArgAt<IReadOnlyList<ReadOnlyMemory<float>>>(5)));
            return pending.Count;
        });

    [Fact]
    public async Task EveryPageIsReadAndOnlyPendingMessagesAreEmbeddedFromMinimizedText()
    {
        Pages(
            new EmbeddingPage("b", [Pending("a", "Re:   Invoice"), Pending("b", "FWD: re: Invoice  copy")]),
            new EmbeddingPage("d", []),
            new EmbeddingPage("e", [Pending("e", "Notice") with { Sender = "e@example.test\u0000\nInjected", Preview = new string('p', 500) }]));
        var generator = new DeterministicEmbeddingGenerator();

        var outcome = await Handler(generator).RunAsync(Payload, _execution, default);

        Assert.Equal("3 messages indexed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal([
            "Sender: Sender a <a@example.test>\nSubject: Invoice\nSnippet: Preview a",
            "Sender: Sender b <b@example.test>\nSubject: Invoice copy\nSnippet: Preview b",
            $"Sender: e@example.test  Injected\nSubject: Notice\nSnippet: {new string('p', 240)}"], generator.Inputs);
        Assert.Equal(2, _saved.Count);
        Assert.All(_saved, page => Assert.Equal((_execution.Lease, Alias, "synthetic-v1", (int?)8), (page.Lease, page.Alias, page.Model, page.Dimensions)));
        Assert.Equal(["a", "b"], _saved[0].Pending.Select(m => m.ProviderMessageId));
        Assert.All(_saved.SelectMany(page => page.Vectors), vector => Assert.Equal(8, vector.Length));
        await _store.Received(1).ReadPageAsync(_execution.OwnerId, Alias, "b", "synthetic-v1", 8, Arg.Any<CancellationToken>());
        await _store.Received(1).ReadPageAsync(_execution.OwnerId, Alias, "d", "synthetic-v1", 8, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AGeneratorThatReturnsTheWrongNumberOfVectorsSavesNothing()
    {
        Pages(new EmbeddingPage("b", [Pending("a", "A"), Pending("b", "B")]));
        var generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        generator.GenerateAsync(default!, default, default).ReturnsForAnyArgs(new GeneratedEmbeddings<Embedding<float>>([new(new float[8])]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(generator).RunAsync(Payload, _execution, default));

        Assert.Empty(_saved);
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

    /// <summary>Drives the real endpoint client so the provider's status reaches the retry decision unchanged.</summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task OnlyTransientProviderFailuresAreRetriedAndDetailsAreNotExposed(int? status, bool timeout, string errorCode)
    {
        Pages(new EmbeddingPage("a", [Pending("a", "Synthetic Inbox item")]));
        using var endpoint = new FakeEmbeddingEndpoint(async ct =>
        {
            if (timeout)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return status is { } code
                ? new HttpResponseMessage((HttpStatusCode)code) { ReasonPhrase = "Synthetic private provider detail" }
                : throw new HttpRequestException("Synthetic private transport detail");
        });
        using var client = new HttpClient(endpoint) { Timeout = TimeSpan.FromMilliseconds(200) };
        using var generator = new EndpointEmbeddingGenerator(client, Settings with { Dimensions = null });

        var failure = await Assert.ThrowsAnyAsync<JobFailureException>(() => Handler(generator).RunAsync(Payload, _execution, default));

        Assert.Equal(errorCode, failure.ErrorCode);
        Assert.IsType(errorCode == "embedding_request_rejected" ? typeof(JobFailedException) : typeof(TransientJobException), failure);
        Assert.DoesNotContain("Synthetic private", failure.UserMessage);
        Assert.Equal(1, endpoint.Attempts);
        Assert.Empty(_saved);
    }

    [Fact]
    public async Task CancellingTheJobStopsTheProviderCallWithoutATransientRetry()
    {
        Pages(new EmbeddingPage("a", [Pending("a", "Synthetic Inbox item")]));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endpoint = new FakeEmbeddingEndpoint(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The provider call should have been cancelled.");
        });
        using var client = new HttpClient(endpoint);
        using var generator = new EndpointEmbeddingGenerator(client, Settings);
        using var cancellation = new CancellationTokenSource();

        var run = Handler(generator).RunAsync(Payload, _execution, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, endpoint.Attempts);
        Assert.Empty(_saved);
    }

    [Fact]
    public async Task ALostLeaseAtTheCommitBoundaryStopsTheJob()
    {
        Pages(new EmbeddingPage("a", [Pending("a", "A")]), new EmbeddingPage("b", [Pending("b", "B")]));
        _store.SavePageAsync(default, default!, default!, default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new OperationCanceledException("Embedding job lost its lease or was cancelled."));
        var generator = new DeterministicEmbeddingGenerator();

        await Assert.ThrowsAsync<OperationCanceledException>(() => Handler(generator).RunAsync(Payload, _execution, default));

        Assert.Single(generator.Inputs);
    }

    [Fact]
    public async Task AJobWithoutAConnectionIsRejected()
    {
        var execution = new JobExecution(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = JobKind.EmbedMessages }, queue: null!);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Handler(new DeterministicEmbeddingGenerator()).RunAsync(Payload, execution, default));
    }

    private EmbedMessagesJobHandler Handler(IEmbeddingGenerator<string, Embedding<float>> generator) => new(_store, generator, Settings);

    private void Pages(params EmbeddingPage[] pages)
    {
        var queue = new Queue<EmbeddingPage>(pages);
        _store.ReadPageAsync(default, default!, default, default!, default, default)
            .ReturnsForAnyArgs(_ => queue.TryDequeue(out var page) ? page : null);
    }

    private static EmbeddingMessage Pending(string id, string subject) =>
        new(id, 0, $"Sender {id} <{id}@example.test>", subject, "protected", $"Preview {id}");
}
