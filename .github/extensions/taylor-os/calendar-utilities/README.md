# Taylor OS canvas

Open **Taylor OS** in Copilot. The top-level tabs group utilities by area:

- **Today** opens first. It shows the rest of today's calendar (and a glance at tomorrow), mail that needs you across every connected mailbox, and any background work in progress. **Refresh mail and calendar** syncs Outlook and Gmail Inboxes and the Outlook agenda. **Mark handled** only updates Taylor OS.
- **Jobs** shows active and recent jobs from local sessions using the same database. Cancel requests stop work after the current request where possible. Session and workflow run IDs are under **Technical details**.
- **Calendar**
  - **Agenda** (the default) shows today and the next six days across connected Outlook calendars.
  - **Import events** copies events from a source calendar into a destination calendar.
  - **Clear calendar** deletes events from one calendar between two dates.
  - **Settings** controls which calendars are included in the agenda.
- **Email**
  - **Clean & organize** starts with **Suggested next steps**: what to reply to, act on, verify, or read, and which cleanup groups to delete or move, each with a one-click Show, Select, or Classify action. **Needs you** is grouped by type with bulk Mark handled, followed by groups of similar Inbox mail from a local copy; only the changes you confirm are applied.
  - **Activity** and **Learned** show what was applied and what Taylor OS learned to leave alone.
- **Accounts** connects and removes Microsoft accounts for Calendar and Email and Google Workspace accounts for Gmail.

Chat can open the canvas directly to a supported view. Inbox classification runs in a background workflow so the foreground chat stays available; suggestions still require review before mail changes. Calendar utilities use a UTC date range. Until is optional; leave it blank to cover one year from From. Every change is previewed first and runs only after you confirm.

Calendar previews show an indeterminate progress bar while querying Outlook. Confirming a write queues a job; its progress appears at the top of **Calendar** (and on **Today** and **Jobs**), along with any partial result if it stops or fails. Email jobs show their progress at the top of **Email** in the same way.

## Accounts and storage

On **Accounts**, use the client ID of a Microsoft Entra public-client app with device-code sign-in enabled and delegated `offline_access`, `User.Read`, `Calendars.ReadWrite`, and `Mail.ReadWrite` permissions. If no ID is saved, Utilities automatically saves the first valid ID from `GRAPH_CLIENT_ID`, the shared database (for an isolated development database), or the legacy personal-mail configuration, in that order. If none is available, enter it once on the Accounts tab. Choose **Change client ID** to override it for this database. A change applies to future sign-ins, including when you reconnect an account.

The app registration must support the account types you connect. Sign-in starts on the `/common` endpoint and retries on `/consumers` when the app accepts only personal Microsoft accounts. Accounts aren't assigned import roles when you connect them; choose which accounts to copy from and to in **Import events** on the **Calendar** tab.

### Connect Google Workspace Gmail

1. In a Google Cloud project, enable the **Gmail API** and configure the Google OAuth consent screen. Use an **Internal** audience if your Workspace organization owns the project and only its users need access. For an external app in testing, add the account as a test user; Google typically expires those refresh tokens after seven days.
2. Create an OAuth client of type **Desktop app**. In **Taylor OS > Accounts > Configure Google OAuth client**, enter its client ID. Like the Microsoft app, it is a public client, so sign-in doesn't need the client secret: Microsoft uses device-code sign-in, and Google uses a browser redirect protected by PKCE. Enter the secret only if Google sign-in reports that it is missing; Taylor OS encrypts it with the account credentials. Do not paste credentials into chat.
3. Choose **Connect Google account** and follow **Google sign-in** in your browser. Select the Workspace account and grant Gmail access. The browser returns to a temporary loopback listener on your computer. If sign-in is blocked, ask your Workspace administrator to allow the OAuth client and its requested Gmail access.
4. Open **Email > Clean & organize**, choose the mailbox, and select **Sync now**.

Taylor OS requests `gmail.modify` to sync mail and apply confirmed moves or Trash operations. It does not send mail, permanently delete messages, connect Google Calendar, or expose Gmail through `/mailbox` or the direct personal-mail tools. Using Copilot classification or asking about cached mail in chat makes the relevant message text available to Copilot; sync itself stores mail locally.

**Reconnect** requires the original Google account. **Remove** clears that connection's credentials and local Inbox, cleanup history, and learned preferences without touching Gmail. To revoke consent at Google, remove the OAuth app from your Google Account's third-party connections.

### Local storage

