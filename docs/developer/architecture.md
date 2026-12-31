# Architecture

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Architecture decisions

| Decision | Why |
|---|---|
| Compose registered pane descriptors in the Blazor host. | `Home.razor` gives `PaneViewManager` a `PaneViewContext` with live job state and callbacks. The manager turns descriptors into tabs for `DashboardShell`. Panes use narrow inputs instead of reaching into the host or another pane, so they can render with fakes. |
| Put long-running work behind `IAgentOrchestratorService` and a PostgreSQL queue. | Jobs, progress, and outcomes outlive a Blazor circuit. The worker owns execution and retries; the pane submits work and renders its status. |
| Bind the user at the request, circuit or job boundary. | Normal stores and topic subscribers take their owner from the scope or an opened user, not from an ID supplied by UI code or a job payload. Cross-owner operations use owner-agnostic system services that take owner IDs explicitly. |
| Bind provider capabilities to each connected account. | A provider can support a feature that a particular grant doesn't allow. Callers ask for the typed feature instead of branching on Outlook versus Gmail. |
| Invalidate saved data by owner and topic. | Panes reread only their inputs when data changes; PostgreSQL records, not process-local notifications, are the source of truth. |
| Keep runtime wiring in Aspire and provider SDKs behind provider features. | Libraries can be tested without running the stack. Hosted environments supply the same web-host configuration without depending on local development resources. |

### Assembly layering

Every project under `src/` has one layer, listed in [`Directory.Build.targets`](../../Directory.Build.targets):

| Layer | Projects | May reference |
|---|---|---|
| Host | `os-web` | Anything below. It's the only production consumer of modules and providers, and the only direct project reference to `TayOs.Data.Postgres`. |
| Platform services | `TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`, `TayOs.Data.Postgres` | Core, `TayOs.Plugins`, their allowlisted packages and the .NET and ASP.NET Core shared frameworks. The PostgreSQL provider also references `TayOs.Data`. |
| Modules | `TayOs.Mail`, `TayOs.Calendar`, `TayOs.News`, `TayOs.Agents`, `TayOs.Tasks`, `TayOs.Weather`, `TayOs.Traffic`, `TayOs.Mountains`, `TayOs.Photos`, `TayOs.Today` | Core, `TayOs.Plugins`, their allowlisted packages and the .NET shared framework. |
| Providers | `TayOs.Provider.CalDav`, `TayOs.Provider.GitHub`, `TayOs.Provider.Google`, `TayOs.Provider.Ibi511`, `TayOs.Provider.Ics`, `TayOs.Provider.Immich`, `TayOs.Provider.Microsoft`, `TayOs.Provider.Rss`, `TayOs.Provider.OpenMeteo`, `TayOs.Provider.Noaa`, `TayOs.Provider.Nrcs`, `TayOs.Provider.Wsdot` | The same as modules. |
| Shared | `TayOs.Core`, `TayOs.Plugins`, `TayOs.Panes`, `TayOs.ServiceDefaults`, `TayOs.AppHost` | What their own project checks allow. None references the layers above. |

A module never references another module or a provider, and a provider never references its module:
a module's provider contracts live in Core with the module's other contracts, as the weather place
features (`IForecastFeature`, `IRadarFeature` and `IAlertFeature`) do. Modules and providers don't declare `InternalsVisibleTo`, including to tests. Each assembly's public
surface is its `ITayOsBuilder` extension class, its options and reviewed read APIs; everything else is internal.

Account providers supply Mail's thread source and cleanup destinations through `AccountProviderMetadata` at registration.
Read this metadata by the saved provider key so cached threads and historical plans can still render without tokens,
even when OAuth credentials are missing or invalid.
Metadata is not a write capability; the connected account's move feature and the grant and approval checks still gate every write.
Keep existing destination IDs stable because saved previews and their approval digests include them.

The host declares no feature code: no job handlers, schedulers, stores, entities, model plugins or
providers. `os-web/Services` holds only host concerns: sign-in, OAuth (including connected-account
resolution and delegated tokens), the current user, owner sessions, the shared cache, outbound HTTP
policy, origins and composition. Each `Components/Panes/<Pane>` folder
holds only `<Pane>PaneInputs.cs`: host registration, a user feature link, and internal sealed adapters
that implement only the pane's input contracts from `TayOs.Panes`. Pane links bind adapters after
`await next()` so they see the opened user's decorated features. Panes read the adapters from
the user cascaded by `TayOsUserBoundary`. Anything else, such as redaction or workflow logic,
belongs in the module or platform service whose read API the adapter calls.

