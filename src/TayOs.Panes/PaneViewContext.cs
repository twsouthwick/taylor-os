using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <param name="OwnerId">The signed-in owner whose changes the panes watch, or null when there is none.</param>
public sealed record PaneViewContext(
    IReadOnlyList<WorkItemProgress> WorkItems,
    string? AccountsOutcome,
    EventCallback<WorkItemProgress> Cancel,
    EventCallback<WorkItemProgress> Retry,
    EventCallback JobsChanged = default,
    Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>>? ReadJobLog = null,
    Guid? OwnerId = null)
{
    public Func<string, CancellationToken, Task<WorkItemProgress?>>? ReadJob { get; init; }
    public string? ChangeAccessAlias { get; init; }
    public ConnectedAccountAccess? AddAccess { get; init; }
    public AccountSetupContext? AccountSetup { get; init; }
    public string? AccountSetupProvider { get; init; }
    public EventCallback<ConnectionAddResult> ConnectionAdded { get; init; }
    public string? ConnectionAddConfirmation { get; init; }
    public IReadOnlySet<string>? HiddenPanes { get; init; }
    public bool DefaultPaneConfirmed { get; init; }
}

public abstract class PaneComponent : ComponentBase, IDisposable
{
    private readonly List<IDisposable> _watches = [];
    private bool _disposed;

    [Parameter, EditorRequired]
    public PaneViewContext Context { get; set; } = default!;

    [CascadingParameter]
    public PaneNavigation? Navigation { get; set; }

    /// <summary>The signed-in user the dashboard's user boundary cascades, or null outside a signed-in dashboard.</summary>
    [CascadingParameter]
    public ITayOsUser? User { get; set; }

    protected T RequireUserFeature<T>() where T : class => User?.Features.Get<T>()
        ?? throw new InvalidOperationException($"The pane's user is missing the {typeof(T).Name} feature.");

    /// <summary>
    /// Reloads and re-renders whenever <paramref name="topic"/> changes for the cascaded user, until the pane is disposed.
    /// Overlapping changes run one more reload after the current one. Does nothing without a user.
    /// </summary>
    protected void Watch(ChangeTopic topic, Func<Task> reload) => Watch([topic], reload);

    /// <summary>Reloads once for a change to any of <paramref name="topics"/>, as <see cref="Watch(ChangeTopic, Func{Task})"/>.</summary>
    protected void Watch(IReadOnlyCollection<ChangeTopic> topics, Func<Task> reload)
    {
        if (_disposed || User is null || topics.Count == 0)
            return;
        var changes = User.Changes;
        WatchTokens(topics.Distinct().Select(topic => (Func<IChangeToken>)(() => changes.Watch(topic))), reload);
    }

    protected void WatchUserFeatures(ITayOsUser user, Func<Task> reload) =>
        WatchTokens([() => user.ChangeToken], reload);

    private void WatchTokens(IEnumerable<Func<IChangeToken>> tokens, Func<Task> reload)
    {
        if (_disposed || User is null)
        {
            return;
        }

        var scheduled = 0;
        var running = false;
        var again = false;
        foreach (var token in tokens)
        {
            _watches.Add(ChangeToken.OnChange(token, Changed));
        }

        // Token callbacks can run on any thread. Changes before a scheduled reload starts are covered by its read.
        void Changed()
        {
            if (Interlocked.Exchange(ref scheduled, 1) == 0)
            {
                _ = InvokeAsync(ReloadAsync);
            }
        }

        // Runs on the renderer's dispatcher, so the flags need no lock.
        async Task ReloadAsync()
        {
            Volatile.Write(ref scheduled, 0);
            if (running)
            {
                again = true;
                return;
            }
            running = true;
            try
            {
                do
                {
                    again = false;
                    if (_disposed)
                    {
                        return;
                    }
                    await reload();
                    if (!_disposed)
                    {
                        StateHasChanged();
                    }
                }
                while (again);
            }
            catch (Exception exception)
            {
                // Expected failures are handled by the reload through IPaneFailures; anything else reaches the error boundary.
                if (!_disposed)
                {
                    await DispatchExceptionAsync(exception);
                }
            }
            finally
            {
                running = false;
            }
        }
    }

    void IDisposable.Dispose()
    {
        _disposed = true;
        foreach (var watch in _watches)
        {
            watch.Dispose();
        }
        _watches.Clear();
        Dispose(true);
    }

    /// <summary>Releases the pane's own resources; its watches are already disposed.</summary>
    protected virtual void Dispose(bool disposing)
    {
    }
}
