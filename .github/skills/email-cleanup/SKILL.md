---
name: email-cleanup
description: Organize Outlook email into existing folders and identify safe deletion candidates, processing the oldest Inbox messages first in resumable 500-message batches.
---

# Email cleanup

Use this skill when the user wants to triage, organize, archive, move, or delete
Outlook email. The workflow is designed for long-running automation that can
pause, survive stale IDs or throttling, and resume without repeating writes.

## Safety and scope

- Call `mailbox_current` before mailbox reads or writes. Never choose or change
  the mailbox on the user's behalf.
- Route by its exact `provider` value:
  - `workiq`: use the WorkIQ integration for all mailbox reads and writes.
  - `personal`: use the `personal_mail_*` extension tools for all mailbox reads
    and writes.
- If no mailbox is selected, ask the user to run `/mailbox use workiq` or
  `/mailbox use <personal-alias>`, then stop until they opt in.
- Work only in the Inbox unless the user names another source folder.
- Use existing mail folders by default. For company-specific engagement mail,
  recommend creating a subfolder under **Engagements** when no matching
  company folder exists. Never create, rename, or delete a folder without the
  user's explicit approval.
- Treat "delete" as a normal Outlook delete to Deleted Items. Never permanently
  delete unless the user explicitly requests permanent deletion and confirms it.
- Do not move or delete messages until the user approves the proposed batch.
- Preserve messages when their value or required action is uncertain.
- Do not expose message IDs or other opaque service identifiers in summaries.
- Never infer that a failed, interrupted, or response-less write succeeded.
- Never substitute a similar message when the exact approved target cannot be
  resolved.
- Treat messages that arrive late with timestamps inside an already reviewed
  window as out of scope until they are separately reviewed and approved.

## Workflow

1. List the existing mail-folder tree, including child folders. Before proposing
   a broad destination, inspect its child folders so a more specific existing
   destination is not missed. When engagement mail clearly belongs to a company
   without a matching subfolder, include creating `Engagements/<Company>` in
   the batch proposal.
2. Fetch the oldest 500 messages from the source folder, ordered by
   `receivedDateTime asc`. For WorkIQ, if collections are limited to 20 results,
   fetch twenty-five consecutive 20-message pages. For a personal mailbox, call
   `personal_mail_list` with `order: "asc"` and `top: 50`, then follow its opaque
   cursor for at most ten pages. Combine pages in order. Never use `$skip`.
   Include only the fields needed for triage and stable matching: ID,
   conversation ID, subject, sender, received date, body preview, read state,
   and attachment state.
3. Handle timestamp collisions explicitly. When multiple messages share the
   page-boundary timestamp, include all of them, de-duplicate by exact message
   ID, and continue until 500 unique messages are collected. If fewer remain,
   use the exact available count. Record the exact first and last timestamps and
   all exact IDs as the immutable review set.
4. Group related messages into threads using conversation ID first, then a
   normalized subject that removes reply/forward prefixes without discarding
   meaningful text.
5. Classify each exact message as:
   - **Move**: a clear match for an existing folder.
   - **Delete**: obsolete notifications, expired promotions or events, redundant
     automated notices, and resolved low-value threads.
   - **Keep**: still useful in the Inbox or too ambiguous to act on safely.
6. Give a concise batch summary with date range, message count, major themes,
   proposed destination folders, deletion candidates, and uncertain items.
   Verify that Move + Delete + Keep equals the exact review-set size.
7. Ask for confirmation before writes. Make the choices easy to approve or
   adjust, and call out any classification question that affects multiple
   messages.
8. Before the first write, persist the approved item-level manifest and folder
   map described below. Do not rely on aggregate counts or conversational
   memory for execution.
9. Execute only manifest rows approved for Move or Delete. For WorkIQ, perform
   one mailbox mutation at a time. For a personal mailbox, prepare groups of at
   most 100 exact IDs with the matching `personal_mail_*_batch_prepare` tool;
   the user must execute each returned `/mail confirm <operation-id>` command.
   Update each row's status only from a confirmed per-item result.
