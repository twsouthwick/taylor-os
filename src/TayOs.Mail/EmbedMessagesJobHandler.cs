using System.Net;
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
        var store = UserMail.Of(context.User).EmbeddingStore;
        var count = 0;
        // Each page is bounded; a lease is checked at the commit boundary, not while calling the provider.
        string? after = null;
        while (true)
        {
            var page = await store.ReadPageAsync(alias, after, settings.Model, settings.Dimensions, ct);
            if (page is null)
            {
                break;
            }

            after = page.LastMessageId;
            if (page.Pending.Count == 0)
            {
                continue;
            }
            var generated = await GenerateAsync(generator, page.Pending.Select(m =>
                $"Sender: {InboxText.Clean(m.Sender, 256)}\nSubject: {NormalizeSubject(m.Subject)}\nSnippet: {InboxText.Clean(m.Preview, 240)}"), ct);
            if (generated.Count != page.Pending.Count)
            {
                throw new InvalidOperationException("Embedding generator returned an unexpected number of vectors.");
            }

            count += await store.SavePageAsync(context.Job.Lease, alias, settings.Model, settings.Dimensions,
                page.Pending, generated.Select(embedding => embedding.Vector).ToArray(), ct);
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

    private static string NormalizeSubject(string subject) =>
        string.Join(' ', Regex.Replace(InboxText.Clean(subject, 256), @"^(?:(?:re|fw|fwd)\s*:\s*)+",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
