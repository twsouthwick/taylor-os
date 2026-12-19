using System.Net;
using System.Text.Json;

namespace TayOs.Services;

/// <summary>One Inbox read from a cursor, with the account's current access token.</summary>
internal sealed record InboxReadRequest(string AccessToken, string? Cursor, bool EntireInbox = false);

/// <summary>
/// One page of Inbox changes. <see cref="IsFullSnapshot"/> pages list every current message, so
/// messages missing from the whole snapshot were removed. Continue with <see cref="NextCursor"/>
/// while <see cref="HasMore"/> is true; only the cursor of the final page is a resumable cursor.
/// </summary>
internal sealed record InboxChanges(
    IReadOnlyList<InboxMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot);

/// <summary>Response checks shared by the account providers' OAuth, token and mail requests.</summary>
internal static class ProviderResponses
{
    internal static void ThrowIfUnavailable(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new AccountProviderException(AccountProviderFailure.Throttled);
        }
        if ((int)response.StatusCode >= 500)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    internal static string? ReadString(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
