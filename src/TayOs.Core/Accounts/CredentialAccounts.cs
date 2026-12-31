namespace TayOs.Accounts;

public enum AccountCredentialFieldKind { Text, Address, Secret }

/// <summary>Form metadata only. Submitted values are never put back into this model.</summary>
public sealed record AccountCredentialField(string Name, string Label, AccountCredentialFieldKind Kind, bool Required = true)
{
    /// <summary>Optional provider guidance shown with the field, such as which kind of password the server needs.</summary>
    public string? Help { get; init; }

    public string FormName => $"credential.{Name}";
}

/// <summary>A server address (which may itself be secret) and an optional HTTP Authorization header.</summary>
public sealed record ServerAccountCredential(Uri Address, string? Authorization = null)
{
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    /// <summary>The host-confirmed private IP, stored with the protected credential. Providers do not set it.</summary>
    public string? ConfirmedAddress { get; init; }

    public override string ToString() => nameof(ServerAccountCredential);
}

/// <summary>Safe marker for Settings; carries no credential or endpoint details.</summary>
public sealed record AccountCredentialUpdateRequired;

/// <summary>Expiry metadata only; contains no credential or endpoint details.</summary>
public sealed class AccountKeyCredential(DateTimeOffset? expiresAtUtc, TimeProvider time)
{
    public DateTimeOffset? ExpiresAtUtc => expiresAtUtc;
    public bool IsExpired => expiresAtUtc <= time.GetUtcNow();
    public int? DaysRemaining => expiresAtUtc is { } expiry
        ? Math.Max(0, (int)Math.Ceiling((expiry - time.GetUtcNow()).TotalDays)) : null;

    public Task WaitForNextChangeAsync(CancellationToken ct)
    {
        if (expiresAtUtc is not { } expiry || expiry - time.GetUtcNow() is not { Ticks: > 0 } remaining)
            return Task.CompletedTask;

        var untilNextDay = remaining - TimeSpan.FromDays(Math.Ceiling(remaining.TotalDays) - 1);
        return Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(untilNextDay.TotalMilliseconds)), time, ct);
    }
}

/// <summary>Provider-authored feedback must be safe to show to the owner and must never include submitted values.</summary>
public abstract record CredentialVerification
{
    private CredentialVerification() { }

    public sealed record Accepted(ProviderAccount Profile, DateTimeOffset? ExpiresAtUtc = null) : CredentialVerification;
    public sealed record Refused(string Reason) : CredentialVerification;
    public sealed record Confirm(ProviderAccount Profile, string Warning, DateTimeOffset? ExpiresAtUtc = null) : CredentialVerification;
}
/// <summary>Safe Settings marker for a private credential connection that uses unencrypted HTTP.</summary>
public sealed record AccountCredentialUsesHttp;

/// <summary>An opt-in, owner-initiated check using the saved account's authenticated client.</summary>
public interface ICredentialConnectionCheck
{
    Task<bool> CheckAsync(CancellationToken ct);
}

public interface ICredentialAccountProvider : IAccountProvider
{
    /// <summary>Use key-specific Settings labels, including for keys with no expiry.</summary>
    bool UsesKey => this is ICredentialAccountExchange or ICredentialAccountTokenSource;

    /// <summary>
    /// The request header that carries the credential's <see cref="ServerAccountCredential.Authorization"/> value.
    /// Null sends it as the standard Authorization header. A custom header's value must be a single header token,
    /// and reserved, hop-by-hop, proxy and forwarding header names are refused.
    /// </summary>
    string? CredentialHeader => null;

    /// <summary>
    /// A safe, fixed reason to refuse submitted values before anything is sent, such as a key type the provider can't use.
    /// Return null to continue with <see cref="Validate"/>. Never include the submitted values in the reason.
    /// </summary>
    string? RefuseInput(IReadOnlyDictionary<string, string> fields) => null;

    /// <summary>Validates and normalizes submitted values. Return null for invalid input; never include it in errors.</summary>
    ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields);

    /// <summary>
    /// Verify the selected access through a read using the supplied authenticated client.
    /// Return a stable, non-secret identity and safe default display name, or null if verification failed.
    /// </summary>
    Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct);

    /// <summary>Verify access and optionally refuse a key or require owner confirmation.</summary>
    async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
        await VerifyAsync(client, access, ct) is { } profile ? new CredentialVerification.Accepted(profile) : null;
}

/// <summary>Exchange submitted values for a storable credential. Never return the submitted password.</summary>
public interface ICredentialAccountExchange : ICredentialAccountProvider
{
    Task<ServerAccountCredential?> ExchangeAsync(HttpClient client, IReadOnlyDictionary<string, string> fields,
        CancellationToken ct);
}

/// <summary>Exchange a saved key for authorization for the same origin. The supplied client authenticates with the key.</summary>
public interface ICredentialAccountTokenSource : ICredentialAccountProvider
{
    Task<CredentialAccessToken> GetAccessTokenAsync(HttpClient client, CancellationToken ct);
}

public sealed record CredentialAccessToken(string Authorization, DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => nameof(CredentialAccessToken);
}
