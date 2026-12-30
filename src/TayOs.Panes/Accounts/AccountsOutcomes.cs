namespace TayOs.Components.Panes.Accounts;

/// <summary>Messages for the outcome of an account connection flow, which returns to Accounts with an outcome code.</summary>
public static class AccountsOutcomes
{
    private const string SyncPending = "Data appears after the first sync.";

    internal static bool Succeeded(string? outcome) =>
        outcome is "connected" or "reconnected" or "credential-connected" or "credential-updated"
            or "connected-partial" or "reconnected-partial";

    public static string? Message(string? outcome) => outcome switch
    {
        "connected" => $"Account connected. {SyncPending}",
        "reconnected" => "Account access updated. New data may take until the next sync. Prepare a new preview before confirming any changes.",
        "connected-partial" => $"Account connected with partial access. {SyncPending}",
        "reconnected-partial" => "Account access updated. The provider granted only part of your selection. Prepare a new preview before confirming any changes.",
        "cleanup-enabled" => "Account access updated.",
        "provider-disabled" => "This provider isn't available. Check its setup in Connections before connecting an account.",
        "select-access" => "Select at least one kind of access before continuing.",
        "no-access" => "None of the selected access was granted. No connection was saved.",
        "already-connected" => "This account is already connected. Use Change access to renew its access.",
        "account-mismatch" => "Access was not changed. Sign in with the account you originally connected.",
        "connection-changed" => "The saved connection changed. Start again from Accounts.",
        "credential-invalid" => "Check the connection details. Use public HTTPS or a private address allowed by the operator.",
        "credential-confirmation-expired" => "The confirmation expired or was already used. Start again from Accounts.",
        "credential-unavailable" => "The server is temporarily unavailable. Try again when it is reachable.",
        "credential-verification-failed" => "Taylor OS couldn't verify the connection. Check the server address and credentials, then try again. No changes were saved.",
        "credential-refused" => "The provider refused this key. No changes were saved.",
        "credential-confirmation-cancelled" => "The key wasn't saved.",
        "credential-already-connected" => "This account is already connected. Use Update credentials to renew it.",
        "credential-account-mismatch" => "The credentials were not changed. Enter details for the account you originally connected.",
        "credential-connected" => "Account verified and connected.",
        "credential-updated" => "Account credentials updated.",
        "credential-check-ok" => "Connection verified.",
        "credential-check-rejected" => "The saved credential was rejected. Update your credentials.",
        "credential-check-failed" => "Taylor OS couldn't verify the saved connection. No changes were made.",
        "removed-credential" => "Account removed from Taylor OS. No provider data was changed.",
        "removed-graph" or "removed-google" => "Account removed from Taylor OS. No provider data was changed.",
        "denied" => "You cancelled sign-in or didn't grant access. No account access was changed. You can try again.",
        "failed" => "Taylor OS couldn't complete the connection. Check your accounts or try again with the access you want to grant.",
        _ => null
    };
}