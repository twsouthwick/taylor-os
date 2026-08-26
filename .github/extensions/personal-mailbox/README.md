# Personal mailbox Copilot CLI extension

This project-scoped Copilot CLI extension adds Microsoft Graph tools for Outlook.com and other personal Microsoft mailboxes that are not available through WorkIQ.

## Setup

1. Enable Copilot CLI experimental extensions and start Copilot from this repository.
2. Set `MAILBOX_GRAPH_CLIENT_ID` to the client ID for a public Microsoft identity platform application that allows personal Microsoft accounts and device-code flow.
3. Run `/mailbox add <alias>` and complete the displayed device-code sign-in.
4. Run `/mailbox select <account-id-or-alias>` before asking Copilot to use mailbox tools.

Tokens are stored outside the repository under the current user's local application data directory and encrypted with Windows DPAPI. Stored tokens are bound to the immutable Microsoft Graph account ID, and legacy alias-keyed credentials are not trusted or migrated.

## Safety model

Every mailbox tool takes an `accountId` argument and validates it against the mailbox selected in the current Copilot session. Folder creation is available for user-requested destinations. Destructive move/delete batch operations are prepared first and are not executed until you run `/mail confirm <confirmation-id>` in the same session. Batch execution records each item as `success`, `failed`, or `unknown` so interrupted or ambiguous writes are never reported as successful.
