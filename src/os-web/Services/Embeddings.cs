using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record EmbeddingSettings(string Endpoint, string Model, string Key, int? Dimensions,
    double SimilarityThreshold = EmbeddingSettings.DefaultSimilarityThreshold)
{
    /// <summary>The cosine similarity at or above which cleanup groups or protects mail as similar in meaning.</summary>
    public const double DefaultSimilarityThreshold = 0.85;

    public override string ToString() => nameof(EmbeddingSettings);

    public SemanticCleanupOptions Cleanup => new(Model, SimilarityThreshold);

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
        var rawThreshold = configuration["EMBEDDINGS_SIMILARITY_THRESHOLD"];
        var threshold = DefaultSimilarityThreshold;
        if (!string.IsNullOrWhiteSpace(rawThreshold))
        {
            if (!double.TryParse(rawThreshold, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out threshold) || !(threshold is > 0 and <= 1))
            {
                diagnostic = "Embeddings disabled: EMBEDDINGS_SIMILARITY_THRESHOLD must be greater than 0 and at most 1.";
                return null;
            }
        }
        return new EmbeddingSettings(endpoint, configuration[names[1]]!, configuration[names[2]]!, dimensions, threshold);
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
                $"Sender: {InboxText.Clean(m.Sender, 256)}\nSubject: {NormalizeSubject(m.Subject)}\nSnippet: {InboxText.Clean(m.Preview, 240)}"), ct);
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
        string.Join(' ', Regex.Replace(InboxText.Clean(subject, 256), @"^(?:(?:re|fw|fwd)\s*:\s*)+",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
