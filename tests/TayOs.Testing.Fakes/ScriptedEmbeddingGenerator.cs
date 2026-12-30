using Microsoft.Extensions.AI;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Records every batch of inputs and returns a distinct finite vector per input, unless <see cref="Respond"/> scripts the
/// reply. Its metadata names <see cref="Model"/> and the configured <c>dimensions</c>.
/// </summary>
public sealed class ScriptedEmbeddingGenerator(int? dimensions = 4) : IEmbeddingGenerator<string, Embedding<float>>
{
    public const string Model = "synthetic-v1";

    private readonly EmbeddingGeneratorMetadata _metadata = new("synthetic", null, Model, dimensions);
    private readonly List<IReadOnlyList<string>> _calls = [];
    private readonly Lock _gate = new();

    /// <summary>Every batch the generator was asked to embed, in order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Calls
    {
        get
        {
            lock (_gate)
                return _calls.ToArray();
        }
    }

    public IReadOnlyList<string> Inputs => [.. Calls.SelectMany(call => call)];

    public Func<IReadOnlyList<string>, CancellationToken, Task<GeneratedEmbeddings<Embedding<float>>>>? Respond { get; set; }

    public void Clear()
    {
        lock (_gate)
            _calls.Clear();
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        lock (_gate)
            _calls.Add(inputs);
        if (Respond is { } respond)
            return await respond(inputs, cancellationToken);
        var size = dimensions ?? 4;
        return new GeneratedEmbeddings<Embedding<float>>(inputs.Select(input =>
        {
            var vector = new float[size];
            vector[0] = 1;
            vector[1 + (input.Length % (size - 1))] = 0.5f;
            return new Embedding<float>(vector);
        }));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

    public void Dispose()
    {
    }
}
