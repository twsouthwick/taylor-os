using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record EmbeddingSettings(string Endpoint, string Model, string Key, int? Dimensions)
{
    public override string ToString() => nameof(EmbeddingSettings);

    public static EmbeddingSettings? Read(IConfiguration configuration, out string? diagnostic)
    {
        var names = new[] { "EMBEDDINGS_ENDPOINT", "EMBEDDINGS_MODEL", "EMBEDDINGS_KEY" };
        var present = names.Where(name => !string.IsNullOrWhiteSpace(configuration[name])).ToArray();
        diagnostic = null;
        if (present.Length == 0)
        {
            return null;
        }
        if (present.Length != names.Length)
        {
            diagnostic = $"Embeddings disabled: missing {string.Join(", ", names.Except(present))}.";
            return null;
        }
        var endpoint = configuration[names[0]]!;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0)
        {
            diagnostic = "Embeddings disabled: EMBEDDINGS_ENDPOINT must be HTTPS or loopback HTTP without credentials or a query.";
            return null;
        }
        if (configuration[names[1]]!.Length > 256)
        {
            diagnostic = "Embeddings disabled: EMBEDDINGS_MODEL exceeds 256 characters.";
            return null;
        }
        var rawDimensions = configuration["EMBEDDINGS_DIMENSIONS"];
        int? dimensions = null;
        if (!string.IsNullOrWhiteSpace(rawDimensions))
        {
            if (!int.TryParse(rawDimensions, out var parsed) || parsed is < 1 or > 2000)
            {
                diagnostic = "Embeddings disabled: EMBEDDINGS_DIMENSIONS must be between 1 and 2000.";
                return null;
            }
            dimensions = parsed;
        }
        return new EmbeddingSettings(endpoint, configuration[names[1]]!, configuration[names[2]]!, dimensions);
    }
}

internal static class EmbeddingRegistration
{
    public static string? AddTayOsEmbeddings(this IServiceCollection services, IConfiguration configuration)
    {
        if (EmbeddingSettings.Read(configuration, out var diagnostic) is not { } settings)
        {
            return diagnostic;
        }
        services.AddSingleton(settings);
        services.AddHttpClient<EndpointEmbeddingGenerator>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp => sp.GetRequiredService<EndpointEmbeddingGenerator>());
        services.AddScoped<EmbedMessagesJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, EmbedMessagesJobHandler>(JobKind.EmbedMessages, replaySafe: true));
        return null;
    }
}

/// <summary>OpenAI-compatible embeddings endpoint; only minimized message text is sent.</summary>
internal sealed class EndpointEmbeddingGenerator(HttpClient http, EmbeddingSettings settings)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var input = values.ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
        request.Content = settings.Dimensions is int dimensions
            ? JsonContent.Create(new { model = settings.Model, input, dimensions })
            : JsonContent.Create(new { model = settings.Model, input });
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var rows = document.RootElement.GetProperty("data").EnumerateArray().ToArray();
        if (rows.Length != input.Length)
        {
            throw new InvalidOperationException("Embedding provider returned an unexpected number of vectors.");
        }
        if (!rows.Select(row => row.GetProperty("index").GetInt32()).Order()
            .SequenceEqual(Enumerable.Range(0, rows.Length)))
        {
            throw new InvalidOperationException("Embedding provider returned invalid vector indexes.");
        }
        var results = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var row in rows.OrderBy(r => r.GetProperty("index").GetInt32()))
        {
            var vector = row.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray();
            if (vector.Length is < 1 or > 2000 || vector.Any(v => !float.IsFinite(v))
                || (settings.Dimensions is int expected && vector.Length != expected))
            {
                throw new InvalidOperationException("Embedding provider returned invalid vector dimensions or values.");
            }
            results.Add(new Embedding<float>(vector));
        }
        return results;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() => http.Dispose();
}

