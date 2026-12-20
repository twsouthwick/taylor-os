using System.Text.Json;
using TayOs.Accounts;

namespace TayOs.Calendar;

/// <summary>Reports an unreadable token response as unreadable calendar data rather than as a revoked grant.</summary>
public sealed class CalendarTokenSource(IAccessTokenSource tokens) : IAccessTokenSource
{
    public bool CanRetryRejected => tokens.CanRetryRejected;
    public Task<string> GetAsync(CancellationToken ct) => TranslateAsync(tokens.GetAsync(ct));
    public Task<string> RefreshAsync(CancellationToken ct) => TranslateAsync(tokens.RefreshAsync(ct));

    private static async Task<string> TranslateAsync(Task<string> token)
    {
        try
        {
            return await token;
        }
        catch (JsonException)
        {
            throw new CalendarPayloadException("token", "$");
        }
        catch (AccountProviderException ex) when (ex.InvalidTokenResponsePath is { } path)
        {
            throw new CalendarPayloadException("token", path);
        }
    }
}
