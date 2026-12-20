using Microsoft.Extensions.Logging;

namespace TayOs.Components.Panes.AgentRuns;

/// <summary>The built-in agent catalog, the chosen agent, its source selections and the run approval.</summary>
internal sealed class BuiltInAgentsState(IBuiltInAgentsPaneSource catalog, IPaneFailures failures, ILogger logger, CancellationToken lifetime)
{
    private readonly Dictionary<string, string> _selections = new(StringComparer.Ordinal);

    public BuiltInAgentsPage? Page { get; private set; }
    public int SelectedIndex { get; private set; } = -1;
    public IReadOnlyDictionary<string, string> Selections => _selections;
    public bool Approved { get; private set; }
    public bool Starting { get; private set; }
    public bool LoadFailed { get; private set; }
    public string? Notice { get; private set; }

    public BuiltInAgentCard? Selected => Page is { } page && SelectedIndex >= 0 && SelectedIndex < page.Agents.Count
        ? page.Agents[SelectedIndex] : null;

    public async Task LoadAsync()
    {
        var selected = Selected;
        Reset();
        Page = null;
        LoadFailed = false;
        try
        {
            var page = await catalog.LoadAsync(lifetime);
            Page = page;
            SelectedIndex = -1;
            for (var i = 0; selected is not null && i < page.Agents.Count; i++)
            {
                if (page.Agents[i].Id == selected.Id && page.Agents[i].Version == selected.Version)
                {
                    SelectedIndex = i;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not load built-in agents ({ExceptionType}).", exception.GetType().Name);
            LoadFailed = true;
        }
    }

    public void Select(int index)
    {
        SelectedIndex = index;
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

    public bool CanStart(BuiltInAgentCard card) => !Starting && Approved && Page?.RunBlocked is null
        && !card.StartsOutsideCatalog && HasSources(card);

    public bool HasSources(BuiltInAgentCard card) => _selections.Count >= card.MinimumSources
        && card.Sources.All(source => !source.Required || _selections.ContainsKey(source.Id));

    public BuiltInAgentCopy? Copy() => Selected is { } card
        ? new(card.Id, card.Version, new Dictionary<string, string>(_selections))
        : null;

    /// <summary>Starts the selected agent and returns the queued run, or null when it didn't start.</summary>
    public async Task<Guid?> StartAsync()
    {
        if (Selected is not { } card || !CanStart(card))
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

    private void Reset()
    {
        _selections.Clear();
        Approved = false;
        Notice = null;
    }
}
