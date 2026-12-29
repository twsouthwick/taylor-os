using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal interface IAssistanceUsage
{
    IReadOnlyList<ChangeTopic> ChangeTopics { get; }
    Task<string?> ReadReasonAsync(ITayOsUser user, IntegrationProvider provider, CancellationToken ct);
}
