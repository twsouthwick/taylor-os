using Microsoft.Extensions.Primitives;
using TayOs.Models;

namespace TayOs.Services;

public interface IOwnerChanges
{
    /// <summary>
    /// Gets a one-shot invalidation token for an owner and topic. A topic without an alias also
    /// watches its alias-specific changes. Acquire a fresh token before each read to catch changes
    /// during the read. The token can also fire on a poll deadline; always re-read persisted state.
    /// </summary>
    IChangeToken Watch(Guid ownerId, ChangeTopic topic);
}
