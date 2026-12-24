using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TayOs.Ai;

internal sealed record EmbeddingSettings(string Endpoint, string Model, string Key, int? Dimensions,
    double SimilarityThreshold = EmbeddingSettings.DefaultSimilarityThreshold)
{
    /// <summary>The cosine similarity at or above which cleanup groups or protects mail as similar in meaning.</summary>
    public const double DefaultSimilarityThreshold = 0.85;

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
    /// <summary>
    /// Registers the configured embeddings endpoint as the <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>. Without a
    /// valid configuration nothing is registered, and any configuration problem is logged at startup.
    /// </summary>
    internal static string? AddTayOsEmbeddings(this IServiceCollection services, IConfiguration configuration)
    {
        if (EmbeddingSettings.Read(configuration, out var diagnostic) is not { } settings)
        {
            if (diagnostic is not null)
            {
                services.AddHostedService(provider => new EmbeddingDiagnostic(
                    provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EmbeddingSettings)), diagnostic));
            }
            return diagnostic;
        }
        services.AddSingleton(settings);
        services.AddHttpClient<EndpointEmbeddingGenerator>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp => sp.GetRequiredService<EndpointEmbeddingGenerator>());
        return null;
    }
}

internal sealed class EmbeddingDiagnostic(ILogger logger, string diagnostic) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogWarning("{EmbeddingDiagnostic}", diagnostic);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
        var rows = document.RootElement.GetProperty("data");
        var count = rows.GetArrayLength();
        if (count != input.Length)
        {
            throw new InvalidOperationException("Embedding provider returned an unexpected number of vectors.");
        }

        var orderedRows = new JsonElement[count];
        foreach (var row in rows.EnumerateArray())
        {
            var index = row.GetProperty("index").GetInt32();
            if (index < 0 || index >= count || orderedRows[index].ValueKind != JsonValueKind.Undefined)
            {
                throw new InvalidOperationException("Embedding provider returned invalid vector indexes.");
            }
            orderedRows[index] = row;
        }

        var results = new GeneratedEmbeddings<Embedding<float>>(count);
        foreach (var row in orderedRows)
        {
            var embedding = row.GetProperty("embedding");
            var length = embedding.GetArrayLength();
            if (length is < 1 or > 2000 || (settings.Dimensions is int expected && length != expected))
            {
                throw new InvalidOperationException("Embedding provider returned invalid vector dimensions or values.");
            }

            var vector = new float[length];
            var i = 0;
            foreach (var element in embedding.EnumerateArray())
            {
                var value = element.GetSingle();
                if (!float.IsFinite(value))
                {
                    throw new InvalidOperationException("Embedding provider returned invalid vector dimensions or values.");
                }
                vector[i++] = value;
            }
            results.Add(new Embedding<float>(vector));
        }
        return results;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(EmbeddingGeneratorMetadata)
            ? new EmbeddingGeneratorMetadata("openai-compatible", new Uri(settings.Endpoint), settings.Model, settings.Dimensions)
        : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() => http.Dispose();
}