10. Verify the completed manifest, report counts moved, deleted, kept, failed,
    and unresolved, then advance the oldest-first cursor and repeat.

## Persistent automation state

For every reviewed batch, persist an item-level manifest in session SQL or
equivalent durable session storage before any writes. Use a batch-specific table
name or batch ID so a later batch cannot overwrite an unfinished one.

Store at least:

- Batch ID, source folder, first timestamp, last timestamp, and expected count.
- Exact message ID, conversation ID, subject, sender address, received timestamp,
  attachment state, and a short preview fingerprint.
- Approved action: `Move`, `Delete`, or `Keep`.
- Exact destination path for Move or deletion bucket for Delete.
- Classification rationale and approval revision.
- Execution status: `pending`, `in_progress`, `success`, `failed`, or
  `already_resolved`.
- Attempt count, last error, completion time, and current resolved message ID.

Also persist a folder map from full display path to folder ID. Folder display
names are not globally unique, so never key destinations by leaf name alone.

Required invariants:

- Every reviewed message has exactly one manifest row.
- Exact message IDs are unique within the batch.
- Move rows have one exact destination path.
- Delete rows have one deletion bucket.
- Keep rows are never passed to a write tool.
- Approved action counts equal the immutable review-set count.
- Resume operations select only `pending` or explicitly retryable `failed` rows.

If a user revises a Keep classification after the main proposal, update the
existing manifest or persist a linked revision. Do not create a second
unreconciled plan for the same messages.

## Classification guidance

- Prefer a specific matching nested folder over its broader parent folder.
- For company-specific engagement mail, use the matching
  `Engagements/<Company>` folder. If it does not exist, recommend creating it
  and moving the matching messages there as part of the same approval.
- Use **HR** for benefits, payroll, required learning, onboarding, and similar
  employee-program messages.
- Use **Conferences** for conference and event material that remains useful.
- Use **Newsletters** for recurring informational publications.
- Use **Notifications** for automated service notices without a more specific
  destination.
- Use **OSS** for open-source project and community work.
- Use **Engagements** for active external or cross-team engagements.
- Use **Networking** for relationship-building and professional-network messages.
- Use **Distribution Lists** for mailing-list traffic when no topic-specific
  folder is better.
- Use **Archive** only when a message is worth retaining but no existing specific
  folder fits.
- Recommend deletion for expired event invitations, outdated reminders,
  superseded automated messages, and closed threads with no durable reference
  value.
- If a thread mixes valuable conclusions with redundant intermediate replies,
  preserve the final useful message and propose deleting redundant copies only
  when the preview provides enough evidence.
- Within repeated threads, prefer attachment-bearing messages, substantive
  conclusions or action items, and the latest final response. Delete
  acknowledgements, repeated invitations, intermediate copies, and superseded
  reminders only when the evidence is clear.
- Treat distinct security events as distinct even when their subjects match.
  Paired elevation/revocation or warning/expiration chains can be deleted when
  the complete cycle is present and obsolete.
- Preserve unresolved financial, access, credential, physical-security,
  medical, personal, or legally sensitive messages.
- Protected or encrypted messages whose contents cannot be inspected stay Keep
  unless their subject and date independently prove that the event or action is
  obsolete.
- Use the current date when judging expirations. Record why a formerly
  actionable message is now obsolete.

## Provider operations

### WorkIQ

- List folders with `/me/mailFolders` and expand `childFolders`.
- Fetch a batch with twenty-five consecutive pages based on
  `/me/mailFolders/inbox/messages?$select=id,conversationId,subject,from,receivedDateTime,bodyPreview,hasAttachments,isRead&$orderby=receivedDateTime%20asc&$top=20`.
- Move an approved message with the `/me/messages/{id}/move` action and the
  approved destination folder ID.
- Create an approved company folder with a POST to
  `/me/mailFolders/{engagements-folder-id}/childFolders` and
  `{"displayName":"<Company>"}` before moving its messages.
