# Taylor OS extension

Open **Taylor OS** in Copilot to connect Microsoft accounts and use them for Calendar and Email. This extension also provides the `/mailbox` and `/mail` commands, mailbox tools, and email workflows without needing to open the canvas first.

- Chat can call `taylor_os_open_canvas` to open or focus the canvas at **Dashboard**, **Accounts**, **Import events**, **Clear calendar**, **Clean & organize**, **Email activity**, or **Learned**. `taylor_os_start_inbox_classification` starts Inbox classification in a background agent and opens the dashboard without occupying the foreground chat. The session-scoped dashboard tracks calendar writes, Inbox sync/apply, and background Inbox classification, and offers cancellation for active operations when safe. Opening or switching views never applies or approves changes.
- [Canvas and Microsoft account setup](calendar-utilities/README.md)
- [Mail tools and workflows](personal-mail/README.md)

The extension keeps using the existing Taylor OS database and mail workflow storage. If you have an older Calendar-only connection, reconnect it in **Accounts** to grant Email access.
