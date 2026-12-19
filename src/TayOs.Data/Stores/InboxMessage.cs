namespace TayOs.Services;

internal sealed record InboxMessage(string Id, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsRead, string? Preview,
    string? ConversationId = null)
{
    public Uri? OneClickUnsubscribeEndpoint { get; init; }
}

internal static class InboxUnsubscribe
{
    internal static bool TryNormalize(Uri endpoint, out Uri normalized) =>
        PublicDestinationPolicy.TryNormalize(endpoint, requireHttps: true, out normalized) && normalized.IsDefaultPort;
}

/// <summary>A read-only Inbox read. Pass <see cref="Cursor"/> null to start a full snapshot.</summary>