- Delete an approved message with a normal delete on `/me/messages/{id}`.
- WorkIQ does not expose generic Microsoft Graph `/$batch`; use sequential
  entity writes.
- Immediately before execution, refresh destination folders and resolve each
  pending target. Prefer its stored exact ID; when stale, require an exact match
  on subject, sender address, and received timestamp. Use conversation ID,
  attachment state, and preview fingerprint to disambiguate duplicates.
- Execute one mailbox mutation at a time. Do not issue concurrent writes against
  one mailbox because a mutation can invalidate previously fetched IDs.
- After a stale-ID `404`, exact-refetch that target and retry once. If exact
  matching returns zero or multiple candidates, mark the row unresolved rather
  than guessing.
- On a confirmed `2xx`, immediately persist `success`. A move normally returns
  `201`; a normal delete normally returns `204`.
- On `429`, honor `Retry-After` when available, persist the ledger, stop the
  current pass, and resume after cooldown. Do not immediately retry or fan out.
- On `500` or a tool interruption, persist the current state and stop the pass.
  On resume, reconcile the affected exact row before retrying because the write
  may have succeeded despite the missing response.
- If a target is already absent from Inbox:
  - For Move, verify it exists in the exact approved destination before marking
    `already_resolved`.
  - For Delete, bounded exact lookup may mark the desired Inbox state resolved,
    but report that the final disposition could not be proven unless Deleted
    Items confirms it.
- Refresh only a failed destination folder path when possible. Avoid repeatedly
  enumerating the entire hierarchy during throttling.
- Follow WorkIQ's confirmation requirements immediately before write operations.

### Personal mail extension

- Read the active provider with `mailbox_current`; do not call a personal-mail
  tool when it reports `workiq`.
- List folders with `personal_mail_list_folders`. Follow `nextCursor` and inspect
  child folders before proposing a broad destination.
- Fetch oldest messages with `personal_mail_list` using `order: "asc"` and
  `top: 50`, then follow `nextCursor`.
- Read one exact message with `personal_mail_get` only when its bounded listing
  metadata is insufficient for safe classification.
- Prepare moves with `personal_mail_move_batch_prepare`, normal deletes with
  `personal_mail_delete_batch_prepare`, and only explicitly approved permanent
  deletes with `personal_mail_permanent_delete_batch_prepare`.
- A prepare call does not mutate the mailbox. Record its operation ID in the
  manifest and instruct the user to run the returned `/mail confirm` command.
- Treat missing, expired, failed, or response-less confirmations as unresolved;
  never infer that the prepared operation ran.
- Create or rename folders only after explicit approval with
  `personal_mail_create_folder` or `personal_mail_rename_folder`.

## Resume and reconciliation

At the start of every resumed pass:

1. Query the persisted manifest and summarize statuses.
2. Never repeat `success` or `Keep` rows.
3. Reconcile `in_progress` and response-less rows by exact Inbox and destination
   lookups before deciding whether to retry.
4. Detect late-arriving or user-moved messages by comparing the live Inbox with
   the immutable review set. Exclude unmanifested messages from writes.
5. If aggregate counts differ, identify the exact missing or extra item. Do not
   reduce a destination quota arbitrarily.
6. Continue in deterministic order and checkpoint after every confirmed write.

Do not reconstruct an interrupted run from folder totals alone because
destination folders may contain unrelated messages. If the item-level manifest
is missing, rebuild and validate it before further writes.

## Final verification

After execution:

- Verify every Move row is absent from Inbox and present in its exact destination.
- Verify every Delete row is absent from Inbox.
- Verify every Keep row remains in Inbox.
- Verify created folders exist under the approved parent.
- Report `success`, `already_resolved`, `failed`, and `unresolved` separately.
- Report partial results honestly. The task is not complete while approved
  manifest rows remain pending or unresolved.
- Advance the next-batch cursor from the immutable review boundary, not from the
  oldest message still in Inbox, so retained messages are not reviewed again.

If paging, throttling, policy, or API limitations make a review or execution
partial, state that clearly instead of presenting it as complete.
