using TayOs.Accounts;

namespace TayOs.Components.Panes.Accounts;

/// <summary>Messages for the outcome of an account connection flow, which returns to Accounts with an outcome code.</summary>
public static class AccountsOutcomes
{
    public static string? Message(string? outcome) => outcome switch
    {
        "connected" => "Account connected. Taylor OS starts syncing it in the background.",
        "reconnected" => "Account access updated. Prepare a new preview before confirming any changes.",
        "cleanup-enabled" => "Account access updated.",
        "option-moved" => "This option moved. Use Change access.",
        "select-access" => "Select at least one kind of access before continuing.",
        "no-access" => "No selected mail or calendar access was granted. No connection was saved.",
        "already-connected" => "This account is already connected. Use Change access to renew its access.",
        "account-mismatch" => "Access was not changed. Choose the original Outlook or Gmail account.",
        "connection-changed" => "The saved connection changed. Start again from Accounts.",
        "removed-graph" or "removed-google" => "Account removed from Taylor OS. No provider data was changed.",
        "failed" => "Taylor OS could not complete the connection. Try again from Accounts and confirm the access you want to grant.",
        _ => PartialMessage(outcome)
    };

    private static string? PartialMessage(string? outcome)
    {
        const string connected = "connected-partial-";
        const string reconnected = "reconnected-partial-";
        var prefix = outcome?.StartsWith(connected, StringComparison.Ordinal) == true ? connected
            : outcome?.StartsWith(reconnected, StringComparison.Ordinal) == true ? reconnected : null;
        if (prefix is null || !int.TryParse(outcome!.AsSpan(prefix.Length), out var bits)
            || bits < 1)
        {
            return null;
        }
        var access = (ConnectedAccountAccess)bits;
        if ((access & ~ConnectedAccountAccess.All) != 0)
        {
            return prefix == connected ? "Account connected with partial access."
                : "Account access updated. The provider granted only part of your selection. Prepare a new preview before confirming any changes.";
        }
        return prefix == connected ? $"Account connected with partial access. {AccountAccessText.Summary(access)}."
            : $"Account access updated. The provider granted only part of your selection. {AccountAccessText.Summary(access)}. Prepare a new preview before confirming any changes.";
    }
}