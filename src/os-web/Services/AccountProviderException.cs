namespace TayOs.Services;

/// <summary>How a provider request failed, for mail and calendar alike.</summary>
internal enum AccountProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired, Incomplete }

/// <summary>A provider request failed. The message is only the failure kind, never provider text.</summary>
internal sealed class AccountProviderException(AccountProviderFailure failure) : Exception(failure.ToString())
{
    public AccountProviderFailure Failure { get; } = failure;
    public string? InvalidTokenResponsePath { get; init; }
}

// Stage, path and detail are parser-owned metadata, never response values. Detail is a redacted structural description.
internal sealed class CalendarPayloadException(string stage, string jsonPath, string? detail = null)
    : Exception("The provider returned unreadable calendar or authorization data.")
{
    public string Stage { get; } = stage;
    public string JsonPath { get; } = jsonPath;
    public string? Detail { get; } = detail;
}
