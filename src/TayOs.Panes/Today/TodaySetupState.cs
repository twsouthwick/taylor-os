using Microsoft.Extensions.Logging;

namespace TayOs.Components.Panes.Today;

/// <summary>Whether the owner has each kind of source its panes contribute, and how to add more.</summary>
internal sealed class TodaySetupState(IReadOnlyList<ITodaySetupSource> sources, IPaneFailures failures, ILogger logger)
{
    // Null until read; a failed read stays unknown so Today never shows the welcome to an owner who may have sources.
    private readonly bool?[] _hasSources = new bool?[sources.Count];
    private readonly bool[] _read = new bool[sources.Count];
    private readonly int[] _versions = new int[sources.Count];
    private Guid? _owner;

    public IReadOnlyList<ITodaySetupSource> Sources => sources;

    public bool IsOwner(Guid owner) => _owner == owner;

    /// <summary>Whether every source has been read for the current owner.</summary>
    public bool Loaded => _owner is not null && _read.All(read => read);

    /// <summary>The owner has no sources of any kind, so Today leads with the welcome area.</summary>
    public bool Welcome => sources.Count > 0 && Loaded && _hasSources.All(has => has == false);

    /// <summary>Whether to hold content that depends on the owner having sources until they're known.</summary>
    public bool Pending => sources.Count > 0 && _owner is not null && !Loaded;

    /// <summary>The choices this server supports, primary first and otherwise in registration order.</summary>
    public IReadOnlyList<TodaySetupChoice> Choices() =>
        sources.Select(source => source.Choice).OfType<TodaySetupChoice>().OrderByDescending(choice => choice.Primary).ToArray();

    /// <summary>Reads every source for <paramref name="owner"/>, forgetting what was read for another owner.</summary>
    public Task LoadAsync(Guid owner, CancellationToken ct)
    {
        if (_owner != owner)
        {
            _owner = owner;
            Array.Clear(_hasSources);
            Array.Clear(_read);
        }
        return Task.WhenAll(Enumerable.Range(0, sources.Count).Select(index => ReadAsync(index, owner, ct)));
    }

    public void Reset()
    {
        _owner = null;
        Array.Clear(_hasSources);
        Array.Clear(_read);
    }

    /// <summary>Rereads one kind of source after it changes, leaving the others as they are.</summary>
    public async Task ReadAsync(int index, Guid owner, CancellationToken ct)
    {
        if (_owner != owner) return;
        var version = ++_versions[index];
        bool? hasSources;
        try
        {
            hasSources = await sources[index].HasSourcesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex) || failures.IsSavedDataUnavailable(ex))
        {
            logger.LogWarning("Could not read a Today setup source ({FailureType}).", ex.GetType().Name);
            hasSources = null;
        }
        if (_owner != owner || version != _versions[index]) return;
        _hasSources[index] = hasSources;
        _read[index] = true;
    }
}
