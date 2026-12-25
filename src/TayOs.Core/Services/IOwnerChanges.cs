using Microsoft.Extensions.Primitives;
using TayOs.Models;

namespace TayOs.Services;

public interface IOwnerChanges
{
    /// <summary>
    /// Gets a one-shot invalidation token for the current user's topic. A topic without an alias also
    /// watches its alias-specific changes. Acquire a fresh token before each read to catch changes
    /// during the read. The token can also fire on a poll deadline; always re-read persisted state.
    /// </summary>
    IChangeToken Watch(ChangeTopic topic);
}

/// <summary>
/// Watches one opened user's change topics. <c>TayOsUsers</c> seeds it as a feature bound to that owner before the user
/// feature chain runs, so it never depends on which scope reads it.
/// </summary>
public interface IUserChanges : IOwnerChanges;

/// <summary>
/// Notifies an owner's change-token subscribers. Publish only after the change commits, so a subscriber that re-reads on
/// the token sees it. Publishing a topic with an alias also fires that topic's watchers without one.
/// </summary>
public interface IOwnerChangePublisher
{
    void Publish(Guid ownerId, ChangeTopic topic);
}
