using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace TayOs.Mail;

internal sealed class EmbedMessagesJobHandler(MailEmbeddings embeddings) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        if (embeddings.Settings is not { } settings
            || context.User.Features.Get<IEmbeddingGenerator<string, Embedding<float>>>() is not { } generator)
        {
            throw new JobFailedException("embeddings_not_configured", "The semantic Inbox index isn't configured on this server.");
        }
        if (generator.GetService<IntegrationProvider>() is { } provider)
            await context.User.Providers.RequireEnabledAsync(provider, ct);

        var alias = context.Job.ConnectionAlias ?? throw new InvalidOperationException("Embedding requires a connection.");
        var store = UserMail.Of(context.User).EmbeddingRuns;
        var lease = context.Job.Lease;
        var count = 0;
        // Each page is bounded; a lease is checked at the commit boundary, not while calling the provider.
        string? after = null;
        while (true)
        {
            var page = await store.ReadPageAsync(alias, after, ct);
            if (page is null)
            {
                break;
            }

            after = page.LastMessageId;
            var pending = page.Messages
                .Where(m => MessageEmbeddingPolicy.NeedsEmbedding(m.Stored, m.ContentVersion, settings.Model, settings.Dimensions))
                .ToArray();
            if (pending.Length == 0)
            {
                continue;
            }
            var generated = await GenerateAsync(generator, pending.Select(MessageEmbeddingPolicy.Input), ct);
            var vectors = MessageEmbeddingPolicy.ValidateVectors(pending.Length, [.. generated.Select(embedding => embedding.Vector)],
                settings.Dimensions);

            count += await store.SavePageAsync(new MailJobLease(lease.OwnerId, lease.JobId, lease.Token), alias, settings.Model,
                pending, vectors, ct);
        }
        return new JobOutcome(new JobResult([new TabSummary($"{context.Job.Id}-embeddings", payload.Title,
            $"{count} messages indexed", null, payload.Source)], [], 1, 0), "Inbox semantic index updated.");
    }

    private static async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator, IEnumerable<string> inputs, CancellationToken ct)
    {
        try
        {
            return await generator.GenerateAsync(inputs, cancellationToken: ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient also throws cancellation on its own request timeout.
            throw new TransientJobException("The embedding service timed out.", "embedding_timeout");
        }
        catch (HttpRequestException ex)
        {
            ct.ThrowIfCancellationRequested();
            if (ex.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)ex.StatusCode.Value is >= 500 and <= 599)
            {
                throw new TransientJobException("The embedding service is temporarily unavailable.", "embedding_unavailable");
            }

            throw new JobFailedException("embedding_request_rejected", "The embedding service rejected the request. Check the embedding configuration.");
        }
    }
}

/// <summary>Which messages the semantic index embeds, what it sends for each one and which generator results it keeps.</summary>
internal static class MessageEmbeddingPolicy
{
    /// <summary>
    /// A message is embedded again when its content, the model or the configured dimensions changed. Without configured
    /// dimensions the provider may change its default size, so every message is refreshed.
    /// </summary>
    internal static bool NeedsEmbedding(StoredEmbedding? stored, int contentVersion, string model, int? dimensions) =>
        stored is null || stored.ContentVersion != contentVersion || stored.Model != model
        || dimensions is null || stored.Dimensions != dimensions;

    /// <summary>Only the cleaned sender, the subject without reply prefixes and a short preview are sent.</summary>
    internal static string Input(EmbeddingMessage message) =>
        $"Sender: {InboxText.Clean(message.Sender, 256)}\nSubject: {NormalizeSubject(message.Subject)}\nSnippet: {InboxText.Clean(message.Preview, 240)}";

    /// <summary>
    /// Rejects a generator result before any row is written, so an invalid page never commits partially. A whole array is
    /// kept without copying; a slice is copied.
    /// </summary>
    internal static float[][] ValidateVectors(int pendingCount, IReadOnlyList<ReadOnlyMemory<float>> vectors, int? dimensions)
    {
        if (vectors.Count != pendingCount)
        {
            throw new InvalidOperationException("Embedding generator returned an unexpected number of vectors.");
        }

        var validated = new float[pendingCount][];
        for (var i = 0; i < validated.Length; i++)
        {
            var vector = vectors[i];
            if (vector.Length is < 1 or > 2000 || (dimensions is int expected && vector.Length != expected))
            {
                throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
            }
            foreach (var value in vector.Span)
            {
                if (!float.IsFinite(value))
                {
                    throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
                }
            }

            validated[i] = MemoryMarshal.TryGetArray(vector, out var segment)
                && segment.Offset == 0 && segment.Array is { } array && segment.Count == array.Length
                ? array
                : vector.ToArray();
        }
        return validated;
    }

    private static string NormalizeSubject(string subject) =>
        string.Join(' ', Regex.Replace(InboxText.Clean(subject, 256), @"^(?:(?:re|fw|fwd)\s*:\s*)+",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
