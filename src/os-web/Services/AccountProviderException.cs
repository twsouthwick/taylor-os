namespace TayOs.Services;

/// <summary>How a provider request failed, for mail and calendar alike.</summary>
internal enum AccountProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired, Incomplete }

/// <summary>A provider request failed. The message is only the failure kind, never provider text.</summary>
internal sealed class AccountProviderException(AccountProviderFailure failure) : Exception(failure.ToString())
{
    public AccountProviderFailure Failure { get; } = failure;
    public string? InvalidTokenResponsePath { get; init; }
}

// Stage and path are parser-owned metadata, never taken from the response.
internal sealed class CalendarPayloadException(string stage, string jsonPath)
    : Exception("The provider returned unreadable calendar or authorization data.")
{
    public string Stage { get; } = stage;
    public string JsonPath { get; } = jsonPath;
}
