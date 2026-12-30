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
Use `ScriptedHttpHandler` for HTTP request snapshots and queued responses, and
`ScriptedChatClient` to script non-streaming replies without contacting Copilot.

`InMemoryInboxTriageRunStore` holds one mailbox's triage sweep: add conversations,
set `Revoked` or change `Grant` to simulate a consent or grant change, and read the
saved results and errors. `InMemoryInboxTriageScheduleStore` lists the mailboxes a
test marks due; keep the real due query on PostgreSQL.
