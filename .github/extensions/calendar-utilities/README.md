# Utilities canvas

Open **Utilities** in Copilot. The top-level tabs group utilities by area, so new areas can be added as more tabs:

- **Calendar**
  - **Import events** copies events from a source calendar into a destination calendar.
  - **Clear calendar** deletes events from one calendar between two dates.
- **Accounts** connects and removes the Microsoft accounts every utility uses.

Calendar utilities use a UTC date range. Until is optional; leave it blank to cover one year from From. Every change is previewed first and runs only after you confirm.

## Accounts and storage

On **Accounts**, save the client ID of a Microsoft Entra public-client app with device-code sign-in enabled and delegated `offline_access`, `User.Read`, and `Calendars.ReadWrite` permissions. If no ID is saved, the form suggests one from `GRAPH_CLIENT_ID` or the personal-mail configuration when available. The ID is saved in SQLite separately from account connections. The field stays hidden once saved unless you choose **Change client ID**. A change applies to future sign-ins; existing accounts keep using the app they were connected with.

The app registration must support the account types you connect. Sign-in starts on the `/common` endpoint and retries on `/consumers` when the app accepts only personal Microsoft accounts. Accounts aren't assigned import roles when you connect them; choose which accounts to copy from and to in **Import events** on the **Calendar** tab.

Utilities use the shared TaylorOS SQLite database at `%LOCALAPPDATA%\TaylorOS\tayos.db` (Node's built-in `node:sqlite`). On first use, existing settings and account records are copied from the old `calendar-utilities\utilities.db` if present; the old file is left intact and no longer used.

Each account's refresh token is encrypted with AES-256-GCM; the key is stored in the same database, protected with Windows DPAPI for the current user. Access tokens stay in memory and are refreshed when they expire. **Remove** deletes the account and its token from the current database. If Microsoft rejects a saved token, connect the account again to replace the token.

Schema changes are numbered migrations in `store.mjs` and are applied in order using SQLite's `user_version`. Add new tables by appending a migration rather than editing existing ones.
## Import events

**Preview copy** reads the source and the destination; **Apply changes** writes to the selected destination only. Each import reads up to 500 source event occurrences and copies them as standalone appointments. It preserves titles, times, all-day dates, location names, visibility, and availability, but does not copy descriptions, invite attendees, or recreate attachments or reminders.

Imports are safe to repeat, for example while you move to a new calendar. Each copy carries a hidden extended property naming its source account, calendar, and event. On each run the preview lists:

- **Add**: source events with no copy in the destination.
- **Update**: copies whose source event changed since the last run. Updates overwrite edits made to the copy.
- **Remove** (only with **Remove copies whose source event was deleted**): copies in the date range whose source event no longer exists or was cancelled. Only events this canvas created from the same source calendar are removed.

Copies that are already up to date are skipped. Destination events without the tag are never changed; if one has the same title, start, and end as a source event, that event is treated as already present and is not copied. If an import stops partway through, preview it again: completed changes are not repeated.

## Clear calendar

**Preview clear** lists up to 500 events in the chosen writable calendar that start in the date range, and **Delete events** removes them after you confirm. Recurring series lose only the occurrences in the range. Meetings with attendees are kept, because deleting a meeting you organize sends cancellations. Deleted events go to Deleted Items. Clearing removes every non-meeting event in the range, including ones you added yourself; to remove only copies whose source is gone, use the Remove option in **Import events** instead.
