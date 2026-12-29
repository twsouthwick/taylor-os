using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes;

public sealed record PaneVisibilitySnapshot(IReadOnlySet<string> HiddenPanes, bool DefaultPaneConfirmed)
{
    /// <summary>The owner's navigation entries from <see cref="IPaneEntrySource"/> panes, in registration then source order.</summary>
    public IReadOnlyList<PaneEntry> Entries { get; init; } = [];

    /// <summary>The first entry shown in navigation, which the root path opens before the default pane.</summary>
    public PaneDestination? Landing => Entries.FirstOrDefault(entry => entry.InNavigation)?.Destination;
}

/// <summary>
/// An owner's own navigation entry, such as a saved page. It opens a destination of the pane that supplied it and comes
/// before the registered panes in navigation.
/// </summary>
public sealed record PaneEntry(string Id, string Title, string Icon, PaneDestination Destination)
{
    /// <summary>Whether navigation lists the entry. An unlisted entry stays reachable at its route.</summary>
    public bool InNavigation { get; init; } = true;

    /// <summary>What the entry renders, such as a page made from a template; null renders through the supplying pane.</summary>
    public RenderFragment<PaneViewContext>? Content { get; init; }

    /// <summary>A registered pane whose availability the entry follows: while it's hidden for the owner, navigation doesn't list the entry.</summary>
    public string? RequiresPane { get; init; }
}

/// <summary>
/// A pane that renders the owner's pages made from its <see cref="Template"/> at <c>/p/{id}</c>, and its starter page at
/// its own route. Navigation lists those pages only while the pane is available for the owner.
/// </summary>
public interface IPageTemplateView : IPaneView
{
    PageTemplate Template { get; }
}

/// <summary>A pane that adds the owner's own entries to navigation.</summary>
public interface IPaneEntrySource
{
    /// <summary>Published when the owner's entries change.</summary>
    ChangeTopic EntriesChanged { get; }

    Task<IReadOnlyList<PaneEntry>> ReadEntriesAsync(ITayOsUser user, CancellationToken ct);
}

public sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context, IReadOnlySet<string>? hiddenPanes = null,
        IReadOnlyList<PaneEntry>? entries = null)
    {
        context = context with { HiddenPanes = hiddenPanes };
        var visible = panes.Where(pane => hiddenPanes?.Contains(pane.Id) != true).ToArray();
        var hosts = visible.ToDictionary(pane => pane.Id, StringComparer.Ordinal);
        var entryTabs = (entries ?? []).Where(entry => hosts.ContainsKey(entry.Destination.PaneId)).Select(entry =>
        {
            var host = hosts[entry.Destination.PaneId];
            return new DashboardTab
            {
                Id = $"{host.Id}:{entry.Id}",
                Title = entry.Title,
                Icon = entry.Icon,
                Destination = entry.Destination,
                InNavigation = entry.InNavigation,
                ShowsWorkQueue = host.ShowsWorkQueue,
                KeysContentByItem = host.KeysContentByItem,
                ControlPage = new(entry.Content ?? host.Content, context)
            };
        });
        return entryTabs.Concat(visible.Select(pane => new DashboardTab
        {
            Id = pane.Id,
            Title = pane.Title,
            Icon = pane.Icon,
            Group = pane.Group,
            TabGroup = pane.TabGroup,
            ShowsWorkQueue = pane.ShowsWorkQueue,
            KeysContentByItem = pane.KeysContentByItem,
            ControlPage = new(pane.Content, context)
        })).ToArray();
    }

    /// <summary>Changes when the user's features or any pane's entries change.</summary>
    public IChangeToken Watch(ITayOsUser user)
    {
        var sources = panes.OfType<IPaneEntrySource>().ToArray();
        if (sources.Length == 0)
            return user.ChangeToken;
        var changes = user.Changes;
        return new CompositeChangeToken([user.ChangeToken, .. sources.Select(source => changes.Watch(source.EntriesChanged))]);
    }

    /// <param name="previous">
    /// The owner's last snapshot. A pane hidden once its requirement holds keeps it after a failed read, and a source keeps
    /// its entries after a failed read.
    /// </param>
    public async Task<PaneVisibilitySnapshot> ReadVisibilityAsync(ITayOsUser user, IPaneFailures failures, ILogger logger,
        PaneVisibilitySnapshot? previous, CancellationToken ct)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var defaultConfirmed = false;
        var entries = new List<PaneEntry>();
        foreach (var pane in panes)
        {
            var available = pane.Visibility.Requirement is { } requirement
                ? await requirement.ReadAsync(user, failures, logger, ct) : true;
            if (pane.Visibility.HiddenWhenMet
                    ? available ?? previous?.HiddenPanes.Contains(pane.Id) == true
                    : available is false)
                hidden.Add(pane.Id);
            if (pane.IsDefaultRoute)
                defaultConfirmed = available is true;
            if (pane is IPaneEntrySource source)
                entries.AddRange(await ReadEntriesAsync(pane.Id, source, user, failures, logger, previous, ct));
        }
        return new(hidden, defaultConfirmed)
        {
            Entries = [.. entries.Select(entry => entry.RequiresPane is { } required && hidden.Contains(required)
                ? entry with { InNavigation = false } : entry)]
        };
    }

    private static async Task<IEnumerable<PaneEntry>> ReadEntriesAsync(string paneId, IPaneEntrySource source, ITayOsUser user,
        IPaneFailures failures, ILogger logger, PaneVisibilitySnapshot? previous, CancellationToken ct)
    {
        try
        {
            return (await source.ReadEntriesAsync(user, ct)).Where(entry => entry.Destination.PaneId == paneId).ToArray();
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Navigation entries for {PaneId} couldn't be read ({FailureType}); keeping the last ones.",
                paneId, exception.GetType().Name);
            return previous?.Entries.Where(entry => entry.Destination.PaneId == paneId) ?? [];
        }
    }

    public IEnumerable<PaneControl> TodayControls() => panes.SelectMany(pane => pane.TodayControls);
}
