using Microsoft.Extensions.Logging;

namespace TayOs.Components.Panes.Agents;

/// <summary>The built-in agent catalog, the chosen agent, its source selections and the run approval.</summary>
internal sealed class BuiltInAgentsState(IBuiltInAgents catalog, IPaneFailures failures, ILogger logger, CancellationToken lifetime)
{
    private readonly Dictionary<string, string> _selections = new(StringComparer.Ordinal);

    private (string Id, string Version)? _selected;
    private string? _runBlocked;
    public BuiltInAgentCard? Selected { get; private set; }
    public IReadOnlyDictionary<string, string> Selections => _selections;
    public bool Approved { get; private set; }
    public bool Starting { get; private set; }
    public bool UpdatingVisibility { get; private set; }
    public bool ConfirmRemove { get; set; }
    public bool Busy => Starting || UpdatingVisibility;
    public string? Notice { get; private set; }

    public void Reconcile(IReadOnlyList<BuiltInAgentCard> cards, string? runBlocked)
    {
        var selected = cards.FirstOrDefault(card => !card.Hidden && (card.Id, card.Version) == _selected);
        if (selected is null)
        {
            if (_selected is not null) Select(null);
        }
        else
        {
            if (Selected is { } previous && !SameRunInputs(previous, selected))
            {
                _selections.Clear();
                Approved = false;
            }
            Selected = selected;
        }

        if (_runBlocked != runBlocked) Approved = false;
        _runBlocked = runBlocked;
    }

    private static bool SameRunInputs(BuiltInAgentCard previous, BuiltInAgentCard current) =>
        previous.Fingerprint == current.Fingerprint
        && previous.MinimumSources == current.MinimumSources
        && previous.StartsOutsideCatalog == current.StartsOutsideCatalog
        && previous.Sources.Count == current.Sources.Count
        && previous.Sources.Zip(current.Sources).All(pair =>
            (pair.First with { Options = pair.Second.Options }) == pair.Second
            && pair.First.Options.SequenceEqual(pair.Second.Options));

    public void Select(BuiltInAgentCard? card)
    {
        Selected = card;
        _selected = card is null ? null : (card.Id, card.Version);
        Reset();
    }

    public void SetSource(string toolId, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) _selections.Remove(toolId);
        else _selections[toolId] = value;
        Approved = false;
        Notice = null;
    }

    public void Approve(bool approved) => Approved = approved;

    public bool CanStart(BuiltInAgentCard card, string? runBlocked) => !Busy && Approved && runBlocked is null
        && !card.Hidden && !card.StartsOutsideCatalog && HasSources(card);

    public bool HasSources(BuiltInAgentCard card) => _selections.Count >= card.MinimumSources
        && card.Sources.All(source => !source.Required || _selections.ContainsKey(source.Id));

    public BuiltInAgentCopy? Copy() => Selected is { } card
        ? new(card.Id, card.Version, new Dictionary<string, string>(_selections))
        : null;

    /// <summary>Starts the selected agent and returns the queued run, or null when it didn't start.</summary>
    public async Task<Guid?> StartAsync(string? runBlocked)
    {
        if (Selected is not { } card || !CanStart(card, runBlocked))
        {
            return null;
        }
        Starting = true;
        Notice = null;
        try
        {
            var result = await catalog.StartAsync(card.Id, card.Version, new Dictionary<string, string>(_selections), Approved, lifetime);
            Approved = false;
            Notice = result.Error;
            return result.RunId;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not confirm built-in agent start ({ExceptionType}).", exception.GetType().Name);
            Notice = "Couldn't confirm that the run started. Check run history before trying again.";
            Approved = false;
        }
        finally
        {
            Starting = false;
        }
        return null;
    }

    public async Task<bool> SetHiddenAsync(BuiltInAgentCard card, bool hidden)
    {
        if (Busy) return false;
        UpdatingVisibility = true;
        Notice = null;
        try
        {
            Notice = await catalog.SetHiddenAsync(card.Id, card.Version, hidden, lifetime);
            return Notice is null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not confirm built-in agent visibility ({ExceptionType}).", error.GetType().Name);
            Notice = "Couldn't confirm the change to My agents. Refresh your list and try again.";
        }
        finally
        {
            UpdatingVisibility = false;
        }
        return false;
    }

    private void Reset()
    {
        _selections.Clear();
        Approved = false;
        ConfirmRemove = false;
        if (!Busy) Notice = null;
    }
}
