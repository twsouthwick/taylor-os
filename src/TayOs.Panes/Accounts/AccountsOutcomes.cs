namespace TayOs.Components.Panes.Accounts;

/// <summary>Messages for the outcome of an account connection flow, which returns to Accounts with an outcome code.</summary>
public static class AccountsOutcomes
{
    public static string? Message(string? outcome) => outcome switch
    {
        "connected" => "Account connected. Taylor OS starts syncing it in the background.",
        "reconnected" => "Account reconnected. Prepare a new preview before confirming any changes.",
        "cleanup-enabled" => "Cleanup enabled. Taylor OS moves only the messages you confirm in Mail, and never sends or permanently deletes mail.",
        "already-connected" => "This account is already connected. Use Reconnect to renew its access.",
        "account-mismatch" => "Reconnect was canceled. Choose the original Outlook or Gmail account.",
        "connection-changed" => "The saved connection changed. Start again from Accounts.",
        "removed-graph" or "removed-google" => "Account removed from Taylor OS. No provider data was changed.",
        "failed" => "Taylor OS could not complete the connection. Try again and grant all requested permissions, or choose the mail-only option if you can't grant calendar access.",
        _ => null
    };
}