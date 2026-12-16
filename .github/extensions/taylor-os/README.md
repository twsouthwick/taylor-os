# Taylor OS extension

Open **Taylor OS** in Copilot to connect Microsoft accounts and use them for Calendar and Email. This extension also provides the `/mailbox` and `/mail` commands, mailbox tools, and email workflows without needing to open the canvas first.

- **Dashboard** is the default view. Agenda refresh, confirmed calendar and Inbox changes, Inbox sync, and background Inbox classification appear there as jobs. Other screens still show previews and require confirmation before queuing changes. Opening or switching views never applies or approves changes.
- Chat can open a specific view with `taylor_os_open_canvas`, read the shared queue with `taylor_os_work_queue`, or start background classification with `taylor_os_start_inbox_classification`. `taylor_os_update` refreshes the local Inbox and agenda caches without changing Outlook.
- [Canvas and Microsoft account setup](calendar-utilities/README.md)
- [Mail tools and workflows](personal-mail/README.md)

The extension keeps using the existing Taylor OS database from regular checkouts and [automatically isolates the database in linked Git worktrees](calendar-utilities/README.md#isolated-development-databases). Mail workflow storage is unchanged. If you have an older Calendar-only connection, reconnect it in **Accounts** to grant Email access.

## Extension layout

`extension.mjs` registers the canvas, chat tools, commands, and workflows with Copilot. The canvas owns its loopback server and preview state per panel. Jobs are recorded in `tayos.db` and visible to all local sessions using that database (`TAYOS_DB_PATH`, when set). The submitting extension runs the job even if its panel closes; another session can request cancellation from Dashboard when available. If the worker disappears, eligible Inbox classification jobs can resume when Taylor OS reopens. Other jobs are marked failed after the lease expires and are not replayed: approved Outlook writes may have partly completed. Each job shows the Copilot session that owns it; a resumed Inbox job moves to the session that resumed it. Agent-backed classification also shows its current workflow run ID; the SDK does not provide a navigable link to the workflow's subagents. Workflow runs are scoped to their session, so the owning extension copies each run's progress into `tayos.db` as a temporary log cache that any Dashboard can read while the job runs, including across chunked and resumed runs. When the job settles, the cache is replaced by a short summary (line count, time span, phases, last notes). Finished logs left behind by a stopped session are summarized after a short grace period. A settled job also records whether the SDK reports its last run as resumable. Only the owning session can resume a workflow run through the SDK, so Dashboard explains this rather than offering a Resume action, and it never replays Outlook writes. `personal-mail/` owns the direct mailbox commands and approval-based bulk workflows; those workflows keep their checkpoints in a separate encrypted manifest store.

See the [development commands](personal-mail/README.md#development) for testing and type checking.
