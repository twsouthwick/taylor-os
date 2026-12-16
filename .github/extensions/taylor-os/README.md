# Taylor OS extension

Open **Taylor OS** in Copilot to connect Microsoft accounts and use them for Calendar and Email. This extension also provides the `/mailbox` and `/mail` commands, mailbox tools, and email workflows without needing to open the canvas first.

- Chat can call `taylor_os_open_canvas` to open or focus the canvas at **Dashboard**, **Accounts**, **Agenda**, **Import events**, **Clear calendar**, **Clean & organize**, **Email activity**, or **Learned**. `taylor_os_update` refreshes the local Inbox and agenda caches without changing Outlook. `taylor_os_start_inbox_classification` starts Inbox classification in a background agent and opens the dashboard without occupying the foreground chat. The session-scoped dashboard tracks calendar writes, Inbox sync/apply, and background Inbox classification, and offers cancellation for active operations when safe. Opening or switching views never applies or approves changes.
- [Canvas and Microsoft account setup](calendar-utilities/README.md)
- [Mail tools and workflows](personal-mail/README.md)

The extension keeps using the existing Taylor OS database from regular checkouts and [automatically isolates the database in linked Git worktrees](calendar-utilities/README.md#isolated-development-databases). Mail workflow storage is unchanged. If you have an older Calendar-only connection, reconnect it in **Accounts** to grant Email access.

## Extension layout

`extension.mjs` registers the canvas, chat tools, commands, and workflows with Copilot. The canvas owns its loopback server and preview state per panel. Calendar panels share an account service backed by `tayos.db`, and all panels share the session's activity queue and Inbox mirror. `personal-mail/` owns the direct mailbox commands and approval-based bulk workflows; those workflows keep their checkpoints in a separate encrypted manifest store.

See the [development commands](personal-mail/README.md#development) for testing and type checking.
