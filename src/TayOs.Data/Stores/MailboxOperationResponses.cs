using System.Text.Json;

namespace TayOs.Data;

internal static class MailboxOperationResponses
{
    internal static string LiveMailboxUnavailable(string alias, string? operationId = null) =>
        JsonSerializer.Serialize(new
        {
            selectedMailbox = alias, operationId, status = "unavailable",
            message = "Live mailbox operations are not enabled. The dashboard uses sample data only."
        });
}
