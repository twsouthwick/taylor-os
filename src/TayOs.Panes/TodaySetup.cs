using TayOs.Models;

namespace TayOs.Components.Panes;

/// <summary>
/// A kind of source an owner can add, contributed by the pane that owns it. Today uses these to show a welcome area while
/// the owner has no sources, and a compact way to add more once it does. Register it from the pane's
/// <c>Add&lt;Pane&gt;PaneInputs()</c> extension with <c>TryAddEnumerable</c>; registration order is the order of its choices.
/// </summary>
public interface ITodaySetupSource
{
    /// <summary>How to add a source of this kind on this server, or null when it can't be set up here.</summary>
    TodaySetupChoice? Choice { get; }

    /// <summary>Owner changes that can add or remove a source of this kind.</summary>
    IReadOnlyList<ChangeTopic> Topics { get; }

    /// <summary>
    /// Whether the current owner has a source of this kind, including one that is paused, still syncing or needs repair.
    /// </summary>
    Task<bool> HasSourcesAsync(CancellationToken ct);
}

/// <summary>An action that opens a targeted setup destination. Today leads with the primary choice when there is one.</summary>
public sealed record TodaySetupChoice(string Label, string Href, bool Primary = false);
