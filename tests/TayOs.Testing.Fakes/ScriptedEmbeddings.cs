using Microsoft.Extensions.AI;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>Records each batch and returns finite vectors unless a test scripts the provider response.</summary>
public sealed class ScriptedEmbeddings(int? dimensions = 4) : IEmbeddingGenerator<string, Embedding<float>>
{
    public const string Model = "synthetic-v1";
    private readonly EmbeddingGeneratorMetadata _metadata = new("synthetic", null, Model, dimensions);

    public List<IReadOnlyList<string>> Calls { get; } = [];
    public IEnumerable<string> Inputs => Calls.SelectMany(call => call);
    public Func<Task>? BeforeRespond { get; set; }
    public Func<IReadOnlyList<string>, CancellationToken, Task<GeneratedEmbeddings<Embedding<float>>>>? Respond { get; init; }
    public IntegrationProvider? Provider { get; init; }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inputs = values.ToArray();
        Calls.Add(inputs);
        if (BeforeRespond is { } before)
            await before();
        if (Respond is { } respond)
            return await respond(inputs, cancellationToken);

        var size = dimensions ?? 4;
        return new GeneratedEmbeddings<Embedding<float>>(inputs.Select(input =>
        {
            var vector = new float[size];
            vector[0] = 1;
            if (size > 1)
                vector[1 + input.Length % (size - 1)] = 0.5f;
            return new Embedding<float>(vector);
        }));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null : serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
        : serviceType == typeof(IntegrationProvider) ? Provider : null;

    public void Dispose()
    {
    }
}
