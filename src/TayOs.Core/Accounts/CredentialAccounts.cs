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
    /// <summary>The host-confirmed private IP, stored with the protected credential. Providers do not set it.</summary>
    public string? ConfirmedAddress { get; init; }

    public override string ToString() => nameof(ServerAccountCredential);
}

/// <summary>Safe marker for Settings; carries no credential or endpoint details.</summary>
public sealed record AccountCredentialUpdateRequired;

/// <summary>Safe Settings marker for a private credential connection that uses unencrypted HTTP.</summary>
public sealed record AccountCredentialUsesHttp;

public interface ICredentialAccountProvider : IAccountProvider
{
    /// <summary>Validates and normalizes submitted values. Return null for invalid input; never include it in errors.</summary>
    ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields);

    /// <summary>
    /// Verify the selected access through a read using the supplied authenticated client.
    /// Return a stable, non-secret identity and safe default display name, or null if verification failed.
    /// </summary>
    Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct);
}
