# Modules and jobs

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Adding a module

A provider binds capabilities to a connected account and handles its external API and authentication.
A module uses those typed features regardless of which provider binds them. It owns the workflow:
jobs, settings, saved data, retention, and notifications. Adding or omitting a module does not
require a provider change, and a module never assumes that a provider is configured.

1. Create a `TayOs.<Area>` module project that references only Core and `TayOs.Plugins` plus its own
   allowlisted packages, and add it to `TayOsModuleProjects` with its package allowlist in
   `Directory.Build.targets` (see [assembly layering](architecture.md#assembly-layering)). Expose a public `AddX()` extension on `ITayOsBuilder` and compose the module from
   internal registrations next to the classes they configure. The host calls `AddX()`; Core,
   Plugins, Data, Panes, providers and other modules must not reference the assembly. Do not
   grant friend access, including to tests. The standard dashboard composes every module;
   a dashboard host omitting one also excludes its dependent panes via `AddDashboard()`.
2. For persisted state, give the module its own schema, internal entities and
   [model plugin and migrations](data-and-persistence.md#database-model-plugins). Keep settings out of platform
   entities. `DatabaseMigrator` applies the platform first, then the module's migrations;
   include the module's migrations context in the pending-model check. Keep generated migration
   classes internal.
3. Define job kinds and change topics with the feature's contracts, not in the platform
   catalogs. Register the module's jobs, account sync, feature policies and retention with the
   primitives below. Publish the owner's change topic only after saving data.
4. Expose narrow, owner-scoped read APIs. Put contracts panes consume in Core so Panes can
   use them without referencing the module. Keep stores, job handlers, entities and payload
   implementation details internal. Review any new public module type (options or read APIs)
   explicitly in `ProviderBoundaryTests`. Test through `AddX()` in a host with fake provider
   features and verify it also starts without a provider.
5. To contribute a Today card, implement Core's scoped `ITodayCardContributor` and register it
   with `builder.TayOs.AddTodayCardContributor<T>()`. Give it a stable, app-unique ID, a
   `Title` for the page builder's block picker, a `TodayCardPlacement`, an order, the change topics that refresh it and plain-text fallback.
   Build a `Card` with `Card.Create()` in `GetCardAsync` and pass the fallback to `Build`; the
   host renders it with the shared `PaneCardControl`, without a module-specific pane or Razor
   component. The contributor runs in the signed-in user's scope and receives no caller-supplied
   owner ID. Register submit-action handlers with
   `builder.TayOs.AddCardActionHandler<T>()`; keep capability, grant and approval checks in the
   `ICardActionHandler`.
6. To contribute a section to The Today Paper, implement `ITodayPaperContributor` and register it
   with `builder.TayOs.AddTodayPaperContributor<T>()` from the owning module. Keep the section ID
   stable: saved editions use it to locate the lead without loading the module. Supply the section's
   order, notices and display stories separately from bounded model candidates. Recheck current
   source access before the model call and before saving. If a candidate supports enrichment, the
   owner authorizes the additional read; enriched text is never part of the model prompt. For display-only
   masthead content, implement `ITodayPaperMastheadContributor` and register it with
   `builder.TayOs.AddTodayPaperMastheadContributor<T>()`. The owner provides the finished display text
   or a notice. Today saves it with the edition but never includes it as a story or curation candidate.

## Module primitives

A module (such as `TayOs.Mail` or `TayOs.Calendar`) references only Core and `TayOs.Plugins` and
registers through `builder.TayOs.AddX()`. `TayOs.Plugins` gives it:

- **Jobs.** `AddJob<TPayload, THandler>` as above. A handler gets a `JobContext` with the
  owner's `User`, the job's details and lease in `Job`, its `Connection`, and `ReportAsync` for progress, and
  returns a `JobOutcome` with a `JobResult`. Module-specific results go in a named section with
  `JobResult.WithSection` and `GetSection`. Throw `TransientJobException`, `JobReconnectException`
  or `JobFailedException` for the outcomes the worker maps.
- **Transactional job admission.** A scoped `IJobAdmissionPolicy` checks a kind's request under
  the queue's owner lock. It can select the connection from a confirmed preview and initialize
  progress. Modules use `IJobStateStore` to check completed jobs and fence their writes on the
  active lease. A kind registered for write receipts may report an in-flight write's outcome
  after cancellation, but only while the original attempt holds the lease.
- **Account sync.** `AddAccountSync<TFeature>(kind, interval, source, title)` queues `kind` every
  `interval` (at least a minute) for each account, of every owner, whose bound features include
  `TFeature`. `AccountSyncScheduler` lists due connections through Core's `IAccountSyncDueConnections`,
  binds each account in its owner's scope and queues one request per account and interval slot. It
  implements `IScheduledWork`: one tick runs every schedule, and a transient failure in one schedule
  doesn't stop the others. It skips an account
  while a job of the kind is queued or running, when one was queued within the interval, during a
  provider-requested pause, and when the latest one asked for a reconnect, until the owner reconnects.
  Keep the default account lane and use `JobCoalescing.SameKindAndConnection` so a manual refresh and
  a scheduled one coalesce, and the worker can recheck the pause before running any sync on that account.
  If a queued or manual sync reaches the worker during a pause, it reports the pause without calling
  the provider or keeping other jobs waiting on the account lane.
  The scheduler never depends on a provider: it checks only the saved deadline and the bound features.
- **Conditional account sync.** A provider can return `AccountSyncResult<T>` with updated data, not
  modified, or deferred. It converts headers such as `X-Poll-Interval` and `Retry-After` into a
  `NotBeforeUtc` using its injected `TimeProvider`; it can also return the remaining budget, its
  reserve, and the budget reset time. The platform uses the later of a future poll deadline and
  a future budget reset when remaining requests fall below the reserve. This pause applies to all
  registered syncs for that account, but never makes a sync run sooner than its configured interval.
  Bind the current grant by revision, open `JobContext.OpenAccountSyncAsync(revision, ct)`, and
  pass its `Cursor` to the provider for conditional requests. Report any `Hints` as soon as the
  response arrives, including for not-modified or deferred responses. Reporting has its own short
  deadline so cancelling after a provider response doesn't discard a known pause. Apply and publish
  module data only for an updated response, then call `AdvanceCursorAsync` if it supplies a replacement. Cursors
  are opaque, protected at rest and isolated by owner, connection and sync kind. Reconnecting clears
  the cursor but preserves any active pause for that account. An unreadable cursor is treated as
  missing so the provider can return a fresh snapshot. Never include cursor values or raw headers
  in job payloads, results or logs.
- **Change topics.** Define a module's topics next to its kinds, as `MailChangeTopics.Inbox(alias)`
  and `CalendarChangeTopics.Calendar(alias)` do, and publish with `IOwnerChangePublisher` only
  after the write commits.
- **Feature denials.** To deny an account feature from the module's own state, register an
  `IFeatureProvider<IAccountFeatureContext>` link at a positive order with
  `AddFeatureProvider<IAccountFeatureContext, T>(order)` and call `context.Deny<TFeature>()`. A denied
  feature isn't bound, so `Features.Get<T>()` returns null and `GetRequiredFeature<T>()` throws.
  `account.IsNotAllowed<T>()` tells a denial apart from a provider or grant that doesn't offer the
  feature, so a handler can say it isn't allowed rather than ask for a reconnect. Links are scoped and
  run in the account owner's scope.
- **Retention.** An `IRetentionPolicy` registered with `AddRetentionPolicy<T>()` prunes the
  module's expired rows each hour, after the platform's own retention, in a system scope. A
  transient failure is logged and retried on the next run.
- **Structured AI replies.** `TayOs.Ai.StructuredAiReply` parses and validates a model's JSON
  reply for application workflows.
- **Cached images.** A provider that shows fetched images registers an `ICachedImageReader` with
  `AddCachedImageReader<T>()`. The host maps each reader once at `<RoutePrefix>/{key}` (lowercase
  segments, unique per reader) for signed-in owners, with `nosniff`, `private, no-cache` and a sandboxed
  CSP, and serves only bytes whose `ImageSignature.Sniff` type matches. Reads never fetch: the provider
  fetches with `PublicDestinationPolicy`, `BoundedContent` and no redirects, then hands out unguessable
  keys. `PublicImageCache` packages this for public images: a bounded memory cache under unguessable keys,
  `ETag` and `Last-Modified` revalidation with a 60-second reuse cap, failure memory, signature sniffing and a
  per-provider host allowlist and route prefix, fetched through `PublicImageCache.CreateHandler()`.
  `TayOs.Provider.Wsdot` and `TayOs.Provider.DriveBC` serve traffic camera snapshots this way.
  DriveBC is a keyless source that owners enable in Connections → Traffic cameras. Its daily
  catalog is shared across owners and keeps the last successful response if refresh fails. Contains
  information licensed under the [Open Government Licence – British Columbia](https://www2.gov.bc.ca/gov/content/data/policy-standards/data-policies/open-data/open-government-licence-bc).

Modules that own tables add an `IDbModelBuilderPlugin`, as described in
[database model plugins](data-and-persistence.md#database-model-plugins).

## Collections and memory

Public and cross-assembly APIs use one rule for collections, so a caller can tell from the type
whether a result is a snapshot, single-pass or streamed:

| Callers need to… | Use |
|---|---|
| Enumerate once, synchronously | `IEnumerable<T>` |
| Enumerate and read the count | `IReadOnlyCollection<T>` |
| Index, revisit or rely on the order of a snapshot | `IReadOnlyList<T>` |
| Add to or remove from the caller's collection | `ICollection<T>` |
| Process items as a producer yields them | `IAsyncEnumerable<T>` |

- Arrays and `List<T>` are fine as internal storage and as the instance behind a read-only
  contract. Don't cast a returned read-only collection back to its concrete type to mutate it.
  Replace the snapshot on reload rather than mutating a list already handed to callers.
- Return `IAsyncEnumerable<T>` only when the producer can yield incrementally (a paged provider
  read or `AsAsyncEnumerable()` over a query) **and** the consumer doesn't buffer everything. When a
  caller needs a full snapshot anyway, such as `CalendarSync`'s atomic write, stream internally and
  return the list. Changing a return type alone isn't an improvement.
- Don't add `ToArray()` or `ToList()` to an already materialized result or to pass a sequence that
  is enumerated once.

Reduce allocations in this order:

1. **Don't buffer.** Read responses and files as streams under an explicit size cap. Keep paging
   in SQL with `Take`, project only the columns a read needs, use `AsNoTracking()` for read-only
   queries, and enumerate large reads with `AsAsyncEnumerable()` while building only the final
   result (as `NewsGroupedDigestStore` does).
2. **Don't copy.** Open a stream or decode text over the bytes you already hold. For
   `ReadOnlyMemory<byte>`, use `MemoryMarshal.TryGetArray` to wrap the exact segment and copy only
   when it isn't array-backed. Hash or measure serialized JSON by writing through a
   `Utf8JsonWriter` instead of materializing a byte array or string.
3. **Pool short-lived scratch storage only.** Rent from `ArrayPool<T>.Shared` and return in
   `finally`, as `PublicHttpFetcher` does. Pass `clearArray: true` when the buffer may have held
   private content: mail, tokens or provider payloads. Never pool data that is cached, returned to
   a caller or stored, and avoid scratch buffers over 85 KB, which land on the large object heap.
4. **Pool `StringBuilder` only on measured hot paths,** through an `ObjectPool<StringBuilder>`
   with a retained-capacity limit.

A memory change preserves behavior: size limits, validation failures, owner scoping,
transactions, retry and failure semantics, hashes and persisted shapes. Add a focused test where
one could regress.

## Durable jobs

Panes submit a `TabWorkRequest` and render `WorkItemProgress`. `TayOs.Jobs` registers its owner link,
the job state and log stores and `JobWorker` through `builder.TayOs.AddJobs()`. The owner link creates each
user's `JobQueue` and `AgentOrchestrator`, which use the user's ID and `user.Data` for enqueue, reads,
cancellation and retry. Read the work items with `user.Jobs` (Core), and the owner's latest jobs and job
logs with `user.JobStates` and `user.JobLogs` (`TayOs.Plugins`). Until each module and the host take
their user, the shared `IAgentOrchestratorService`, `IJobStateStore` and `IJobLogReader` registrations
forward to the scope's user when called; the rest of `IJobStateStore` works on the caller's context and
binds no owner. Claims, leases and `AccountSyncScheduler`'s due-account listing are owner-agnostic and take
owner IDs explicitly; the scheduler then opens each owner's user to queue its jobs. The hosted
`JobWorker` loop waits for work, limits concurrency and backs off after a failed claim; each
`JobDispatchCycle` claims a job in a system scope, opens the claimed owner's user around the handler,
disposes it afterwards, and then finishes the job or queues its retry. Handlers implement `IJobHandler<TPayload>.RunAsync(payload, JobContext
context, ct)`. `context.User` is that opened `ITayOsUser`, not an identity from the
payload, so `context.User.Accounts`, `context.User.Feeds` and the other user features read only
the job owner's data. `context.Job` has the job's ID, execution ID, kind, attempt, connection
alias and lease. `context.Connection` resolves the job's connected account from its alias in the
user's scope with `GetAsync` or `ResolveAsync`. It is null for kinds registered with
`JobConnection.None`, and its account is null when the connection is missing or its provider is
unavailable; the handler maps that to its reconnect or failure outcome. Don't inject
`ITayOsUser` into a handler, or check the owner yourself: the worker dispatches through
`IJobHandlerResolver` from the scope of the user it opened for the job's owner, and a host that calls
`AddJobs()` without registering the user features fails at startup. `TayOs.Jobs` models the `jobs`
schema using EF Core; `TayOs.Data.Postgres` owns its PostgreSQL migrations. The worker keeps
lease maintenance separate, and progress checkpoints and results are fenced by the lease so an
expired attempt cannot overwrite a newer one. The SDK context's `IJobDatabaseOperations` uses the
caller's connection and transaction. `TayOs.Data.Postgres` implements it with PostgreSQL's database clock,
capacity lock, `SKIP LOCKED` and conditional lease updates. For owner-scoped read-modify-write,
`IOwnedRowLockStore` locks and returns a tracked row in the caller's transaction, including any
mapped concurrency token such as PostgreSQL's `xmin`.

To add a job:

1. Name its `JobKind` next to the feature, as `MailJobKinds`, `CalendarJobKinds` and
   `NewsJobKinds` do. A kind is an open, case-sensitive name of at most 32 ASCII letters, digits,
   `.`, `-` or `_`, stored as text, so a module needs no Core or schema change for a new kind.
   Reuse the public `DashboardJobPayload` if it carries the inputs you need. Otherwise pass
   `createPayload` to validate and build your own typed payload from the request on the server;
   only the value it returns is saved. For typed pane input, put it in `TabWorkRequest.Input` and
   declare its `requestInputType` on the registration. Use `JobPayload<TInput>.Read` for jobs that
   save their typed value under `Input`. Readers use the current saved shape only.
   Progress shows the payload's `Source` and `Title`, or the kind's name, unless
   the registration sets fixed `labels`.
2. Register it with `AddJob<TPayload, THandler>(kind, ...)` on `ITayOsBuilder` or
   `IServiceCollection`, in the feature's `Add…`. The registration also tells the queue how to
   admit the kind: its `lane` (null runs on the job's connection), its `coalescing` (which active
   job a new request is acknowledged as), its `idempotencyKey` (null uses the request ID) and its
   `connection` (`Required`; `None` for owner-wide jobs that must not name one, with an optional
   `connectionNotUsedMessage`; or `Optional`). Mark it replay-safe only if it's safe to resume or
   retry, and keep approval and grant rechecks at the point of an external write.
3. Declare the rest of the kind's policy on the same call. The Copilot sessions an attempt runs are
   recorded for the owner unless the kind passes `recordCopilotSessions: false`, as automatic Inbox
   triage does because its consent promises that prompts aren't saved. Pass `progress` to
   add the kind's own `WorkItemProgress` fields from its payload and result, as Calendar's preview
   and apply jobs do. `TayOs.Jobs` doesn't name module kinds.
4. The queue checks that a named connection belongs to the owner. Kinds with extra request rules
   register an `IJobAdmissionPolicy`. A module that schedules its own requests sets
   `TabWorkRequest.ScheduledDueBeforeUtc` to the slot's due time, as the News refresh scheduler does.
   Put one tick of the schedule behind `IScheduledWork.RunOnceAsync` and register the scheduler as
   both a hosted service and `IScheduledWork`, so tests run a tick through `TayOsTestHost.Services`
   without the hosted loop. The News scheduler reads due owners through Core's
   `INewsRefreshDueOwners`, which tests replace with a fake.
5. Save module output with `JobResult.WithSection` under a stable module-owned name. Read it with
   `GetSection` in the owning module, including any fallback for older saved results. Other modules
   and panes use the owner's read API rather than decoding the result themselves.

See [dashboard jobs](../../src/os-web/Data/README.md#dashboard-jobs) for the queue contract and
[Copilot job handlers](../../src/os-web/Data/README.md#copilot-job-handlers) for the SDK adapter.

## On-demand agent runs

Agent runs live in `TayOs.Agents`, registered with `builder.TayOs.AddAgents()`. The dashboard reaches them only through the
Core contracts in `TayOs.Services.Agents`; a module's entry point starts its agent workflow through
`IAgentWorkflowEntryPoints` (the News digest's host adapter does). Mail, Calendar and News register their own read tools and
scope providers. The runner checks the selected source through its provider; Mail and Calendar fence against the user's
stored account grants, Calendar also checks the inclusion revision, and News checks the public feed's access revision.
Without one of those modules, its optional tools appear unavailable and runs can start with the other sources.

The module's scoped `AgentRunService.StartAsync` accepts an explicitly authorized start with a caller-stable
request ID, definition revision, instructions and typed tool targets. Each start is limited to the sources
selected for it; there is no separate owner opt-in.
Manual starts, scheduler slots and other entry points use this same path; it does not itself schedule work
or discover definitions. A replay that passes admission returns the first run without replacing its configuration.
When an owner approves a schedule, capture `AgentRunService.AuthorizeAsync` with the selected sources
of every node in its pinned definition and save that approval with the schedule. Cron starts must supply it;
never recapture it when a slot fires.

The job row is the run record. Its protected input holds the immutable snapshot; the dispatch
payload has only its reference. Automatic retries and lease recovery use that same row and snapshot.
An explicit retry of a terminal job creates a new job row with the original snapshot. The worker
publishes the final result only through its lease- and cancellation-checked finish.

The handler binds only selected tool IDs and their exact typed job targets in the claimed owner's scope.
Each selection binds one tool to one resource. Model arguments have no authority to choose an owner,
account, calendar or feed. Approvals enumerate nodes in definition order, parent before children, using paths
such as `root/mail_triage`. Each occurrence has an approval entry, even if it selects no tools. Approval paths
and ordered selections must match the snapshot exactly. The worker rechecks the whole tree before dispatch and
before publishing, and a tool session rechecks its node's exact binding around each read. A saved flat approval is
only accepted for a single-node definition. Reconnecting an account, pausing a feed or excluding a calendar
invalidates prior approvals for that source even after access is restored.
No tool is implicitly available.

## Agent tools

Register a trusted plugin handler with `builder.AddAgentTool<THandler, TResource, TArguments, TResult>(
id, description, validateArguments, validateResult)` inside the module's `extension(ITayOsBuilder)` block.
The stable ID uses lowercase namespaced segments (`example.recent-items`); duplicate IDs are rejected.
The catalog exposes the description, resource type and JSON contracts for definition editors to present as
declarative choices. New typed handlers need no worker, Copilot factory or dashboard code. For an example
outside the web host, see [`TestAgentTools`](../../tests/TayOs.Testing.Plugin/TestAgentTools.cs).

Implement `IAgentToolHandler<TResource, TArguments, TResult>` and read only `context.Resource`, using
`context.User` for owner-bound features and stores. The runner dispatches through
`IAgentToolHandlerResolver` in that same scope. DI activates the handler with user-independent
dependencies. Agents provides `AgentOwnerResource` as an explicit scope, not a fallback for a
missing account, calendar or feed. Mail, Calendar and News provide `AgentAccountResource`, `AgentCalendarResource`
and `AgentFeedResource`, respectively. A scope provider supplies picker labels, missing-source guidance,
selectable options (including disabled options), attribution and the resource's current grant revision.
For another resource, derive a typed record from `AgentToolResource`. In the module's `IUserFeatureContext`
owner link, use `context.Host.SetAgentToolScope<TResource>(() => ...)` to supply the scope as a keyed
user feature. Its factory runs on first lookup and should use the user from the link, not DI. Set `IsNamed` for a scope
that accepts a key instead of listing options. Both picker values and entered keys for custom resources use the
existing `named` target format. Resolve only the exact host-selected value for that owner,
return null when denied and change the grant revision whenever authorization or the resolved resource identity changes.

For a tool that reads a connected account feature, use `AgentAccountResource<TFeature>` as its resource
type and call `context.Host.SetAccountAgentToolScope<TFeature>(toolLabel, scopeLabel, missing)` in the
feature owner's user link. Tools for the same feature share that scope and its labels. The picker lists
only accounts with a current grant for that feature; their aliases are saved as `named` targets. Inside
the handler (including a briefing read), use `context.ReadAccountFeatureAsync((feature, ct) => ..., ct)`
instead of looking up the alias again. This binds the feature only at the approved revision and releases
it after the callback. The runner still checks the grant and feature before and after the tool read.
The module's guidance is shown if the source becomes unavailable. Mail's saved `account` targets keep
their separate scope and synced Inbox requirements.

A tool may supply a typed `readBriefing` callback to `AddAgentTool`. Share retrieval with the handler;
return bounded `AgentReadItem` excerpts and separate citation links. The runner checks the same binding before and
after retrieval and sends only excerpts to the model. Taylor OS renders the citation links.

Arguments are JSON objects with strict member binding; supply validation for values and result shape.
Don't accept target IDs or authorization in either contract. Return bounded excerpts, timestamps and references,
not raw bodies. These are trusted in-process **read-only** handlers, not a sandbox for uploaded code. Don't
register writes, shell, file access, arbitrary network or MCP, and don't log prompts, arguments or results.
The bundled `tayos.mail`, `tayos.news` and `tayos.calendar` tools only read the chosen saved Inbox, public feed
excerpts, or included calendar, respectively. Each returns at most ten items.

Weather and Traffic register their own read-only tools with module-owned resource types, so they use the `named`
target format and list their choices in the agent editor:

| Tool | Source the owner picks | Returns |
|---|---|---|
| `tayos.weather.forecast` | A saved place whose host has an `IForecastFeature` | Current conditions and 1-7 days in the owner's units, with the provider's credit and licence |
| `tayos.weather.alerts` | A saved place whose host has an `IAlertFeature` | Up to ten active alert summaries with each issuer's link; the status separates `active`, `none-active`, `not-covered` and `unavailable` |
| `tayos.traffic.snapshot` | A saved camera whose source has a registered `ITrafficSnapshotReader` | Whether a validated snapshot is cached, its reported capture time and the provider's credit; with the image opt-in, the cached snapshot image too |

The handlers read only the bound place or camera through the user's provider-neutral place features or the snapshot
reader whose provider ID matches the camera's source. The snapshot tool never returns image URLs and doesn't describe
road conditions itself. None of these tools is added to existing agents or Daily Briefing.

`tayos.home.states` uses the shared account scope to read live states only for saved, non-sensitive Home devices.
It accepts `limit` (1–10, default 5) and an optional literal `query` against saved IDs, names and areas. It returns
untrusted names, areas, states and last-change times from the selected account. `omitted` counts saved matches
left unchecked by the limit; it doesn't count devices excluded as sensitive. The pre-read callback uses the same read
at the default limit and notes when the sample is incomplete. Selecting this source does not enable device control
or add it to Daily Briefing.

`tayos.photos` reads `albums` (default) or already-synced `memories` from the selected Photos account
with `limit` 1–10 (default 5). It returns only untrusted titles, dates when available, counts, and the
number of additional items in the bounded list. Memory counts describe the saved sample, not totals.
The pre-read callback selects up to five of each, with no photo or album links. No image data or
provider identifiers are returned, and the tool doesn't start a memory sync.

### Data-use policy and sensitive items

A provider declares whether its accounts' data may reach the model with
`tayOs.AddAccountDataUse(kind.Id, new AccountDataUse(model, maxCacheAge))`. The host binds that `AccountDataUse`
on every account of the kind after all provider links, so a link can't change it; read it with `account.DataUse`.
An account whose provider declares nothing is `AccountDataUse.Unrestricted`.

- `ModelUse.Never` accounts are display-only. The shared account scope doesn't list them, and the runner denies an
  approval or read from any scope whose resource implements `IAccountSourceResource` (`AgentAccountResource`,
  `AgentAccountResource<TFeature>`, `AgentCalendarResource`). Implement it on a module resource that reads one account.
- `ModelUse.OnlyWhenSelected` accounts reach the model only through sources the owner selects for a run, including a
  schedule's saved, approved selection. Automatic summaries check `AccountDataUse.AllowsAutomaticUse` first.
- Mark an item that must never reach the model, such as presence or health detail, as sensitive. Set
  `Sensitive = true` on a briefing's `AgentReadItem`, and implement `IModelSafeResult<TResult>` on a tool result whose
  items can be sensitive. The host drops them before the result is validated, sent to the model, recorded in the
  Copilot session or cited in the run's sources.
- Today Paper contributors set `SourceAccount` on a `PaperStory` read from a connected account, and `Sensitive` on a
  story that must never reach the model. Curation sends only stories whose account allows automatic use. The saved
  edition drops sensitive stories, `Never` stories and stories whose account no longer resolves, and stamps
  `ExpiresAt` from the account's maximum cache age. Enrichment can mark a story sensitive but can't clear the mark. The
  curation expires with the earliest-expiring story Copilot saw. Readers of the saved edition hide expired stories and
  show an expired curation's edition as uncurated. `/today/paper` and the Today edition block keep one `TimeProvider`
  timer for the edition's `NextExpiresAt`, reread when it fires and dispose it with the component.
- A module whose account data doesn't cascade from the connection, or that must honor the maximum cache age, registers
  an `IAccountDataRetention` with `tayOs.AddAccountDataRetention<T>()`. `Owners` lists, on a system context, the owners
  that may hold its data. `PurgeAsync` removes the user's data that `user.ReadCacheCutoffAsync(alias, now, ct)` says to
  remove: everything when the account no longer resolves, and anything read before the maximum cache age. The
  platform runs every retention for the owner through `IAccountDisconnectObserver` once an account removal commits.
  This is best effort, and a failure logs only its exception type. The hourly retention sweep runs each retention for
  every owner it lists and is the guaranteed path. Today scrubs saved editions, Home deletes stale readings, Tasks
  deletes stale lists, and Calendar caps its cached agenda's lifetime at the maximum cache age.

### Image results

A tool that can show the model an image registers with `builder.AddAgentImageTool<THandler, TResource, TArguments,
TResult>(id, description, imageOptIn, validateArguments, validateResult)` and implements
`IAgentToolImageHandler<TResource, TArguments, TResult>`. `imageOptIn` is the owner-facing label, such as
"Let this agent view camera images". Image access is a separate per-agent opt-in in **My agents**, off by default:

- The opt-in is stored on the private agent's tool selection (`AllowImages`) and is part of the approved selection, so
  turning it on needs a new approval. Existing agents, schedules approved without it, built-in agents and briefings
  never get images; built-in snapshots that ask for images are rejected, and the opt-in is rejected for text-only tools.
  A pinned private subagent keeps its own opt-in, so its parent's run and schedule approvals show the image notice too.
- Without the opt-in the runner calls `ReadAsync` and the model gets the JSON result unchanged. With it the runner calls
  `ReadWithImageAsync`, which returns the JSON result and at most one `AgentToolImage`.
- An image must be JPEG or PNG, at most `AgentToolImage.MaxBytes` (512 KiB), and its bytes must carry the declared type's
  signature. GIF (which can animate), WebP and every other type are rejected. A run sends at most
  `AgentRunToolSession.MaxImages` (4) images; one more read fails the run with `agent_tool_limit`.
- An image comes only from data the provider already holds for the exact bound resource. Never accept a URL,
  ID or image address from the model, and never fetch an address found in a result or image. The Traffic tool reads
  the bytes the camera's own snapshot reader cached, through the `ICachedImageReader` that serves its same-origin path;
  reading that cache never fetches.
- The usual owner, source, grant and revision checks run before retrieval and again before the image is sent. The
  Traffic handler also checks the camera and its provider again after reading the cache, so a removed or paused camera
  or a provider that's turned off fails closed with `AgentToolAccessException`. Images over the limits or of another
  type aren't sent; the result says `unsupported`, or `unavailable` when there's no cached snapshot.
- Each image carries a citation naming its source and capture time and saying that conditions are interpreted from
  the image. The model gets it as text with the image and is told to cite it when its answer uses the image, and the
  run adds it to the result's sources.
- Enabling a schedule for a private agent that can view images requires the agent revision the owner reviewed
  (`IAgentSchedules.EnableAsync(..., agentRevision)`). The Schedules pane clears a pending approval when the agent's
  image access or revision changes.
- Image bytes and prompts aren't logged. The Copilot session journal keeps a tool's text, redacted as JSON, and records an image
  only as `{"omitted":"binary"}`. The agent editor, private agent card and schedule approval tell owners that each image the
  agent views is sent to hosted GitHub Copilot.

A place or camera is selectable only while it is saved, not waiting to be resumed, has the capability and a provider
supplying it is set up. Otherwise the option is disabled and resolution returns null. A saved place's revision is
stored and changes when the place is saved again or resumed. Camera IDs are never reused, so a camera's revision
derives from its saved row. Turning a provider off fails resolution closed and makes reads throw
`AgentToolAccessException`, but turning it back on doesn't change these revisions, so earlier approvals apply again.

## Built-in agents

Register a shared definition in the plugin's `extension(ITayOsBuilder)` block with
`builder.AddBuiltInAgent(new("example.summary", "1", "Summary", "Summarize a saved source.",
"Summarize only the selected records.", [new("example.recent-items", Required: true)]))`.
The ID is namespaced, and `(ID, version)` must be unique. Definitions and tools may register in either order;
the host rejects unknown required tools at startup. Missing optional tools appear unavailable, and installed optional
tools are only available to a run if the owner selects a source.

Publish a new version when metadata, instructions or requirements change. A durable run stores its exact
definition version and selected sources in the encrypted job snapshot. The worker will not substitute
another version, and removing a version doesn't alter earlier results. Shared definitions aren't editable in
the dashboard.

In **Agents → My agents**, owners can create a private definition or copy a built-in's instructions,
tool requirements and selected sources into an editable draft. The picker uses the host's registered tools;
custom plugin scopes use an owner-authorized source key. An optional tool without a source isn't exposed
to the model. Instructions are plain text, and a saved source is a typed reference, not a credential or endpoint.
Copying preserves the declarative definition, not any built-in entry point or its implicit source selection.
Built-ins appear alongside private agents with a **Built-in** badge. **Remove** hides all versions of the
built-in from that owner's list only; its schedules keep running and history is unchanged. **New agent →
Start from a template** lists all installed versions, including removed ones, and can add a removed built-in
back or make an editable private copy. The Agents module stores visibility by owner and built-in ID.

The editor's **Review** action queues an owner-scoped `ReviewAgentDefinition` job through `IAgentOrchestratorService`
(`AgentDefinitionReviews` in `TayOs.Agents`). It sends only the draft's text: its name, instructions, card-output choice,
tool and source labels, and its subagents' function names and descriptions. Source keys, source data, tool results
and run history aren't sent. A review needs the same explicit hosted inference approval as a run, and
`AgentRuns:AllowHostedInference` must be on when it's queued and when it runs. The draft is stored only in the job's
protected input; the payload holds the review's ID. The reviewer is a fixed, versioned prompt
(`AgentDefinitionReviewer.PromptVersion`) with no tools. Its reply is untrusted JSON: Taylor OS keeps at most ten
proposals, one per field, that name the title, the instructions or a listed subagent's description and fit that field's
limits, plus at most five short notes, and discards everything else. A reply that isn't the expected JSON object fails the
job. Saved results are validated again when read. Proposals never change tools, sources or subagents, and a review never
saves or approves anything; the editor applies an accepted proposal to the unsaved draft only, and an accepted subagent
description keeps that subagent's pinned agent, revision and sources.

Saving appends an encrypted, owner-scoped revision. Starts verify the current active revision under the
same owner lock as edits and archives, then queue an encrypted snapshot. Archiving blocks new starts
from every trigger, including cron and explicit retry, but leaves queued runs and history intact. The worker still checks
current grants for each run and read. Once the archive commits, it also pauses the agent's schedules, even if the
request is cancelled, instead of leaving them active to retry rejected starts. Queue admission refuses a schedule
whose agent is archived and pauses it, so a schedule that a failed pause leaves enabled never runs.

Private definitions can store an ordered list of named subagent references, each with a description and a pin.
A private pin uses the owner's `private:<id>` key and an exact revision. A built-in pin uses the exact ID,
version and fingerprint plus its selected sources. A built-in is a leaf. Pins are part of the encrypted
private revision; resolving a tree uses each private revision's own protector and never substitutes the newest
revision. Save and admission validate up to five direct children per agent, five levels below the root and 16
subagent occurrences across the tree. Cycles are checked by definition key, not revision. Function names are
unique among siblings and cannot shadow the node's selected source tools.

The private agent list reports **Update available** when the same private definition has a newer revision, and
**Needs review** when a pin is archived or unavailable. A still-installed built-in pin with the same fingerprint
stays **Current**; built-in version strings aren't ordered. An unavailable pin prevents start or retry.
Admission checks the resolved tree against the owner's saved revision under the owner lock, and retry also
requires the original root revision to still be current. Archiving a private agent pauses enabled schedules for
the archived agent and for definitions that reference it directly or through pinned descendants.

Manual and scheduled runs require hosted inference approval for all source selections in the resolved tree.
The worker binds that approval to the owner and to every node path before running. It rechecks the whole tree
before inference dispatch, before and after delegation, and before publishing the final result. Each source read
also rechecks its own grant before and after retrieval. No node can borrow a sibling's or ancestor's tools.

Each parent sees one host-owned function per direct child. Calling it with a non-blank `task` (up to 4,000
characters; only CR and LF are allowed as control characters) starts a separate Copilot turn using the pinned
instructions and that child's bound read tools. Pre-read children get their source sections instead of tools.
Children don't request or render cards. They return cleaned text, capped at 8,000 characters, in an
`UntrustedSubagentReply` tool result. No Copilot built-in tools or SDK custom agents are enabled.

Sibling calls run serially. Each function can run at most three times per parent turn, and the run can start at
most 16 delegate calls. Each call gets a fresh read budget (24 calls, 4 KB arguments and 16 KB per result)
and the `Copilot:RunTimeout` turn limit. A tree run has an overall `AgentRuns:TreeRunTimeout` limit (default 10
minutes); a run without children retains the existing `Copilot:RunTimeout` deadline. A delegate stops the
whole run on failure, even if the parent model catches the tool error. Errors name the failing node path and
do not include prompts, model output or tool payloads.

`AgentRunProgress` checkpoints contain only per-call status, path, title, timestamps and counts. A retried tree
starts over. Tree turns skip the Copilot session journal so it can't publish prompts or replies mid-run.
Only the job's lease-fenced final save publishes `AgentRunSteps` (one entry per call, in start order, with
pinned revision, sources read and a 500-character text excerpt) and the combined `AgentRunSources` attribution.

**Agents → Activity** shows the status, timing, definition revision and trigger for each retained
run, alongside agent sessions. Selecting a failed or cancelled run shows the latest retained success for the same definition
separately. Only successfully used, host-bound sources are attributed; labels and stable,
credential-free links come from the tool binding, never the model. Cancellation uses the job queue's
existing worker signal and finish fence. In-flight tool calls receive the run's cancellation token.
See [retention and deletion](../../src/os-web/Data/README.md#retention-and-deletion).

### Pre-read mode

A built-in definition can set `Mode = BuiltInAgentMode.PreRead` in its object initializer. Before the model turn,
the run reads every selected source through its tool's briefing reader (the optional `readBriefing` argument of
`AddAgentTool`), behind the same owner, resource and grant checks as tool calls. The prompt holds one section per
tool, in definition order, labeled with the tool's display label: its scope provider's `ToolLabel`, else the
definition tool's `UnavailableLabel`, else its ID. The model gets the excerpts as untrusted data and no tools.
Taylor OS records a status for each section and the citation links from the briefing readers, independently of the
model response. An empty read is reported separately from an omitted source; revoked access stops the run instead of
silently replacing the selected source. When no section has records, the run returns "No records were available to
summarize." without calling the model. The host rejects a pre-read definition at startup when one of its installed
tools has no briefing reader, and pre-read runs ignore `CardOutput`.

`MinimumSources` sets how many sources a run must select, and `FeaturedOrder` sorts featured definitions
before other built-ins in **Agents → My agents**, by ascending order. `Mode`, `MinimumSources` and `FeaturedOrder` aren't part of the
definition fingerprint, so adding them kept existing fingerprints; still publish a new version to change them.

Daily Briefing is a pre-read definition with a minimum of one source, featured first. It reads up to five saved
records each from the selected Inbox, public feed and included calendar, using the `tayos.mail`, `tayos.news` and
`tayos.calendar` briefing readers.

### Card output

A definition can show its result as an [Adaptive Card](dashboard.md#adaptive-cards) instead of plain text. A built-in
definition opts in with `CardOutput = true` in an object initializer on its `BuiltInAgentDefinition`, which is
part of its version, so publish a new version to change it. A private definition opts in with **Show the result
as a card** in its draft, which saves a new revision. When a definition opts in, `AgentRunJobHandler` sends the
card schema as `AgentRequest.ResponseSchema`. It allows only the supported `TextBlock`, `FactSet` and one level
of `Container`, and requires a plain-text `fallbackText`. The worker validates the reply with
`CardParser.Parse` and saves the card JSON in the run result's optional `AgentRunCard` section, next to the
text. The run detail parses it again and shows it inside `CopilotOutput`. Sources and source statuses show as
they do for text results.

If the reply is malformed, oversized, uses HTML, actions or only unsupported elements, nests a `Container` in another
`Container`, has no visible text or facts, or needs card-level fallback, the run saves `fallbackText` (or the
cleaned raw reply) as its text. The run detail shows that text with a short notice that the card couldn't be
shown. The detail applies the same checks when it reads a saved card. A reply over four times the card size
limit isn't parsed; the run saves a bounded excerpt of it. Definitions that don't opt in, and runs saved before card output, have no card
section and show exactly as before. [Pre-read](#pre-read-mode) definitions such as Daily Briefing ignore card output
because they build their own prompt.

### Scheduled runs

In **Agents → Schedules**, owners schedule a built-in agent (with its sources) or a private agent using
standard five-field cron (minute, hour, day of month, month, day of week) and an explicit time zone.
`CronSchedule` validates the expression and previews upcoming local times with their offsets. Lists, ranges,
steps and month and day names are supported; when both day fields are restricted a day matches either, as in
Vixie cron. A local time skipped when clocks move forward doesn't run, and a repeated local time runs once, at
its first instant.

A new or edited schedule is saved paused. Enabling it captures the current definition snapshot and
`AgentRunService.AuthorizeAsync` approval, encrypted with the `agents.agent_schedules` row. Every edit, pause,
enable, archive or failure changes the row's revision under the owner lock that queue admission also takes.
Updating a pin or changing a node's selected sources in the parent tree saves a new parent revision, so a
schedule approved for the old revision cannot dispatch against the new one. Editing a child without updating
its pin does not change the parent's approved revision. Private agent cards and schedule cards expose
`ApprovalNodes` with the current paths, revisions, titles and selected source labels for approval views.

`AgentScheduleScheduler` lists due schedule IDs across owners every 30 seconds and calls
`AgentScheduleDispatcher` in each owner's scope. The dispatcher queues only the latest due tick, so missed
ticks after downtime coalesce into one run, through `AgentRunService` with the `Cron` trigger and a schedule
slot (schedule, revision, due instant). Admission rejects a slot for an earlier revision, a paused or removed
schedule, or a tick already handled, and skips a tick while the schedule's previous run is still queued or
running. The run and the schedule's next due tick commit in one transaction, so several schedulers, restarts
and replays queue each tick at most once. A rejected approval, source, definition or inference setting pauses
the schedule with an actionable error; the owner re-approves by enabling it again. Pausing, editing or removing
a schedule doesn't cancel runs it already started; cancel them in run history.

### Moving an existing AI job to an agent run

Move an AI job when it needs owner-visible run history and can snapshot a versioned definition and
explicit authorization without changing what it reads or publishes. Keep deterministic feed refresh,
Inbox and calendar sync, and maintenance on the job infrastructure. Leave the Inbox triage trigger
on its existing event-driven path.

The News digest keeps its existing dashboard action, job kind, owner-wide queue lane and coalescing
key. The new action uses shared agent admission and a protected versioned snapshot. The News entry
point discloses its fixed, owner-scoped public-article policy; it doesn't expose other tools or let the
model choose sources. Recheck that policy and the operator setting before sending data and before
returning the result. Keep the existing structured result and publish only at the worker's fenced
finish so failures and cancellations cannot replace the last good digest. Do not infer schedule
consent from the existing action. For a cutover that reuses a job kind, document how workers hand off
legacy payloads and test both payloads against the same queue.
