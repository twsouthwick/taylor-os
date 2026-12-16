# Utilities canvas

Open **Utilities** in Copilot. The top-level tabs group utilities by area, so new areas can be added as more tabs:

- **Calendar**
  - **Import events** copies events from a source calendar into a destination calendar.
  - **Clear calendar** deletes events from one calendar between two dates.
- **Accounts** connects and removes the Microsoft accounts every utility uses.

Calendar utilities use a UTC date range. Until is optional; leave it blank to cover one year from From. Every change is previewed first and runs only after you confirm.

## Accounts and storage

On **Accounts**, use the client ID of a Microsoft Entra public-client app with device-code sign-in enabled and delegated `offline_access`, `User.Read`, and `Calendars.ReadWrite` permissions. If no ID is saved, Utilities automatically saves the first valid ID from `GRAPH_CLIENT_ID`, the shared database (for an isolated development database), or the personal-mail configuration, in that order. If none is available, enter it once on the Accounts tab. Choose **Change client ID** to override it for this database. A change applies to future sign-ins; existing accounts keep using the app they were connected with.

The app registration must support the account types you connect. Sign-in starts on the `/common` endpoint and retries on `/consumers` when the app accepts only personal Microsoft accounts. Accounts aren't assigned import roles when you connect them; choose which accounts to copy from and to in **Import events** on the **Calendar** tab.

Utilities use the shared TaylorOS SQLite database at `%LOCALAPPDATA%\TaylorOS\tayos.db` (Node's built-in `node:sqlite`). On first use, existing settings and account records are copied from the old `calendar-utilities\utilities.db` if present; the old file is left intact and no longer used.

Each account's refresh token is encrypted with AES-256-GCM; the key is stored in the same database, protected with Windows DPAPI for the current user. Access tokens stay in memory and are refreshed when they expire. **Remove** deletes the account and its token from the current database. If Microsoft rejects a saved token, connect the account again to replace the token.

Schema changes are numbered migrations in `store.mjs` and are applied in order using SQLite's `user_version`. Add new tables by appending a migration rather than editing existing ones.

### Isolated development databases

Set `TAYOS_DB_PATH` in the developer app or CLI launch environment to a different absolute SQLite path for each worktree. Without it, Utilities continues to use the normal TaylorOS database. An isolated database gets its schema from the current checkout and can read the shared client ID without upgrading or modifying the shared database.

For a **new** isolated database, also set `TAYOS_SEED_ACCOUNTS=1` to copy saved account records, encrypted refresh tokens, and their Windows-user-protected key from the shared database once. This is opt-in because the copied accounts can modify real calendars. Account changes in the two databases are not synchronized; the copied credentials are still tied to the same Windows user, and a revoked or expired token may require sign-in again. Keep development databases outside the repository.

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
