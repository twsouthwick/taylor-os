using Microsoft.Extensions.Logging;
using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

/// <summary>
/// The explicitly selected mailbox provider for Copilot tools, and the jobs queued for it from Settings.
/// Selection is always explicit, matching the extension's explicit-selection safety model.
/// </summary>
public sealed class MailProviderSelection(MailPaneSession session, IMailboxSelection store)
{
    // Changes whenever the selected mailbox changes, so a slow action can't report into a newer selection.
    private int _version;
    private bool _updatingSelection;

    public MailboxSelection? Mailbox { get; private set; }
    public string SelectedAlias { get; private set; } = "Not selected";
    public string StatusMessage { get; private set; } = string.Empty;
    public string? JobMessage { get; private set; }
    public bool Submitting { get; private set; }
    public bool CanSelect => session.SignedIn && !_updatingSelection;

    public IReadOnlyList<RecommendationItem> Recommendations => session.WorkItems
        .Where(item => item.ConnectionAlias == SelectedAlias)
        .SelectMany(item => item.Recommendations)
        .Take(3).ToList();

    /// <summary>Restores the owner's previous explicit selection, persisted across restarts, without defaulting silently.</summary>
    public async Task LoadAsync()
    {
        if (!session.SignedIn)
        {
            StatusMessage = "Sign in with an owner identity to load saved mailbox state.";
            return;
        }
        if (!CanSelect)
        {
            return;
        }

        _updatingSelection = true;
        try
        {
            Mailbox = await store.LoadAsync(session.Lifetime);
            SelectedAlias = Mailbox?.Alias ?? "Not selected";
            StatusMessage = Mailbox?.Status ?? "Choose a mailbox to continue.";
        }
        finally
        {
            _updatingSelection = false;
        }
    }

    public async Task SelectAsync(string alias)
    {
        if (!CanSelect)
        {
            return;
        }

        _updatingSelection = true;
        try
        {
            Mailbox = await store.SelectAsync(alias, session.Time.GetUtcNow(), session.Lifetime);
            SelectedAlias = Mailbox.Alias;
            _version++;
            JobMessage = null;
            StatusMessage = Mailbox.Status;
        }
        finally
        {
            _updatingSelection = false;
        }
        await session.RenderAsync();
    }

    public async Task QueueAsync(JobKind kind, string title)
    {
        if (!CanSelect || Mailbox is null || Submitting)
        {
            return;
        }

        var alias = SelectedAlias;
        var version = _version;
        string message;
        Submitting = true;
        try
        {
            var job = await session.Orchestrator.QueueAsync(new TabWorkRequest(
                Guid.NewGuid().ToString("N"), "mail", title, Kind: kind, ConnectionAlias: alias), session.Lifetime);
            message = $"{job.Title}: {job.StatusLabel}. See Queue for details.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing dashboard job {Kind}.", kind);
            message = "Job submission could not be confirmed. Check Queue before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue dashboard job {Kind}.", kind);
            message = "Could not queue the job. Check the selected mailbox or prepare a new preview.";
        }
        finally
        {
            Submitting = false;
        }

        // The job still runs for the mailbox it was queued for and appears in Queue; only the
        // inline status is dropped when the user has since switched mailboxes.
        if (version == _version)
        {
            JobMessage = message;
        }
        await session.RenderAsync();
    }
}