Regular checkouts use the shared TaylorOS SQLite database at `%LOCALAPPDATA%\TaylorOS\tayos.db` (Node's built-in `node:sqlite`). When the shared database is first created, existing settings and account records are copied from the old `calendar-utilities\utilities.db` if present; the old file is left intact and no longer used. The migration discards default connections and the saved client ID from the retired calendar prototype. Reconnect those accounts with your own app registration.

Each account's refresh token is encrypted with AES-256-GCM; the key is stored in the same database, protected with Windows DPAPI for the current user. Access tokens stay in memory and are refreshed when they expire. **Remove** deletes the account and its token from the current database. Removing or reconnecting an account invalidates its outstanding Calendar previews, including in other open panels. If Microsoft rejects a saved token, connect the account again to replace the token.

Schema changes are numbered migrations in `store.mjs` and are applied in order using SQLite's `user_version`. Add new tables by appending a migration rather than editing existing ones.

## Calendar agenda

Use **Calendar > Settings** to save which calendars to include for each account. All calendars are included by default. Turn off **Include all calendars, including new ones** to pick individual calendars, or uncheck every calendar to omit that account from the agenda. The selection applies to **Today**, **Agenda**, and chat agenda and free-time results. It does not affect Import events or Clear calendar.

The agenda displays the encrypted local cache. **Refresh** queues an Outlook refresh on **Jobs** and loads events from the selected calendars. Excluded events are hidden immediately; refresh after adding a calendar that isn't cached. On the first refresh after upgrading, a custom selection also needs a fresh snapshot because older snapshots don't identify calendars by ID. A successful refresh replaces the saved snapshot for that account; a failed refresh keeps the last saved events and shows the sync time and error. Reconnecting clears the snapshot but keeps the selection; removing the account clears both. The agenda never writes to Outlook.

Chat can read the same cache with `taylor_os_agenda` (events for up to seven days, plus overlapping events listed as conflicts) and `taylor_os_find_free_time` (open slots of a given length within working hours in the local time zone; all-day events don't block time). Both are read-only, report each account's last sync time so the agent can call `taylor_os_update` first when the cache is stale, and never create or change events.

If an older database reports `no such table: calendar_agenda`, opening it with the updated extension restores the missing schema without resetting saved accounts or Inbox data.

### Isolated development databases

All checkouts and linked worktrees use the shared database by default, including the Jobs queue. Old databases under `%LOCALAPPDATA%\TaylorOS\worktrees\` are left untouched; their local changes and history are not merged into the shared database.

Before changing the schema, create an empty `.tayos-test-db` file in the checkout root (it is Git-ignored), then reload the Taylor OS extension in each affected session before running its canvas or tools. The marker takes precedence over `TAYOS_DB_PATH` and selects a database under `%LOCALAPPDATA%\TaylorOS\schema-tests\`, keyed by checkout path. It starts without copied accounts, credentials, or data. Keep the marker while running unmerged schema changes. Once back on a compatible branch, remove the marker and reload to return to the shared database.

Without the marker, you can still set `TAYOS_DB_PATH` to an absolute SQLite path in the Copilot app or CLI launch environment. A new database at a custom path can read the shared client ID, but only copies accounts if `TAYOS_SEED_ACCOUNTS=1`. Copied accounts still access real mailboxes and calendars. Use a fresh database for older schemas and keep development databases outside the repository.


## Email

Microsoft accounts can be used in both Email and Calendar; Google accounts are Email-only. If an older Microsoft connection lacks `Mail.ReadWrite`, add that delegated permission to the Microsoft Entra app, then choose **Reconnect** next to the account in **Accounts** and approve both permissions. After sign-in, return to **Email** and use **Sync now** if there was a previous sync error. If a mailbox was only set up through the old chat registration, connect it in **Accounts**; the old credential files are not changed.

Taylor OS copies the **Inbox** into `tayos.db` using Microsoft Graph delta sync or Gmail history sync. In each Copilot session, opening the canvas or using an Inbox suggestion tool starts the 10-minute background timer for previously synced mailboxes. Choose **Sync now** to refresh on demand. Only messages currently in the Inbox are stored; items moved or deleted are removed on sync. Message headers, previews, and text bodies are encrypted with the same DPAPI-protected key as account credentials.

### Clean & organize

Chat and the cleanup canvas can add, list, and remove mailbox-specific rules with `taylor_os_mail_rules` or the **Customize cleanup rules** form. Rules match one exact sender and subject and can suggest Keep, Delete, or Move, optionally after a wait in days. Existing matching Inbox messages are reevaluated when a rule is added or removed. Rules only create local suggestions; review and Apply are still required to change Outlook.

When you ask Copilot to classify pending mail, Taylor OS retrieves up to three lexically similar examples from that mailbox's synced Inbox, including short cached body snippets, and gives those as untrusted context to the classifier. The classifier assigns concise topic labels so suggestions can group across different senders and subjects. Retrieval is local to the synced Inbox; no vector service or other folder is queried, and retrieved text can only inform suggestions.

Suggestions come from two sources:

- **Cleanup rules** from the mail extension (for example, expired delivery notices and verification codes) apply instantly during sync.
- **Ask Copilot to classify** queues one analysis job per email pending when classification starts, with no total message cap. **Jobs** shows mailbox-wide progress and individual active and recent analysis jobs. Each suggestion is saved locally as soon as its email finishes. If the worker disappears, reopening Taylor OS resumes unfinished analysis after the worker's lease expires, without analyzing completed emails again. An explicit stop stays stopped; start classification again to process mail that still needs a suggestion. New arrivals can be picked up by a later run. Classification never moves or deletes mail; those changes still require review and confirmation. The `taylor_os_mail_pending` and `taylor_os_mail_suggest` tools also let chat read pending items and save suggestions directly.

### Scheduled sync and classification

The 10-minute Inbox timer only runs while a Copilot session has Taylor OS loaded. To update on a schedule, create or edit a local app automation (for example every two hours) whose prompt calls `taylor_os_update` with no arguments. It syncs all connected Inboxes and refreshes the agenda, then reports per-account sync status and pending Inbox suggestion counts. The automation can then classify pending mail; classification only saves suggestions. Neither sync changes Outlook data.

Similar messages (same sender, subject with numbers treated as `#`) are grouped. Moves to different folders and deletions stay separate.

**Needs you** lists mail Copilot classified as needing a reply, an action, a verification, or a read, plus high-priority, flagged, and high-importance mail, ordered by priority and then newest first. It is never selectable for cleanup: suggestions that need attention are always saved as Keep. **Mark handled** removes a message from Needs you in Taylor OS only (Outlook and its flag are unchanged); **Undo handled** under **Left alone** brings it back. Chat can read the same list with `taylor_os_mail_attention`.

Protected, kept, handled, and learned mail, along with mail suggested to keep, appears under **Left alone** and is never selectable.

Select whole groups or single messages, then choose **Review changes** to see exact counts per destination and deletions. Nothing changes until you choose **Apply**. A confirmation expires after 15 minutes; if a selected message or destination changed, review it again before applying. Outlook moves go to folders and deletions go to Deleted Items. Gmail moves apply a user-created label and remove the message from Inbox; deletions go to Trash. **Keep selected** leaves messages in the Inbox and out of future suggestions (**Undo keep** reverses it). **Activity** lists each applied change set with failures.

### Learning

Suggested messages you saw but didn't select when applying changes count as skips, as do messages you keep. When similar mail is skipped in two separate reviews, Taylor OS learns to leave it alone. **Learned** lists patterns that are active or still learning, and lets you forget one without touching your mail. Learning is per mailbox and stores pattern hashes, message hashes, and an encrypted sender/subject-pattern label.
## Import events

**Preview copy** reads the source and the destination; **Apply changes** writes to the selected destination only. Each import considers up to 500 source events and occurrences. Standalone events become appointments. A recurring series with an occurrence in the date window is copied as **one recurring appointment**, with its original dates, recurrence time zone, and any edited, moved, or cancelled occurrences. The date window selects the series; it does not shorten it. Review the series dates before applying: a change can affect occurrences outside the window, including past dates and series with no end date. If Microsoft does not provide enough recurrence data to copy a series safely, the preview stops without writing.

The import preserves titles, times, all-day dates, location names, visibility, and availability, but does not copy descriptions, invite attendees, or recreate attachments or reminders.

Imports are safe to repeat, for example while you move to a new calendar. Each copy carries a hidden extended property naming its source account, calendar, and event. On each run the preview lists:

- **Add**: source events with no copy in the destination.
- **Update**: copies whose source event changed since the last run. Updates overwrite edits made to the copy.
- **Series changes**: the series and occurrence changes, including replacement when Outlook cannot restore an occurrence in place. The old series remains until the new one is ready. Earlier standalone copies that can be verified against this series in the preview are listed separately and removed only once the series is ready. Other standalone copies, including copies outside the date window, may remain.
- **Remove** (only with **Remove copies whose source event was deleted**): tagged standalone copies missing from the source window and tagged series verified as deleted or cancelled in the source. A series is not removed just because it has no occurrences in the window. Only events this canvas created from the same source calendar are removed.

Destination events without the tag are never changed. An untagged event with the same title, start, and end as a standalone source event counts as already present. For a recurring series, the preview warns about possible overlaps instead of treating a single match as proof that the series already exists.

While an import runs, **Cancel operation** stops it after the current Microsoft Graph request. Confirmed changes stay in place and are reported. Preview again to finish a partial import without repeating changes that already landed.

## Clear calendar

**Preview clear** lists up to 500 events in the chosen writable calendar that start in the date range, and **Delete events** removes them after you confirm. Recurring series lose only the occurrences in the range. Meetings with attendees are kept, because deleting a meeting you organize sends cancellations. Deleted events go to Deleted Items. Clearing removes every non-meeting event in the range, including ones you added yourself; to remove only copies whose source is gone, use the Remove option in **Import events** instead. **Cancel operation** stops after the current request and reports completed deletions. Preview again to see which events remain.