The build enforces the references: an unlisted project, a reference to a platform service, module or
provider from anything but the host, a reference outside Core and `TayOs.Plugins`, a package outside
the project's allowlist, a direct assembly or framework reference, or friend access from a module or
provider fails the build. `TayOs.Data.Postgres` may reference `TayOs.Data`; no other production
implementation may reference another implementation. `Npgsql*` and `Pgvector*` package references
are forbidden in production projects other than `TayOs.Data.Postgres`, even if someone adds them to a layer allowlist.
`ProviderBoundaryTests` in `tests/os-web.Tests` checks the rest: each
assembly's exported types against its reviewed list, the host's types and folders, and the files in
`os-web/Services`. Change those lists only after review.

#### Adding a feature or plugin

Every new feature or plugin starts as its own `TayOs.<Area>` module, with any sources it reads in
`TayOs.Provider.<Source>` providers, and one `Add<Area>()` call on `ITayOsBuilder`. Add the project to
its layer and package allowlist in `Directory.Build.targets` and its entry point to `ProviderBoundaryTests`.
The host only adds a pane input adapter in `Components/Panes/<Pane>/<Pane>PaneInputs.cs` and the
registration call in `Program.cs`. See [adding a module](modules-and-jobs.md#adding-a-module) and
[adding a provider assembly](connected-accounts-and-providers.md#adding-a-provider-assembly).

Modules are named `TayOs.<Area>` and providers `TayOs.Provider.<Name>`, in `src/Providers/`:

- A module is `TayOs.<Area>`, such as `TayOs.Mail` or `TayOs.Weather`.
- A provider that serves only one module is named for its source:
  `TayOs.Provider.<Source>`, such as `TayOs.Provider.Rss` or `TayOs.Provider.OpenMeteo`.
- A provider that serves several modules through a connected account is named for its vendor:
  `TayOs.Provider.<Vendor>`, such as `TayOs.Provider.Microsoft` (Outlook mail and calendar) or `TayOs.Provider.Google`.

#### Module and provider ownership

Owners contribute their behavior; shared code doesn't name modules or providers. Shared code is the
platform services (`TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`), `TayOs.Plugins`, Core's shared models, the
host, and the modules that combine other modules' output (`TayOs.Agents`, `TayOs.Today`). The project
references already keep it from calling a module; this rule keeps it from knowing about one.

When shared code needs module- or vendor-specific behavior, add an extension point to `TayOs.Plugins`,
such as a registration option, a keyed service or a contributor interface, and have the owner register its
behavior in its own `Add<Area>()`. Module data travels in named result sections and typed payloads, not in
new properties on shared types. Vendor knowledge stays in the vendor's provider, behind account features.
Adding or removing a module or provider then changes only that project and its `Add<Area>()` call.

Warning signs in shared code:

- A `switch`, `if` chain or list that names specific modules, providers, vendors, job kinds, tool IDs or pane IDs.
- Decoding another module's results or payloads, or a property on a shared type that only one module fills.
- Another area's labels, help text or prompt wording.
- Provider IDs such as `"graph"` or `"google"` outside their providers.

Good examples:

- Account features: Google's account link binds Gmail's implementations of the Mail
  feature contracts, so Mail asks the connected account for `IInboxChangesFeature` without knowing the
  vendor. See [connected accounts and features](connected-accounts-and-providers.md#connected-accounts-and-features).
- Retention: `DatabaseRetention` runs every registered `IRetentionPolicy` once an hour, including the platform's job-history policy. It implements `IScheduledWork`, so one sweep can run without the hosted loop.
  Mail registers its own policy instead of Data deleting Mail rows.
- Today controls: each pane descriptor returns its own `IPaneView.TodayControls`, and Today composes them
  without referencing other panes.
- Agent tools: a module calls `AddAgentTool` in its `Add<Area>()` and Agents discovers the keyed
  `AgentToolRegistration`. See [agent tools](modules-and-jobs.md#agent-tools).

`ProviderBoundaryTests.SharedCodeDoesNotNameModulesOrVendors` enforces the rule as a ratchet. It reads
signatures and resolved IL in `TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`, `TayOs.Plugins`,
the host's `TayOs.Services` types, `TayOs.Agents` and
`TayOs.Today`. It reports each use of another module's Core namespaces and types, each inlined copy of a
module's Core constant, and the literals `"graph"` and `"google"`, with the source type and member and the
target. The module areas are listed in `ModuleAreas`.

Today's violations are listed in `KnownOwnershipViolations`, one `#<issue> <source type> -> <target type, constant or literal>`
line each, grouped by the sub-issue of [#502](https://github.com/twsouthwick/taylor-os/issues/502) that removes them. The PR that delivers each of those issues
removes its own lines: the test fails when a listed violation no longer occurs, as well as on a new one.
Don't add lines for new code; add an extension point that the owning module registers instead.

### Application workflows

`os-web` composes the platform services (`TayOs.Data`, `TayOs.Data.Postgres`, `TayOs.Jobs`, `TayOs.AI`), `TayOs.Panes`, the providers and the modules (`TayOs.Mail`, `TayOs.Calendar`, `TayOs.News`, `TayOs.Tasks`, `TayOs.Weather`, `TayOs.Traffic`, `TayOs.Mountains`, `TayOs.Photos`, `TayOs.Today`, `TayOs.Agents`).
Implementations point inward to `TayOs.Core` and `TayOs.Plugins`, with the PostgreSQL provider also pointing to `TayOs.Data`.
The Aspire AppHost owns runtime resources and supplies their configuration to `os-web`.

Under `os-web/Services`, keep sign-in, owner/session and OAuth checks and the other host concerns
listed in [assembly layering](#assembly-layering). Keep provider API code behind the account features. Keep the
platform's stores, queue leases, retention and encrypted persistence in Data, and each module's use cases,
prompts, stores and jobs in the module. For example, the Messages digest job in `TayOs.Mail` reads
the current user's threads, asks the tool-free `IChatClient` registered by `TayOs.AI`, validates the reply and saves
the digest under the job's lease. Only shared contracts cross layers.

Modules and host features use AI only through `Microsoft.Extensions.AI`'s `IChatClient` and
`IEmbeddingGenerator<string, Embedding<float>>`, and wrap a structured call in `AiJobReplies.RunAsync`
from `TayOs.Plugins` so failures map to job states as before. `TayOs.AI` keeps `IAgentFactory`
internal: it's the Copilot SDK seam that `CopilotChatClient` and the session journal decorate, not a
consumer contract. Agent runs pass their per-run tools, instructions, response schema and the pre-dispatch
recheck through `ChatOptions`.

`TayOs.AI`'s owner link creates each user's Copilot chat client and Copilot session journal. Read the client
from the user's `IChatClient` feature and the journal with `user.CopilotSessions`, whose contracts live in Core.
The client closes with the user. Until each module takes its user, the shared `IChatClient` and
`ICopilotSessionReader` registrations forward to the scope's user; they bind no owner themselves, and the
embedding generator stays owner-agnostic.

### Service registration

[`Program.cs`](../../src/os-web/Program.cs) only composes the host: `AddServiceDefaults()`,
`AddDashboard()`, `AddConnectedAccounts()`, `builder.TayOs.AddPlatform().AddPostgres()`, the providers, then
the modules (`AddNews().AddCalendar().AddMail().AddWeather().AddToday().AddAgents()`), followed by `UseDashboard()` and `MapDashboard()`. Each `Add…` lives with the class
it registers, as a C# extension block in that class's file:

- Extend the narrowest builder the registration needs: `IServiceCollection` when it only adds
  services, `IHostApplicationBuilder` or `WebApplicationBuilder` when it reads configuration or
  the environment, and `ITayOsBuilder` for features that use the plugin APIs. Middleware and
  endpoints use `IApplicationBuilder`, `IEndpointRouteBuilder` or `WebApplication`.
- Use a separate `<Area>Registration.cs` only when the registration spans several classes and none
  of them owns it, as `DashboardRegistration` and `PlatformRegistration` do.
- Register dependencies with `TryAdd…` and `TryAddEnumerable`, so an `Add…` can be called in any
  order or more than once. If it calls framework methods that aren't safe to repeat, return early
  when its own registration is already present. `HostRegistrationTests` checks the composites.
- Bind and validate options in the area's `Add…`, and log startup notices from the component,
  not from `Program.cs`. An `Add…` returns its builder, never a value for the caller to act on.
- Don't add registrations, options binding or log calls to `Program.cs`.

When a registration depends on what plugins add, use the `ITayOsBuilder` hooks that run for
items added both before and after the call. `AddConnectedAccounts()` uses
`ConfigureAccountProviders()` and `ConfigureProviderHttpClients()` to enable each provider's OAuth
scheme and HTTP policy, so the providers can be registered in any order. It reads the account
settings (`TAYOS_CONNECTED_ACCOUNTS_ORIGIN`, `GRAPH_*`, `GOOGLE_*`) from the host configuration, once
per key, so the OAuth schemes and the Accounts section always agree. Tests supply them with in-memory
configuration rather than environment variables. The database migrator
inserts itself ahead of every hosted service, wherever it's registered.