internal sealed class EmbedMessagesJobHandler(
    IMessageEmbeddingStore store,
    IEmbeddingGenerator<string, Embedding<float>> generator,
    EmbeddingSettings settings) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Embedding requires a connection.");
        var count = 0;
        // Each page is bounded; a lease is checked at the commit boundary, not while calling the provider.
        string? after = null;
        while (true)
        {
            var page = await store.ReadPageAsync(execution.OwnerId, alias, after, settings.Model, settings.Dimensions, ct);
            if (page is null)
            {
                break;
            }

            after = page.LastMessageId;
            if (page.Pending.Count == 0)
            {
                continue;
            }
            var generated = await GenerateAsync(page.Pending.Select(m =>
                $"Sender: {InboxReaderHttp.Clean(m.Sender, 256)}\nSubject: {NormalizeSubject(m.Subject)}\nSnippet: {InboxReaderHttp.Clean(m.Preview, 240)}"), ct);
            if (generated.Count != page.Pending.Count)
            {
                throw new InvalidOperationException("Embedding generator returned an unexpected number of vectors.");
            }

            count += await store.SavePageAsync(execution.Lease, alias, settings.Model, settings.Dimensions,
                page.Pending, generated.Select(embedding => embedding.Vector).ToArray(), ct);
        }
        return new JobOutcome(new JobResult([new TabSummary($"{execution.Id}-embeddings", payload.Title,
            $"{count} messages indexed", null, payload.Source)], [], 1, 0), "Inbox semantic index updated.");
    }

    private async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> inputs, CancellationToken ct)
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
        string.Join(' ', Regex.Replace(InboxReaderHttp.Clean(subject, 256), @"^(?:(?:re|fw|fwd)\s*:\s*)+",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

internal sealed record EmbeddingMessage(string ProviderMessageId, int ContentVersion, string Sender, string Subject,
    string? StoredPreview, string Preview);

internal sealed record EmbeddingPage(string LastMessageId, IReadOnlyList<EmbeddingMessage> Pending);

internal interface IMessageEmbeddingStore
{
    Task<EmbeddingPage?> ReadPageAsync(Guid ownerId, string alias, string? after, string model, int? dimensions, CancellationToken ct);
    Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct);
}

internal sealed class MessageEmbeddingStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache) : IMessageEmbeddingStore
{
    public async Task<EmbeddingPage?> ReadPageAsync(Guid ownerId, string alias, string? after, string model, int? dimensions, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var page = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias
                && (after == null || string.Compare(m.ProviderMessageId, after) > 0))
            .OrderBy(m => m.ProviderMessageId).Take(32)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview })
            .ToListAsync(ct);
        if (page.Count == 0)
        {
            return null;
        }

        var ids = page.Select(m => m.ProviderMessageId).ToArray();
        var stored = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && ids.Contains(e.ProviderMessageId))
            .ToDictionaryAsync(e => e.ProviderMessageId, ct);
        var pending = page.Where(m => !stored.TryGetValue(m.ProviderMessageId, out var old)
                || old.ContentVersion != m.ContentVersion || old.Model != model
                || dimensions is null || old.Dimensions != dimensions)
            .Select(m => new EmbeddingMessage(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview,
                InboxStore.ReadPreview(cache, ownerId, alias, m.ProviderMessageId, m.Preview))).ToArray();
        return new EmbeddingPage(page[^1].ProviderMessageId, pending);
    }

    public async Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct)
    {
        var count = 0;
        await using var db = await contexts.CreateDbContextAsync(lease.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("Embedding job lost its lease or was cancelled.");
        }
        for (var i = 0; i < pending.Count; i++)
        {
            var message = pending[i];
            // Sync can update/delete mail while the embedding service runs. Never save a stale vector.
            if (!await db.InboxMessages.AnyAsync(m => m.MailboxAlias == alias
                && m.ProviderMessageId == message.ProviderMessageId && m.ContentVersion == message.ContentVersion
                && m.Sender == message.Sender && m.Subject == message.Subject && m.Preview == message.StoredPreview, ct))
            {
                continue;
            }
            var values = vectors[i].ToArray();
            if (values.Length is < 1 or > 2000 || values.Any(v => !float.IsFinite(v))
                || (dimensions is int expected && values.Length != expected))
            {
                throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
            }
            var record = await db.MessageEmbeddings.SingleOrDefaultAsync(e =>
                e.MailboxAlias == alias && e.ProviderMessageId == message.ProviderMessageId, ct);
            if (record is null)
            {
                record = new MessageEmbedding { OwnerId = lease.OwnerId, MailboxAlias = alias, ProviderMessageId = message.ProviderMessageId };
                db.MessageEmbeddings.Add(record);
            }
            record.Model = model;
            record.Dimensions = values.Length;
            record.ContentVersion = message.ContentVersion;
            record.Vector = new Vector(values);
            count++;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<IReadOnlyList<string>> FindSimilarAsync(Guid ownerId, string alias, string messageId, int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var source = await db.MessageEmbeddings.AsNoTracking().SingleOrDefaultAsync(e =>
            e.MailboxAlias == alias && e.ProviderMessageId == messageId, ct);
        if (source is null)
        {
            return [];
        }
        if (source.Dimensions == 1536)
        {
            return await db.MessageEmbeddings.FromSql($"""
                SELECT * FROM message_embeddings
                WHERE "OwnerId" = {ownerId} AND "MailboxAlias" = {alias}
                  AND "Model" = {source.Model} AND "Dimensions" = 1536 AND "ProviderMessageId" <> {messageId}
                ORDER BY ("Vector"::vector(1536)) <=> {source.Vector}
                LIMIT {limit}
                """).Select(e => e.ProviderMessageId).ToListAsync(ct);
        }
        return await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && e.ProviderMessageId != messageId
                && e.Model == source.Model && e.Dimensions == source.Dimensions)
            .OrderBy(e => e.Vector.CosineDistance(source.Vector)).Take(limit)
            .Select(e => e.ProviderMessageId).ToListAsync(ct);
    }
}
