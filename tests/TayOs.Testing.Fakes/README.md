# Database-free module tests

Reference `TayOs.Testing.Fakes` from a test project. Give each test a new
`TayOsTestHost`, register a fake's contract with `With<TContract>(fake)`,
then call the module's public registration in `Configure`:

```csharp
await using var host = new TayOsTestHost()
    .With<IJobQueue>(queue)
    .Configure(tayOs => tayOs.AddYourModule());
await using var user = await host.OpenUserAsync();
```

`OpenUserAsync` creates a per-user scope and runs the registered user feature chain.
Pass `seed:` to install owner-specific features before the chain runs, such as
`IUserAccountGrants`. When a store is installed by a user link rather than
dependency injection, use a test decorator link as in
[`SkiResortHostTests`](../TayOs.Mountains.Tests/SkiResortHostTests.cs). No hosted
services are started. Dispose the host to release opened scopes, link resources,
and disposable fakes registered through `With`.

`InMemoryJobQueue` records requests and lets tests drive claim, finish, and cancel
outcomes. Use a separate queue per test user; it does not model worker leases,
admission, or transaction behavior. `host.Changes` publishes and records owner
topics and can expire watches without recording a write. The connected-account
doubles model revision fences and async state queries against an isolated EF
in-memory store. The in-memory provider does not check relational translation;
keep PostgreSQL tests for translation, transactions, and constraints.
`ProviderAccountTestHost` uses the registered provider's store to save a grant
with its own row type in owner-bound EF InMemory data. Use `BindCredentialAsync`
to exercise the account feature chain with the saved access and a scripted HTTP
client, and pass `sockets:` to stand in for the host's credential socket connector; no
production database or credentials are needed. `SaveGrantAsync` saves a
delegated grant with synthetic tokens, and `DelegatedRow` returns the provider's own row
from such a grant for helpers, such as the Google and Microsoft fixtures, that build their
own account feature context.
`InMemoryAgentScheduleStore` implements `IAgentScheduleStore` and `IDueAgentSchedules`, keyed by owner, so
Agents tests can assert saved schedules without PostgreSQL. A single lock stands in for the owner lock; the
queue-admission checks that share the owner transaction stay in PostgreSQL tests.
`InMemoryPrivateAgentStore` implements `IPrivateAgentStore` the same way, with a semaphore standing in for the
owner lock so a write's change runs alone, and `InMemoryHiddenBuiltInAgentStore` keeps each owner's hidden
built-in agent IDs.
`InMemoryAgentRunRecordStore` implements `IAgentRunRecordStore`: tests save each owner's agent jobs and
result JSON with `Save`, and reads return only the opened owner's jobs.
For system work such as a schedule, register `InMemoryOwnerScopes` as `IOwnerScopeFactory`
and resolve its `IScheduledWork` from `host.Services`, then call `RunOnceAsync` for one tick.
Each owner added to it gets its own `InMemoryJobQueue` behind `user.Jobs`; opening any other owner
fails as a removed owner. Pass a seed to `Add` to install an owner's features, such as its
connected accounts, each time it's opened. `InMemoryNewsRefreshDueOwners` stands in for the News
due-owner query, and `InMemoryAccountSyncDueConnections` for the account sync due-account query.
`InMemoryTodayPaperSchedules` stands in for both `ITodayPaperDueOwners` and
`ITodayPaperScheduleStore`, so a Today Paper tick reads and advances each owner's saved schedule.
News reads each owner's followed sources through `Func<ITayOsUser, T>` factories for
`INewsFeedStore`, `INewsOpmlListStore` and `INewsFetchCredentials`; register them before
`AddNews()` to use `InMemoryNewsFeedStore`, `InMemoryNewsOpmlListStore` and
`InMemoryNewsFetchCredentials`, with one set per owner. They publish `ChangeTopic.FeedSources`
on writes so the owner's feed sources rebind; `Seed` adds rows without publishing, so seed before
opening the owner. `InMemoryNewsPublisherEntries` stands in for the shared publisher catalog.
`InMemoryNewsRefreshStore` backs `INewsRefreshStore` for the same owner: build it over that owner's
feed store and credentials, and it saves refreshed entries, serves them as the feed store's digest,
and expires rejected sign-ins, returning their saved articles to the feed excerpt. A retryable
article is due again an hour after it's saved, so advance the clock you pass the store. Set `LeaseHeld` to lose the job lease, `NextSaveFailure` to fail one
save, and read `Saves` for what each attempt saved. Saves ignore conditional-request state, so keep
validator and content-hash checks in the RSS and PostgreSQL tests.
`InMemoryNewsOpmlListStore` also backs `INewsOpmlSyncStore`: build it over the owner's feed store
and clock, and a list refresh reconciles the list's feeds there, records each save in `Syncs` and
sets the list's sync error. Pass the owner's `IUserData` to keep the list provider's validators
after a complete read, as the real store does. `InMemoryNewsFeedStore.ExistingLookups` counts
already-followed lookups, and `OpmlEntryUrl` returns the listed URL a list feed came from.
`InMemoryNewsGroupedDigestStore` backs `INewsGroupedDigestStore`: set `Articles` and `Latest`, and
read `Reads` for each window the digest job asked for.
`InMemoryUserPageStore` implements `IUserPageStore` keyed by owner: `Seed`, `SeedLayout` and `MarkSeeded` save
pages, raw layout JSON and the starter marker without running the rules, and `Pages`, `Layout` and `IsSeeded` read
them back. A write's changes apply together when it returns. `InMemoryDashboardPreferenceStore` does the same for
`IDashboardPreferenceStore`. Register them before TayOs.Data's `AddUserPages()`.
`InMemoryCalendarStore` holds one owner's calendar connections, selections and
saved previews; tests connect, reconnect or disconnect accounts, complete previews
and lose leases on it. `InMemorySharedCache` keeps cache entries in process.
`InMemoryTaskMutationStore` holds one owner's Tasks connections, saved sources and
queued writes; tests connect or reconnect accounts, queue writes, lose leases and
fail the next write receipt on it.
`InMemoryHomeEntityStore` holds one owner's Home allowlist and latest states; tests
connect or disconnect accounts on it, and it records refresh areas like states. Register a `Func<ITayOsUser, IHomeEntityStore>`
that returns one store per owner before `AddHome()`.
Use `ScriptedHttpHandler` for HTTP request snapshots and queued responses, and
`ScriptedChatClient` to script non-streaming replies without contacting Copilot.
Use `ScriptedEmbeddings` for embedding requests, vectors and failures.
`InMemoryMessageDigestStore`, `InMemoryMessageEmbeddingStore` and
`InMemoryMessageBodyStore` capture one opened owner's message-processing writes.
Keep database grant, lease, retention and similarity behavior on PostgreSQL.

`InMemoryInboxTriageRunStore` holds one mailbox's triage sweep: add conversations,
set `Revoked` or change `Grant` to simulate a consent or grant change, and read the
saved results and errors. `InMemoryInboxTriageScheduleStore` lists the mailboxes a
test marks due; keep the real due query on PostgreSQL.

`InMemoryCleanupPlans` implements `ICleanupPlans` and `ICleanupPlanRuns` for one owner's
cleanup previews. `Suggest` adds eligible mail with its classifier suggestion, folder and vector,
which cleanup jobs read and plan, and `Confirm` stands in for queue admission. Change `Grant`,
`CanMoveMail`, `LeaseLost` or `CancelRequested`, call `MakeIneligible` or `Change` (which also drops the message's stale vector), or set
`BeforeSave` or `BeforeAuthorizeSend` to simulate a reconnect, a lost lease or mail that changed or
the owner handled mid-run. It models the store's refusals and its save-time recheck of every
planned row, not its eligibility queries, digest or sender rules, which stay on PostgreSQL. `InMemoryCleanupInstructions` and
`InMemoryCleanupAgentMail` hold saved instructions and the eligible mail agentic cleanup tools
read.
