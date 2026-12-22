namespace TayOs.Models;

public sealed record NewsRefreshPayload(Guid[] SubscriptionIds, Guid[]? OpmlListIds = null);
