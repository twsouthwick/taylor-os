# Dashboard

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Dashboard panes

The shell remembers the browser's compact pane list preference. On narrow screens, one sticky bar
holds the active-pane picker and a compact job-status link. The dashboard H1 stays available to
assistive technology and receives navigation focus, while the pane supplies the visible content
heading. The pane that supplies the work queue sets `ShowsWorkQueue` on its descriptor to make
the shell's job status a link.
For transient action feedback, inject the circuit-scoped
`PaneNotifications` service and call `ShowAsync` with a `PaneNotification`. A notification can
include one `NotificationAction` targeting a `PaneDestination`. Toasts are docked below the
workspace scrollport so they don't cover pane controls. Keep loading, empty and persistent
error states in the pane rather than publishing them as toasts.

1. Put the controller, descriptor, and any pane-specific renderers, styles or input contracts in `src/TayOs.Panes/<Pane>/` under `TayOs.Components.Panes.<Pane>`. Inherit `ControlPane` for the controller and `ControlPaneView<YourController>, IPaneView` for the descriptor with its stable ID, title and icon. Put inputs used by multiple panes in the shared `TayOs.Components.Panes` namespace, like [`ICalendarPaneSource`](../../src/TayOs.Panes/ICalendarPaneSource.cs), rather than referencing another pane's namespace. Pane styles use the [design and palette tokens](#dashboard-themes) only: no literal radii, shadows, font stacks, control heights or focus and hover treatments.
2. Register `.AddPaneView<YourPaneView>()` in `AddPaneViews` in host [`PaneViewExtensions.cs`](../../src/os-web/Components/Panes/PaneViewExtensions.cs). Registration order controls navigation order within each group. Descriptors in `PaneGroup.Manage` appear below the divider in dashboard navigation. Descriptors with the same `TabGroup` within a pane group share one navigation entry and an in-pane switcher. If the pane needs services or feature gating, put both in `Add<Pane>PaneInputs()` in `src/os-web/Components/Panes/<Pane>/<Pane>PaneInputs.cs` and register the descriptor from there. The host composes panes after module registration. Descriptors supply metadata and typed `Content`, implemented by `ControlPaneView<TPane>`; they don't register services. Use current-user inputs, queue jobs through Core's `IAgentOrchestratorService`, and register host-owned handlers and hosted services in `os-web`.
3. Add bUnit tests with fake inputs in `tests/TayOs.Panes.Tests/<Pane>/`. Add the new namespace segment to the `Panes` set and the descriptor/component pair to the colocation theory in [`PaneNamespaceBoundaryTests`](../../tests/TayOs.Panes.Tests/PaneNamespaceBoundaryTests.cs). Update the host's [`PaneViewRegistrationTests`](../../tests/os-web.Tests/PaneViewRegistrationTests.cs) for the new tab and its position. No route, `Home.razor`, project, solution, or container changes are needed just to add a pane.

### Connections, Pages, Settings and visibility

**Connections** (`/connections`) and **Pages** (`/pages`) are their own dashboard destinations, listed after
**Agents** and **Queue** and before **Settings** in the `PaneGroup.Manage` part of navigation. `ConnectionsPaneView`
renders `ConnectionsTab`, and `PagesPaneView` renders `CustomPagesSettingsTab`; each is an ordinary `IPaneView`.

**Settings** (`/settings`) has compact Account, Appearance and About sections that stack on small screens.
Account shows the signed-in Taylor OS profile and **Sign out**. About shows a short deployed Git revision
and can copy the full SHA when a valid revision is available. Settings does not list connected accounts or custom pages.

Theme, Design and Display time zone follow the signed-in profile across browsers and devices. **System**
follows each device's own light or dark setting. **Use device time zone** is the default; choosing a named
zone changes displayed dates and times in Today and Calendar, without changing event data, jobs or schedules.
The Today Paper (including its embedded edition) keeps its edition time zone.

Links saved before Connections and Pages had their own destinations still open them, including detail selections
and query strings: `/settings/connections/...` opens the same Connections destination, `/settings/pages` opens
the Pages list, and the old `/manage` landing opens the Connections list. Each pane declares those earlier paths as its own
typed detail routes with `PaneDetailRoute.AtSegment`. A route at another pane's segment only matches incoming links;
`PaneRoutes.Href` always generates the pane's own path, so new links and OAuth redirects use `/connections` and
`/pages`, and a saved `returnTo` from an earlier path is rewritten to the new one.

Register a module's setup section with `AddSettingsSection<TSection>()` from the owning
`Add<Pane>PaneInputs()` extension. Derive its descriptor from `SettingsSectionView<TControl>`
and its controller from `ControlPane`, just like a reader.

Accounts, followed feeds, saved weather places and traffic cameras live in **Connections**
(`/connections`). A section that hosts an owner's connection controls sets
`ISettingsSection.ConnectionGroup` to its `IConnectionGroup.Id`:
it gets no route of its own, but still contributes `ConfiguredWhen`, `SetupActions` and
onboarding. Connections lists **Needs attention** first, then each registered `IConnectionGroup` in
registration order with its count, rows and **+ Add** action. The primary **+ Add connection** opens a chooser
using each addable group's `AddAction.Title` and `AddDescription`. Only account setup asks which vendor to use.
On a successful add from the chooser, the owner control reports the saved item's ID and confirmation so
Connections can select the item. An OPML file import that adds several feeds instead returns to the Connections
list with the import summary and no selection. With nothing connected it explains that each kind
is optional and offers every add action. The selected row, attention item, group settings or add flow shows in
the pane's detail: beside the list on a wide pane, or as a sheet over it on a narrow one, using the group's
`Presentation(selection)` (`TallSheet` for longer tasks such as Change access or renaming a place). On a wide
pane the list stays beside the selection, and the Connections navigation entry returns to the list.

Each selection has a typed route generated by `PaneRoutes.Href`: `/connections/add` (chooser), `/connections/{group}` (group
settings), `/connections/{group}/{item}` and `/connections/{group}/add`. Use the
`ConnectionRoutes` destinations (`List`, `Chooser`, `Group`, `Item`, `Service`, `Add`) or an owner's own typed helper, such as
`AccountSetupLinks`, rather than a hard-coded path. Item IDs use `PaneRouteParameter.Text`, so an item named
`add` is encoded and never collides with the add route. `ConnectionRoutes.Href` works where no
`PaneRoutes` is injected, such as onboarding cards.

Services open in the same detail surface as saved connections. Configured services with
`IntegrationProvider.RequiresSetup` have an **On/Off** switch; providers can also supply feature
switches or **Resume** actions. NOAA radar and alerts are optional services under **Weather places**,
AI services are under **AI and assistance**, and traffic sources are under **Traffic cameras**. A service
that needs server configuration explains why it isn't available instead of showing a switch.
An AI service that has never been enabled shows only as **Off** under **AI and assistance**.
A previously enabled service that is now off appears in **Needs attention** only while an active
feature, such as a daily edition schedule, depends on it.

`IPaneView.Visibility` defaults to `PaneVisibility.Always`. For a source-dependent reader, declare
`PaneVisibility.WhenUserHas<T>()` or `WhenUserHas<THost, TFeature>()` and supply the existing
owner-scoped refresh accessor when the entries can be invalidated or load lazily. The requirement
checks feature presence, not results from a provider or counts from a pane's read model. The dashboard
rechecks on `ITayOsUser.ChangeToken` and leaves unreadable panes visible. A user link can call
`IUserFeatureContext.Watch(topic)` for the owner topic that invalidates its entries.
`PaneVisibility.UntilUserHas(requirement)` does the reverse: it hides the pane once the requirement holds,
and an unreadable requirement keeps the owner's last known state.

Today is selected at `/` only when a registered `ITodaySourceRequirement` confirms a useful source.
Those requirements also unlock Newspaper by default. A module whose content is useful only on Today
can set `SuppliesNewspaper` to `false`; saved ski resorts do this. Today's Paper shortcut is hidden
while Newspaper is hidden.
If none does, including when a read fails, `/` opens the pane that declares `IPaneView.IsSetupLanding`
(Get started). Get started is available only while no setup section's `ConfiguredWhen` reports a saved
source, so a module whose section declares its saved sources hides it without shared code naming the module.
Enabling a provider or changing a preference doesn't count, and a source that needs repair or is paused still
does. Once Get started is hidden, `/` and its own path (including setup return links) open Today when it's
confirmed, or Get started's `SetupDestination` (Connections) otherwise. If Get started is open when the first source
is saved, the dashboard leaves it the same way; any other open pane stays put. Removing the last source brings
it back.
Global links back to the dashboard use the root path rather than a specific pane URL. The dashboard
doesn't render the active pane until the owner's first visibility read finishes.

A destination without a natural source feature gets a marker from its owning module. Derive a
`UserPresenceLink<TMarker>` (`TayOs.Plugins`) that names the owner topics and an owner-scoped
`HasAsync` query, and register it with `AddUserPresence<TMarker, TLink>()` from the module's `Add<Area>()`.
Binding only watches the topics; the marker is read on the first `user.ReadPresenceAsync<TMarker>(ct)`
and again after a topic changes, and a failed read keeps the previous marker. Queue uses `OwnerJobs`
(Jobs), and Traffic and its cameras section `OwnerTrafficCameras` (Traffic). Agents is visible when the owner has
agent sessions (`OwnerCopilotSessions`, from AI), or run management is available and the owner has agent work
(`OwnerAgentWork`, from Agents) or a configured setup section. A configured source lets the owner start a first agent.

At a hidden pane's route, the shell shows a labeled unavailable state. It links to the pane's
`IPaneView.SetupDestination`, or to Get started when the pane has none, and back to the default pane
only while that pane is visible. While Get started is hidden, a pane without its own setup destination links
to Connections instead, or only back to the default pane when that's confirmed.

A section's `ConfiguredWhen` uses the same `UserFeatureRequirement` type and `SetupActions`
contributes the commands shown on Today. An unreadable requirement is not evidence that an
owner has no sources. Use `UserFeatureRequirement.Never` for sections that don't configure a source.
The module's user link should watch the owner topic its saved sources publish, so Get started and Today
recheck when the first one is saved or the last one removed.

To contribute to Get started, implement `IOnboardingSource` on the owning setup section. Return
the existing setup and recovery destinations, any providers that still need **Set up** to use them,
and a count from saved state. Provider metadata can advertise setup capabilities without opening
a connection. The landing owns the presentation and does not fetch content or grant account access.

### Registering controls

- Override `DescribeControls()` on the controller. Return application-authored `PaneControl` records with pane-unique, stable IDs, a `PaneRegion`, and typed data. `DashboardShell` mounts the registered controller for either a dashboard tab or a Settings view; `PaneControlShell` renders its definitions without feature-specific branches or a whole-pane `RenderFragment`. Within each region it uses `Order`, breaking ties by declaration order. Use `Visible` to omit a control. Stable IDs preserve mounted control state on data refresh; changing owner remounts the pane.
- Use `PaneTextControl` for text and live status, `PaneStateControl` for loading, empty, notice and error states, `PaneButtonControl` for commands and `PaneListControl` for card lists with status and actions. For behavior those don't cover, use `PaneControl.For<YourRenderer, YourModel>(id, region, model)` and inherit `PaneControlComponent<YourModel>`. Keep that renderer scoped to one control, not the pane's layout. `PaneControl.For<YourRenderer>(id, region)` is for self-contained controls with their own scoped inputs.
- Use `PaneButton.Kind` to express intent, not a feature-specific CSS class. Command and list action groups put `Primary` first (use one task or a related group), keep declaration order among refresh and secondary actions, and put destructive actions last. Keep `Refresh` beside the title of the data it updates: use `PaneListControl.HeaderActions` or a scoped card's `HeaderActions`, and give it a name that identifies the source. Set `Busy` and announce progress in the same view. Put item actions in `PaneListRow.Actions` or the selected item's detail, not the command bar. A `Destructive` style is not confirmation: open the existing review, or use `PaneActionConfirmation` keyed to the subject. Keep grants, approval checks and HTTP antiforgery in their existing handlers and forms.
- On phones or coarse pointers, shared actions and disclosures use at least 44×44 CSS px. Verify narrow wrapping, keyboard focus and larger text when adding custom controls. Use visible text when icons are ambiguous, an explicit accessible name for icon-only controls, and announce loading or failure without hiding the recovery action.
- For a list with a selected-item `Detail`, call `ShowDetail()` from the handler for an explicit selection. On a narrow pane the detail then replaces the list, takes focus and shows a back button (`DetailBackLabel`, "Back to list" by default) that restores the list's scroll, the focused or selected row and the controller's filters; wide panes keep both columns and focus stays put. Override `RailSummary` to name the current view or filter on the narrow rail toggle. Don't call `ShowDetail()` for automatic or data-driven selection, and don't branch on pane IDs; Queue is the reference.
- To keep the list in view on narrow panes, override `DetailPresentation` to return `PaneDetailPresentation.Sheet`, or `TallSheet` for long tasks such as forms, credentials and folder trees. `ShowDetail()` then raises the detail as a bottom sheet over the list: a modal dialog titled by `DetailLabel`, with a Close button. Close, Escape and a tap outside invoke `DetailBack`, and focus returns to the row that opened it. `CloseDetail()`, for example when browser Back removes the selection from the URL, and a selection that goes away also close the sheet. Wide panes keep list and detail side by side. The default, `Replace`, keeps the behavior above.
- Use `Handle` for typed callbacks or `Bind(input, handler)` for a button with a typed input. Keep handlers and state in the controller or self-contained control, use the existing scoped inputs and approval paths, and pass the controller's `Lifetime` (or a shorter, linked token) to pending operations. Actions do not select an owner. To open another pane, use the cascaded `PaneNavigation` callback with a `PaneDestination`.

Each pane's canonical URL is `/{RouteSegment}` (`Id` by default). Today is the default at `/`,
and its links use `/today`. Declare detail paths in `IPaneView.DetailRoutes`, relative to the pane
segment, and bind each placeholder with a typed `PaneRouteParameter`. For example,
[`TasksPaneView`](../../src/TayOs.Panes/Workstreams/TasksPaneView.cs) binds `jobs/{jobId}` to a GUID in
`PaneDestination.ItemId`, [`WeatherPaneView`](../../src/TayOs.Panes/Weather/WeatherPaneView.cs) binds
`places/{placeId}` to a saved place's canonical numeric ID, and
[`AgentsPaneView`](../../src/TayOs.Panes/Agents/AgentsPaneView.cs) binds `runs/{runId}` to a
run's GUID.
Bind provider IDs that can contain `/`, `+` or `=` as an opaque key:
[`MailPaneView`](../../src/TayOs.Panes/Mail/MailPaneView.cs) binds
`accounts/{accountAlias}/messages/{messageKey}`, where the key is the message ID as unpadded base64url
and only the canonical key matches. Bind free text such as an account alias with `PaneRouteParameter.Text`: a
route-safe value (letters, digits, `-`, `_` and `~`, not starting with `~`) stays readable, and any other value, such as
the test provider's `sample:test-provider`, is written as `~` and its unpadded base64url, so every alias has one path.
Mail also binds its Analysis tab as a `{tab}` parameter that accepts only
`analysis`, both alone and in front of the message route, and binds Briefing as `analysis/{view}`, with an optional
`accounts/{accountAlias}`, so a tab, its briefing and a triage message link each have one path. A destination without an `ItemId`, such as a view or section,
links to the pane's own path. Use `PaneNavigation.Navigate` for interactive selection or
`PaneRoutes.Href` for an app-relative anchor; don't build detail URLs by concatenation or use
query parameters for selection. Route shapes may not overlap each other or host endpoints.
Resolve selections independently of filters and list pages through the pane's owner-scoped read
inputs. Treat a missing or inaccessible item identically, cancel obsolete reads, and never run
actions from a route.

Weather and News register their management sections separately from their reader visibility.
Their search, place editing, subscription, credential, publisher and OPML controls stay in
Connections even when their readers have no source and are absent from the rail.

  ```csharp
  protected override IEnumerable<PaneControl> DescribeControls()
  {
      yield return new PaneButtonControl("refresh", PaneRegion.CommandActions,
          new("Refresh sources", Handle(RefreshAsync)) { Kind = PaneActionKind.Refresh });
      yield return new PaneTextControl("status", PaneRegion.Main, Status);
  }
  ```

- Queue puts its counted filters, virtualized job list and selected job detail in the shell's `Rail`, `Main` and `Detail` regions. Accounts puts its connect forms in `CommandActions`, connection outcomes in `Intro`, and its account cards and permission disclosure in `Main`. Each account card puts per-account settings, such as Change access and Calendars, in an `AccountCardSection`: a collapsed-by-default section with a summary header whose open state is remembered per account and section, and which opens itself when its `Attention` flag turns on. Keep HTTP forms in narrow renderers that use the existing antiforgery token and server endpoint; don't replace them with interactive callbacks.
- Calendar puts loading and errors in `Primary` and its schedule with calendar drawer in `Main`. Messages puts view selection in `Rail`, progress and notices in `Top`, its virtualized conversation or digest content in `Main`, and the selected conversation in `Detail`. The controllers own draft and selection state; leaf renderers dispatch typed callbacks.
- News puts view and feed filters in `Rail`, stories or the grouped digest in `Main`, and the selected story in `Detail`. When every story from a source is a feed excerpt, the story list says so once for that source instead of on each row; the story detail still explains it. Refresh digest belongs to the grouped digest, whose state reloads on each visit. News sources Settings owns the separate subscription selection, forms, publishers, and Refresh feeds. Messages similarly puts digest refresh in its Digest view, not over the conversation list.
- Agents, under Manage, puts **Activity**, **My agents** and **Schedules** in `CommandInfo`, and the selected section's view switch in `Intro`. Activity, the default section, combines loaded runs and agent sessions into one newest-first list in `Main`, each labeled **Run** or **Session**. Its `Intro` holds the **Needs attention** (failed or reconnect-required runs and failed sessions), **Runs in progress** and **Live sessions** tiles, which apply a clearable filter, and the **All activity / Runs / Sessions** filter when both kinds are available; both use `aria-pressed`. **Show older runs** appends the next page of runs. Each source's loading and failure notices go in `Top`, so one failing source doesn't hide the other. Filters and the selection live in the controller, so they survive reloads and returning from a narrow detail. A run link or `sessions/{sessionId}` opens Activity with that item selected, while the legacy bare `runs` and `sessions` sections apply the matching filter. Queued, busy and outcome notices go in `Top`, management controls in `Main`, and the selected run or session in `Detail`. The session detail control is keyed by session, streams output and shows the JSON viewer for tool data and for JSON in prompts and replies. Switching sections keeps loaded management data, drafts and pending actions in the controller; it loads each management view when first opened.
- **My agents** lists private definitions and read-only built-ins together in `Main`, with a separate typed control for the selected built-in's actions and run sources. A removed built-in is hidden from the list, not from **New agent → Start from a template**, which can restore it or open a private copy.
- **My agents → New agent** and **Edit** open `AgentEditor` inside the My agents control, with stacked rows: **Instructions** (name, what the agent should do and the card-output choice), then **Tools & sources**. Owners add a tool from a picker of tools not yet added, choose the exact source it may read (or a plugin source key), optionally require that source, and remove it; uninstalled tools and unavailable saved sources stay visible with a way to remove them. A live summary counts selected sources and says saving doesn't start a run. The controller validates the draft before saving with `AgentEditorValidation` (required name and instructions, a source for each required tool and the existing length limits); errors are announced and focus moves to the first invalid field, and `IPrivateAgents.SaveAsync` still validates on the server. Adding a tool focuses its source; removing one focuses the picker.
- The private agent editor's **Review** section queues a definition review through `IPrivateAgents.ReviewAsync` once the owner approves sending the draft's text, and reads its `WorkItemProgress` and proposals with `ReadReviewAsync` when the Jobs topic changes. The controller keeps the review with the draft, marks it outdated when the draft changed apart from accepted proposals, and shows each proposal as a word diff. Accepting a proposal replaces only that field in the unsaved draft; a proposal whose field changed since the review can only be dismissed. The selected built-in or private agent also gets an `AgentTree` control in `Main`, the shared renderer for an agent and its pinned subagents. `AgentTrees` builds its nodes from the catalog: each shows the title, private or built-in, the pinned revision or version, its source labels and a status of current, update available or needs review. Needs review passes up through every parent to the root, while update available shows only on the pin with a newer revision. Nodes that need attention explain why, and a pinned node links to the editor of the private agent that holds its pin, which is its direct parent. The tree is a `role="tree"` with keyboard navigation (arrow keys, Home, End, Enter and Space), keeps only collapsed and focused nodes as view state, and uses design tokens only. Wide layouts indent subagents with connecting lines; below 30rem it drops the indents and labels each subagent with its level below the root and its parent.
- A selected run uses the same `AgentTree` renderer in `Detail`, but builds it from the run's pinned definition rather than the current catalog. The existing owner `Jobs` change subscription refreshes the detail, using the orchestrator's attempt-scoped `WorkItemProgress` for call status, timing and source counts. The tree highlights and politely announces the working node. Successful final results supply the selected node's tool-call counts, source labels and capped plain-text excerpts from `AgentRunSteps`; failures show the run's safe error without publishing unpublished source details or excerpts. A run link restores the selection using only the run ID and, for a subagent, its ordinal in the pinned tree (`/agents/runs/{runId}/nodes/{nodeId}`).
- The private agent editor's **Subagents** section pins a private revision or a built-in version and fingerprint. Choose a short function name and describe when to delegate to it. Built-in pins have their own source selections; private pins use the pinned revision's sources. Reorder or remove pins before saving, and use the draft tree to check the result. **Open editor** in the draft tree goes straight to another agent's editor when the draft has no unsaved changes; otherwise it asks before discarding them, and **Keep editing** keeps the draft. Save errors appear beside the pin responsible for them. **Update** changes the draft pin to a newer private revision or a newer numeric built-in version (such as `v2` or `2.1`); saving creates a new parent revision. Replace a missing or changed version explicitly. When updating or replacing a built-in with another version of the same agent, compatible source choices carry over, but newly required sources must be selected. A pin that needs review blocks runs and schedules. Run and schedule approvals group sources by agent, including agents with no sources; the archive confirmation lists affected private agents and warns that their schedules pause.
- Mail puts Inbox filters in `CommandInfo`, folders and mailbox commands in `Rail`, notices in `Top`, and the open view in `Main`. The Inbox list is keyed by folder and refreshes its visible rows without remounting on a data reload. Its selected message is shown in `Detail` only while browsing folders. Cleanup renders a separate control per mailbox; cleanup and briefing still require explicit approval through the existing owner-scoped job handlers.
- Tasks groups saved task lists and refresh actions by connected account in `Rail`, shows the selected list in `Main`, and renders task notes as plain text in `Detail`. The list heading is the only place that names the account and list. Each row is the task title, which opens its notes, and one status or due line such as "Overdue · Dec 20"; Edit, Complete and Reopen live in the notes detail. It reloads from the Tasks change topic; refresh-job progress updates account status without re-reading snapshots.
- Tasks contributes a read-only `TasksTodayCard` to Today's `Side` region. It lists up to eight incomplete tasks that are overdue or due today in the device time zone, overdue first, grouped under one label per account and list, with each account's stale, unavailable or reconnect state. It says nothing is due only when every source is fresh. Tasks and lists open the Tasks tab through a `PaneDestination` (list ID in `Section`, account alias in `Account`, task ID in `ItemId`), which the Tasks tab applies once.
- Today's [Now / Next control](../../src/TayOs.Panes/Today/TodayNowNextItem.razor) shows today's agenda, the current or next event, and the next free block in the device time zone. It links to Needs you and opens Calendar for later days.
- To contribute a control to Today, return it from the descriptor's `IPaneView.TodayControls`, for example `PaneControl.For<YourCard>("your-card", PaneRegion.Side)`. Contributions with equal `Order` follow pane registration order and then declaration order. In the default layout, `Top` fills the first row. The second row puts `Primary` followed by `Side` in the first column and `Main` in the second. Today doesn't reference other pane namespaces.
- Today's **Jobs need attention** lists failed and reconnect-required jobs, hides a failure that a later run of the same `RepeatScope` superseded and offers **Retry** for replay-safe jobs. Each job opens in Queue (**View job**) unless its owner names a better place: implement `IWorkItemViewSource` and register it with `builder.TayOs.AddWorkItemViews<T>()` from `TayOs.Plugins`. The platform sets the first view a source returns as `WorkItemProgress.View`, a `WorkItemView` with the action label, pane name and destination. Agents registers one for every agent run kind, so **View run** opens the run in Agents → Activity. Today never names the owner.
- Page blocks are the shared contract for Today and Newspaper ([#815](https://github.com/twsouthwick/taylor-os/issues/815)). A module contributes a dashboard-sized block by implementing Core's `IPageBlock` (a stable `PageBlockInfo` ID and picker title, refresh topics, fallback text and `GetCardAsync(user, ct)`, which builds the card from the handed user's stores and features) and registering it with `AddPageBlock<TBlock>()` from its `Add<Area>()`. The scoped `PageBlockCatalog` lists each pane's typed blocks and `TodayControls`, then `IPageBlock` registrations, then `ITodayCardContributor` cards by `Order`. It skips missing, invalid or duplicate IDs. Layout code resolves entries through the catalog and never names a module, provider or block.
- Today uses `PageLayoutControl` for both the default and saved layouts: equal-width columns at wide widths and a stack at narrow widths in row, column, then block order. It omits unavailable blocks without altering the arrangement. Today's command bar, setup, notices and recovery aren't part of the layout.
- A page layout pane (`PageLayoutPane`, keyed by its `PageId`) gets its editor from `DescribeLayoutEditing(typedBlocks)`. That returns the command bar's Edit layout command (Save, Cancel and Reset while editing) and, during editing, the `PageLayoutEditor` control, which the page shows instead of its blocks. The controller owns the draft. Editing starts from the saved layout, or from `DefaultLayout` for an uncustomized page. Save stores the draft and switches the page to the shared grid. Reset asks for confirmation, then deletes the saved layout, restoring the default presentation. Cancel discards the draft. `PageLayoutEdits` applies every change and keeps the layout rules: at most 24 rows, one to three columns per row, and each block once. Blocks appear as titled tiles with Up, Down, Left and Right buttons. Up and Down cross a row edge into the same column, clamped to that row's columns. Each column's picker offers every unplaced catalog block and marks unavailable ones. An unavailable or unknown placed block shows as an "Unavailable" placeholder with only Remove. Every change is announced in a status region, and focus moves to the moved item, or to its nearest neighbour after a removal, through the element's `data-focus-key`. There's no drag-and-drop.
- Newspaper (`NewspaperTab`, page ID `newspaper`) is the second starter template in the Today pane folder, with its own saved layout. Like `TodayTab`, it inherits `TodayPagePane`, so every Today block can be placed on it. It follows source-based visibility, excluding Today-only sources. It always renders through the shared grid; its default is the read-only `today-paper-edition` block, which shows the current edition (the same-day curated edition, otherwise the one built from saved sources) and links to `/today/paper`, where curation, scheduling and US Legal print stay. Today can place that block too. A page reads the edition only while its layout places the block or it's being edited. Newspaper's editorial look uses the `--font-editorial` design token, which each style in `designs.css` sets to a local serif stack.
- `user.PageLayouts` (`IUserPageLayouts`) stores one owner's layout per page ID in the platform `page_layouts` table: rows of one to three equal-width columns holding block IDs, with each block placed at most once. A page without a saved layout, or with one that can't be read, gets null and shows its own default. Saving the stored layout again or resetting a page with nothing saved does nothing. Otherwise the store publishes `IUserPageLayouts.Changed(pageId)` after the commit, so pages reload independently. Saved IDs aren't checked against the catalog, so a block that's unavailable keeps its placement.
- `user.Pages` (`IUserPages`) lists the owner's custom pages in saved order, including hidden pages. `custom_pages` stores metadata; the layout stays in `page_layouts`, keyed by the same owner and page ID. Create, remove and reorder serialize under the owner lock, with a 20-page cap and at least one visible page once the owner creates a page. Watch `user.Changes.Watch(IUserPages.Changed)` for committed custom page or layout changes. `PageIcons` and `PageLayoutStyles` supply the allowed IDs. Pass the catalog style to `PageLayoutControl` to apply its `page-style-*` class: Grid uses equal-width columns, Newspaper adds editorial type and column rules, Dashboard tightens spacing, and Focus stacks columns. These are built-in CSS rules using design tokens, not owner-authored CSS.
- TayOs.Data's public `AddUserPages()` binds `user.Design`, the display preferences, `user.PageLayouts` and `user.Pages`. Their rules (validation, templates, starters, the page cap, order, visibility and change notices) run over two Core store contracts: `IUserPageStore` for pages and layouts and `IDashboardPreferenceStore` for dashboard preferences. The database stores are `TryAdd` defaults; register `InMemoryUserPageStore` or `InMemoryDashboardPreferenceStore` from `TayOs.Testing.Fakes` before `AddUserPages()` to test the rules without PostgreSQL.
- Custom pages appear in navigation through `CustomPagePaneView`, a route-only pane in the Today folder at `/p/{id}` that also implements `IPaneEntrySource`. `PaneViewManager.ReadVisibilityAsync` collects each source's `PaneEntry` list into the visibility snapshot, keeping a source's previous entries after a transient read failure. `Compose` puts entry tabs before the registered panes, so pages come first in the owner's order, followed by module panes in registration order. A hidden page (`InNavigation = false`) leaves navigation but stays reachable at its route. The root path opens the snapshot's `Landing`, the first visible page, and falls back to the default pane when the owner has none; `Home` re-reads entries when `PaneViewManager.Watch(user)` fires for a source's `EntriesChanged` topic. Every page renders through `CustomPageTab`, a `TodayPagePane`, with the page's title and layout style. Panes that set `KeysContentByItem` get a fresh controller per item. Custom pages never hide: a page with nothing available shows an empty state whose Edit action opens the layout editor, and an unknown ID shows that the page doesn't exist. A control component that can render nothing after loading, such as Weather's Today card without a saved place, overrides `PaneControlComponent.RendersNothing`. It reports through the `PageBlockPresence` the layout cascades to each placed block, so the page counts that block as unavailable. The empty page keeps its blocks mounted but hidden, so a block that returns replaces the empty state.
- Pages (`PagesPaneView` and `CustomPagesSettingsTab`, in the Today folder beside the page renderer) is a list-and-detail screen like Connections, and the route holds the selection: `/pages` is the list, `/pages/{pageId}` selects a page and `/pages/new` opens the new page form. On a narrow pane the detail replaces the list, with Back to pages. The list (`CustomPagesList`) shows each page's icon and title, in nav order including hidden ones, with a Landing page or Hidden badge only when relevant, the count ("3 of 20") and New page, which is unavailable at the 20-page cap with the reason. Each row keeps compact Move up and Move down buttons; after a move, focus returns to the moved row. The selected page's detail has Open page, its template origin, the title, icon and style form with Save, a Show in menu switch, and a separate Reset or delete area with Reset to default (only for a template's page) and Delete. Their confirmations appear in that area, and cancelling leaves the detail and its draft unchanged. New page starts blank or from a registered template (Start from), with a title, an icon from `PageIcons` (a grid of glyph tiles, each named in its label and tooltip) and a style from `PageLayoutStyles`; choosing a template fills in its title, icon and style, and creating the page selects it and offers Open page. Writes call `user.Pages`. The store enforces the 20-page cap, valid details and at least one visible page, and the detail disables the switch and Delete on the last visible page with that explanation. The landing page is always the first visible page, so deleting it promotes the next one, and Pages returns to the list. Blocks are edited on the page itself.
- Page templates are code-defined starting points. Core's `PageTemplate` has a stable ID (also a valid page ID), title, icon, style, optional `Layout` and `IsStarter`; owners register one with `AddPageTemplate(template)` from `TayOs.Plugins`, and `user.Pages.Templates` lists them in registration order. Shared code never names a template. A pane that renders a template's pages implements `IPageTemplateView`; `CustomPagePaneView` gives such a page's `PaneEntry` the view's `Content` and sets `RequiresPane`, so the page renders through that controller and leaves navigation while the view is hidden for the owner. Today and Newspaper are the starter templates: `TodayPaneView` and `NewspaperPaneView` are route-only template views, and the host registers their templates in `AddPaneInputLinks`. On an owner's first use, `UserPages` copies every starter in ahead of the owner's pages under the owner lock, using the template ID as the page ID and not counting them against the 20-page cap (they replace panes the owner already had), and records the owner in `custom_page_seeds` so a deleted starter doesn't come back; later templates appear only in the New page picker. Because a starter page's ID is the template's, a Today or Newspaper layout saved under #815 in `page_layouts` becomes that page's layout without copying. A page made from a template keeps no layout row until it's edited, so it shows the template's default layout. Creating from a template reuses the template's ID while no page has it, so re-adding a deleted starter restores `/today` or `/newspaper`; later copies get new IDs. `/today` and `/newspaper` open the owner's starter page through its template view, and say the page was deleted, with a link to Pages, when it's gone. `/today/paper` and its print view don't depend on the page. Today's command bar, setup welcome, notices and Paper link stay in `TodayTab`, so every page from the Today template has them, and the Today page follows Today's source-based visibility; with no sources the root falls back to Get started.
- Today's setup area uses Settings sections' `ConfiguredWhen` and `SetupActions`. Paused, syncing or broken sources still count when their feature is present. When every section's requirement reports no source, Today leads with **Get started**, headed by the primary choice or else the first available one. Otherwise, including when a requirement can't be read, it shows **Add sources**. Today promotes The Today Paper only once a requirement confirms a source exists. Contributed Today cards render nothing when their owner has no source of their kind; keep recovery, error and access-gap states visible.
- Connections reads each integration's description, capabilities and availability. An owning `IConnectionGroup` uses `ClaimsService` to claim providers in registration order and can report a `ServiceAttention` reason when a saved connection needs a disabled service. Unclaimed providers appear in **Other services**. Development-only providers go to **Development samples**, which is unavailable outside Development. Capabilities describe what a provider contributes, not consent or server availability; keep `SetupCapabilities` for source setup.
- Owners describe saved connections with `IConnectionGroup`, registered via `TryAddEnumerable` in their pane input registration. `ConnectionGroups.InOrder` preserves registration order. Each group reads only its own user's data and supplies stable row IDs, attention reasons, a count label, reload topics, and typed controls for add, row detail and optional group settings. Shared code can collect attention rows without knowing which owner supplies them. Connections renders the groups and their controls.
- **The Today Paper** is a separate owner-only route (`/today/paper`). Its curation lives in the `TayOs.Today` module; the host page reads it through Core's `ITodayPaperSource`, `ITodayPaperCurations` and `ITodayPaperSchedule` (`TayOs.Today` namespace). `TodayPaperSource` assembles one typed edition from selected saved calendars, saved Needs you and version-matched briefing summaries, and the saved News digest with current News preferences and statement-level citations. Weather supplies the day's forecast text for the owner's default place through `ITodayPaperMastheadContributor`; it is never a story or a curation candidate. The forecast provider's required credit (`IForecastFeature.Credit`) is shown in the Weather pane, not in the Paper. Without the Weather module or a default place the masthead leaves it out, and a failed forecast shows a note instead. The edition loads after the browser supplies its time zone; both layouts render the same snapshot. Do not use Today’s refresh paths or fetch full content while reading.

  The reader can queue curation with the explicit **Curate with Copilot** action, or turn on a **Daily edition** schedule (`TodayPaperSchedule.cs`) with a local time and time zone. The schedule is stored per owner in `today.paper_schedules`; `TodayPaperScheduler` checks every minute for due owners through Core's `ITodayPaperDueOwners`, then, in each owner's scope, queues the same job for today's local edition date with request ID `today-paper-daily:<date>`. That per-owner idempotency key keeps restarts, repeated ticks and other instances from queueing a day twice. A `TodayPaperDailyAdmission` policy rechecks the schedule under the queue's owner lock, locks any active curation so the queue acknowledges the scheduled request as that run, and skips the day if a completed curation's saved edition date matches. Missed days aren't backfilled, and a time skipped by daylight saving runs at the first valid minute after it. The scheduler implements `IScheduledWork`, and each tick reads and advances the owner's schedule through `ITodayPaperScheduleStore`, so tests run single ticks against `InMemoryTodayPaperSchedules`. Both paths run a `CurateTodayPaper` job (`TodayPaperCuration.cs`), which sends bounded candidates (calendar facts, Needs you metadata and saved summaries, attributed News statements, never full bodies) to Copilot, validates its references, lead, priorities, layout and standfirst, then reads any nominated email through `IMessageBodyFeature` only after rechecking its owner-scoped mailbox and content version. Source access is rechecked before the prompt is sent and before the result is saved, and the run keeps no Copilot session files; its Copilot session is journaled like other jobs'. The selected stories, full text and masthead content are saved as the job result's `todayPaper` section, and the page rebuilds the curated edition from that snapshot. A failed or unavailable run leaves the last curated edition for the day, or the saved-source edition, in place. A recommended layout applies until the reader picks one.

  **Legal print preview** shows the selected edition on one sheet of US Legal paper (8.5 × 14 in, portrait) with a **Print this edition** action. `TodayPaperSheet` renders the print composition, and `today-paper.js` clones it into a sheet laid out at print size and fonts (`today-paper.css`), then measures each column. In Desk Edition, the feed and Inbox sections can move under either column first. While a column still overflows, it removes the lowest-priority optional matter in that column: feed stories, then Needs you items, then calendar names and locations. Only then does it replace the lowest-priority full message with its labeled saved summary or subject. A full message taller than a whole column is shortened first. The lead, each event's time and title, and nominated messages are never removed, and nothing is clipped, scaled or split. The sheet and the preview list what was left out or isn't in full. If required content still doesn't fit, the preview explains why, **Print this edition** stays disabled and printing produces only that explanation. Switching layouts measures the same snapshot again without curating. `TodayPaperPrintTests` prints both layouts with Chromium and checks the PDF itself.
- Test controller behavior in bUnit with fake inputs and a stubbed `PaneControlShell`. Inspect the definitions the controller passes to the shell, and invoke their typed callbacks on the renderer dispatcher. Keep a few rendered outcome tests per pane to check the wiring, but test shell layout and CSS only in shell tests. See [`WeatherTabTests`](../../tests/TayOs.Panes.Tests/Weather/WeatherTabTests.cs) for controller examples and [`PaneViewCompositionTests`](../../tests/os-web.Tests/PaneViewCompositionTests.cs) for host composition. For Weather and Ski unit choices, supply a fake `IBrowserLocalePreferences`; only the browser adapter test needs locale JS interop.

Today Paper content comes only from `ITodayPaperContributor` registrations. The screen and print
views use each section's descriptor for its presentation and display text; absent contributors
leave no placeholder sections. Saved curated editions must contain their registered sections.

### Adaptive Cards

Use a `PaneCardControl` for read-only, structured output whose shape comes from an agent, job, or module. Keep typed controls for app-owned UI, stateful interactions, high-volume lists, and anything involving permissions or approvals.

```csharp
using TayOs.Cards;

var card = Card.Create().Text("**Daily briefing**", heading: true)
    .Facts(new Fact("Unread", "12")).Build(fallbackText: "Daily briefing: 12 unread");
var control = new PaneCardControl("briefing", PaneRegion.Main, card);
```

For a module-owned Today card, implement `ITodayCardContributor` from Core and register it with
`builder.TayOs.AddTodayCardContributor<T>()` from `TayOs.Plugins`. Each scoped contributor describes
its stable, app-unique ID, picker `Title`, `TodayCardPlacement`, order, refresh topics and fallback text, then returns
a `Card` from `GetCardAsync` with that fallback passed to `Build`. Today reloads that card only for
its declared topics, isolates a failed contribution with its fallback text, and clears cached cards
when the pane owner changes. The contributor uses the handed user, not an owner ID from the caller.
Override `GetCardAsync(ITayOsUser user, CancellationToken)` to read the owner Today opened; Photos' "On this day" card does.
Existing Razor Today cards do not need to be converted.

For incoming JSON, use only `CardParser.Parse(json)`. On `CardParseResult.Success`, use the returned `Card`; on `CardParseResult.Failure`, use the typed `Reason` and show the source's plain-text result or an explicit unavailable state. For generated output, put `<CardView Model="card" />` inside `CopilotOutput` in the presenting control to preserve the provenance label. Each `CardView` has its own error boundary and shows the card's fallback text (or an unavailable message) if rendering fails.

The supported Adaptive Cards subset accepts versions 1.0–1.5 and these elements:

| Element | Supported | Builder |
|---|---|---|
| `TextBlock` | `text`, heading `style`, `isSubtle` | `Text(…)` |
| `FactSet` | `facts` with `title` and `value` | `Facts(…)` |
| `Container` | nested `items`, `style` | `Container(…)` |
| `ColumnSet` | `columns` with `items`, `style`, and `width` of `auto`, `stretch` or a weight (pixel widths render as `auto`) | `Columns(…)` |
| `Table` | `rows` of `cells` with `items`, `firstRowAsHeader`, `showGridLines` (column widths are left to the browser) | `Table(headers, rows…)` |
| `RichTextBlock` | `inlines` of strings or `TextRun`s with `weight: "bolder"`, `italic`, `strikethrough`, `underline`, `fontType: "monospace"`, `isSubtle` | `RichText(…)` |
| `Image` | `https` `url`, required `altText`, `size` | `Image(…)` |
| `ActionSet` | see [Card actions](#card-actions); card-level `actions` render as a trailing action set | `ActionSet(…)` |

Text, facts and text runs support non-nested `**bold**`, `*italic*`, and `` `code` ``; all text is encoded. HTML in renderable fields is rejected. Other inline Markdown isn't rendered. Container and column styles use dashboard theme tokens and status tones; card-supplied colors, highlights, background images and pixel sizes are ignored. Columns stack when the card is narrower than 30rem, and tables scroll horizontally in a focusable, labeled region with `th scope="col"` headers.

Images load only from approved sources, so a card can't load tracking pixels. An `Image` without `altText` fails with `CardFailure.MissingAltText`, and a source that isn't an absolute `https` URL without credentials fails with `UnsafeUrl`. `CardImagePolicy` approves a source only when its host is listed in `Cards:Images:AllowedHosts` (`images.example.com` or `*.example.com`), and fetches approved sources through `Cards:Images:ProxyUrl` as its `url` query parameter when a proxy is configured. A proxy never makes an unlisted source eligible, and nothing is allowed by default. The browser never contacts the source or the proxy: the host's `ICardImageStore` fetches approved images on the server, without cookies, credentials or redirects, only from public addresses (the configured proxy may be private), within 10 seconds including queue time, 5 MB and 32 pending downloads. It keeps PNG, JPEG, GIF and WebP images (checked by signature, never SVG) in a bounded 64 MB memory cache for the source's `max-age` or `Expires`, at most 1 hour, and doesn't keep `no-store`, `no-cache` or already-stale responses. Cache entries and keys belong to the owner who loaded them, so a signed or owner-specific source is never readable by another owner. The card renders the cached copy from the owner-authorized `/cards/images/{key}` endpoint under a random key; an unknown, expired or other owner's key returns 404. If a lazy image's entry expired before the browser requested it, the card asks once for a fresh URL. Blocked images, images that can't be fetched and images that fail to load show their alt text, and failed fetches aren't retried for a minute.

##### Private account images

An image from one of the owner's connected accounts, such as an Immich photo, is an `AccountImage` built with `CardBuilder.AccountImage(AccountImageReference, ImageSize)`. An `AccountImageReference` names the account alias, an `ImageRef` (the provider's opaque key and a `Thumbnail` or `Preview` variant, never an original) and required alt text; it never holds bytes or a URL. `CardWriter.Save` writes only a numbered slot (`TayOs.AccountImage`) into the card JSON and returns the references as `CardImages`, bound to that exact JSON by its SHA-256 digest. `JobResult.WithCard` and `RecommendationItem.WithCard` keep both, and panes pass them to `StoredCards.Read(json, images)`. A slot in any other JSON, including a card a model wrote or an edited card, shows only its alt text, and `CardImagePolicy` never loads an `/images/v{n}.` handle URL from an `Image` element: it decodes the path once, refuses any escape that remains, and compares it without regard to case after collapsing dot segments and repeated or back slashes. Today's paper stores the same reference in `PaperArticle.Image`. An account image can carry an https `SelectAction` link (`CardBuilder.AccountImage(source, size, selectAction)`), saved as Adaptive Cards' `selectAction` and rendered as a link that opens in a new tab. It follows the same `CardActionRules` as other links; a parsed `selectAction` that isn't an `Action.OpenUrl` is dropped, and an unsafe URL rejects the card.

`AccountImageView` asks the cascaded user's `IAccountImageLinks` for `/images/{handle}`. A handle is HMAC-SHA256 signed over the owner, alias, current grant revision, variant and key, under a shared key that rotates every 30 days and verifies for two more days. Another owner's handle, a reconnected or removed account and a retired key all get the same `404` with `no-store`. The endpoint binds the account, calls its `IAccountImageFeature`, and serves only PNG, JPEG, GIF and WebP (checked by signature before and after EXIF, XMP, IPTC and comment metadata is stripped, never SVG), up to 5 MB, with `Cache-Control: private, max-age=86400`, `Vary: Cookie` (so a browser never reuses one sign-in's copy for another), an ETag of the served bytes, `nosniff`, `Content-Security-Policy: default-src 'none'; sandbox` and `Cross-Origin-Resource-Policy: same-origin`. Images stay in a per-replica 128 MB memory cache for an hour, at most 24 MB per owner, keyed by revision; fetches are limited to 2 per account and 8 overall within 10 seconds, and saturation returns `503` with `Retry-After`. Only a provider binding, Core's contract and the host endpoint may reference `IAccountImageFeature`, so modules, agents and AI tools never get image bytes; `ProviderBoundaryTests` enforces this.

#### Card actions

Cards support `Action.OpenUrl`, `Action.Submit` and `Action.Execute`, with `title`, `isEnabled`, and `positive` or `destructive` style. Both render as `PaneButton`s. Other action types use their `fallback` action or are dropped.

- `Action.OpenUrl` accepts only absolute `https` URLs without credentials; anything else fails with `CardFailure.UnsafeUrl`. Links open in a new tab with `rel="noopener noreferrer"`.
- `Action.Submit` and `Action.Execute` carry only a `verb` (lowercase dot- or dash-separated, such as `mail.archive`) and an optional flat `data` object of up to 16 string, number or boolean values. Invalid verbs fail with `InvalidAction` and other payloads with `InvalidActionData`. Limits are in `CardActionRules`. A submit action without a verb uses its fallback.
- Build actions with `CardAction.OpenUrl(…)` and `CardAction.Submit(…)` in `Card.Create().ActionSet(…)`; the builder applies the same rules.

A pane enables submit actions by passing its dispatch to the control: `new PaneCardControl(id, region, card) { Actions = CardActions }`. `ControlPane.CardActions` runs each action through the pane's `Handle(...)`, in the circuit's user scope, with the pane's `Lifetime` token, so actions are cancelled when the pane is disposed. Actions captured for a previous owner are refused. A verb with no registered handler, or a card without `Actions`, renders its submit buttons disabled. Links don't need a handler.

`AddPaneView` registers the circuit's `ICardActionHandlerResolver`. Hosts rendering a control pane
directly register it with `AddCardActionHandlerResolver`.

Register one scoped handler per verb, next to the feature that owns it. A module uses
`builder.TayOs.AddCardActionHandler<T>()` from `TayOs.Plugins`:

```csharp
internal sealed class ArchiveCardAction(IMailArchive archive) : ICardActionHandler
{
    public string Verb => "mail.archive";

    public async Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken)
    {
        if (!request.Data.TryGetValue("messageId", out var id))
            return CardActionResult.Failed("This card is missing its message.");
        return await archive.ArchiveAsync(user, id, cancellationToken)
            ? CardActionResult.Done("Archived.")
            : CardActionResult.Failed("The message couldn't be archived.");
    }
}

builder.TayOs.AddCardActionHandler<ArchiveCardAction>();
```

A handler must treat the request as untrusted input. Validate the data, use the `ITayOsUser` handed to `RunAsync` (never an owner from the card or DI), and keep every server-side capability, connected-account grant and explicit-approval check the typed path already has. A card can request an action but can never approve one: a mailbox or calendar change that needs approval must still go through its approval flow. The returned message is shown as plain text below the actions.

Test action validation in `CardParserTests` and dispatch through a fake pane with a fake handler in `AdaptiveCardTests`.

JSON input is limited to 64 KiB of UTF-8, 40 levels of JSON nesting, 16 levels of rendered elements, and 128 typed nodes excluding the outer card (including fallback candidates, typed nodes in ignored fields, and columns, rows, cells and inlines that omit their type). An unsupported element or unmet `requires` uses its replacement, honors `"fallback": "drop"`, or propagates to its parent; at the card root it uses plain `fallbackText` or fails. A column or table cell with unsupported content uses its own `fallback` (a replacement or `"drop"`) before its `ColumnSet` or `Table` falls back, and every child is still validated first. A newer card version uses plain `fallbackText` if present. Invalid JSON, HTML in supported text, and exceeded input bounds aren't recovered with fallback.

Test validation in `tests/TayOs.Core.Tests/CardParserTests.cs` and rendering through a fake shared-shell contribution in `tests/TayOs.Panes.Tests/AdaptiveCardTests.cs`.

#### Job result cards

A job handler, including one in a module, can attach a card to its result and to each recommendation. Build it with `Card.Create()` and save it with `JobResult.WithCard(card)` or `RecommendationItem.WithCard(card)`, which write the card's Adaptive Card JSON with `CardWriter.Write`:

```csharp
var recommendation = new RecommendationItem(id, "Archive newsletters", "Five weekly digests")
    .WithCard(Card.Create().Text("Archive newsletters", heading: true)
        .ActionSet(CardAction.Submit("Archive", "mail.archive", new Dictionary<string, string> { ["messageId"] = messageId }))
        .Build("Archive newsletters: five weekly digests"));
var result = new JobResult(summaries, [recommendation], 1, 0).WithCard(resultCard);
```

The optional `CardJson` fields are saved in `Jobs.Result` only when set, so results saved before cards load and show as they did. `WorkItemProgress.ResultCardJson` carries the result's card to panes. The Queue job detail shows the result card in place of its summaries and each recommendation's card in place of its title and description. Today's Recommended actions and Mail's Copilot summary do the same. `CardWriter.Write` refuses a card whose JSON exceeds the parser's 64 KiB limit. Each pane reads the JSON with one `StoredCards` per pane or component, calling `NextRender()` before each render's reads so shown cards keep their action state; it uses `CardParser.Parse`, and a missing or invalid card shows the plain list instead and doesn't affect the rest of the view. Today keeps its shared list when no recommendation has a valid card. Submit actions run only through the pane's `CardActions` and a registered `ICardActionHandler`; unregistered verbs render disabled. Keep the title, description and summaries meaningful, because they're the fallback.

Mail's selected-message summary saves a card with the summary and facts for who's asking, what and when it's due, and the Copilot cleanup chat saves its reply as a card with what Copilot looked up and proposed. Neither card has actions; cleanup changes still go only through the typed preview and its approval. **Agent sessions** shows a tool result as a card only when the result itself is a valid Adaptive Card, without action dispatch, and keeps the JSON tree for everything else.

### Pane layout components

Build pane UIs from the shared components in `src/TayOs.Panes/Layout` (namespace `TayOs.Components.Panes.Layout`), so every pane looks and behaves the same:

| Component | Use |
|---|---|
| `PaneLayout` | Underlying shell with `CommandBar`, `Rail`, main content and `Detail` slots. It responds to the pane's own width (a `pane` container query), not the viewport: under 56rem a pane with both a rail and a detail folds the rail behind a labeled toggle above side-by-side list and detail, and under 48rem the regions stack, the rail sits behind its toggle before the content and opens as a sheet over the list with a Done button (Escape or a tap outside also closes it, focus stays inside while it's open and returns to the toggle), an unselected placeholder detail is hidden and selection switches between the list and its detail. `PaneControlShell` fills these slots and owns the control layout. |
| `PaneCommandBar` | `role="toolbar"` header with a title, an optional badge, filters (child content) and `Actions`. |
| `PaneRail`, `PaneRailSection`, `PaneRailItem` | Navigation between views or filters, with `aria-current`, counts and an optional footer. |
| `PaneDetail` | Detail or reading pane for the selected item, with a placeholder when nothing is selected and an actions toolbar. Set `EmptyState` to `loading` or `notice` when `EmptyText` reports progress or a failure, so narrow panes don't hide it as an idle placeholder. |
| `PaneState` | Empty, loading, notice and error messages with the right ARIA role, a `data-state` value and an optional retry action. |
| `PaneCard` | Card landmark with a labelled, focusable fragment destination, optional count, and opt-in body collapse. Use a stable `HeadingId` to remember its state in the browser. |
| `PaneCardList` | Renders the first five items by default (override with `Limit`) and offers Show all / Show fewer when needed. Give it a stable `ListId` for its separate browser preference. |
| `PaneTree` | Keyboard-navigable, filterable `PaneTreeNode` hierarchy with independent optional checkboxes. Give nodes stable keys unique within the tree. Own `CheckedKeys` in the caller and update them in `OnCheckChanged`. Supply eager `Children` or mark a node `HasUnloadedChildren` and provide `LoadChildren`; filtering and checked-descendant indicators use known nodes. Use `@key` on the component when switching datasets to reset cached children and expansion. |
| `CopilotOutput` | Container that marks content as generated by Copilot. |
| `StatusChip`, `StatusTones` | Status pills, plus one tone per job status. |

Keep components small and single-purpose. The controller owns feature data and lifecycle; the shared control shell owns composition, layout, and per-control error boundaries. Presentational components take parameters and `EventCallback`s. Put async workflow state in a plain class owned by the controller or component (for example [`InboxBriefingState`](../../src/TayOs.Panes/Mail/InboxBriefingState.cs)); track selection changes and cancel obsolete work on input changes or disposal. Use CSS isolation per renderer and `Virtualize` for long lists.

`JobLogState` owns the selected job's log request and terminal-result cache. The dashboard's per-`Home` `DashboardJobWatcher` owns the current owner's job snapshot. It watches only the Jobs topic and re-renders the dashboard only when the snapshot changes. On an owner change, the shell keeps the selected tab but remounts the pane to clear the previous owner's state. Neither unit owns durable job state or approvals.

Panes reload their own saved data by watching the topics it comes from. In the controller, call `Watch(topic, reload)` during initialization, or pass several topics to reload once for any of them. The watch follows the cascaded user's changes through `User.Changes`, runs the reload on the renderer, re-renders afterwards and stops when the pane is disposed. Overlapping changes run one more reload. Handle expected failures inside the reload through `IPaneFailures`; anything it throws reaches the error boundary. Mail, Calendar, News, Today, Queue and Accounts watch the Inbox, Calendar, News, Jobs and Account topics they show. Override `DisposeControls()` for additional controller cleanup; `ControlPane` cancels `Lifetime` automatically.

Stores publish through `IOwnerChangePublisher` after the write commits. `ChangeTopic` is a
case-sensitive name, optionally narrowed to one connection alias. Consumers use the scoped
`IOwnerChanges.Watch(topic)` before reading, then get a fresh one-shot token after each
invalidation. An alias-specific publish also wakes the owner's broad topic, but not another
alias or user. Signals are local to the process; tokens also expire after five seconds so reads
catch changes from other replicas. For example, Mail watches Inbox and Account to refresh its
saved Inbox and the available connections. A bound `IConnectedAccount` carries its account
topic's `ChangeToken`; discard it on invalidation and resolve it again. The job worker and Inbox
triage scheduler keep separate wake-up signals.

`TayOs.Panes` ships its scoped CSS as static web assets. [`App.razor`](../../src/os-web/Components/App.razor)
loads the host's `TayOs.styles.css` bundle, which imports the pane styles from `_content/`, alongside
`appearance.js` and `themes.css`. Today serves its time-zone module at `_content/TayOs.Panes/today.js`.

## Dashboard themes

The web app uses standard CSS custom properties in two stylesheets, loaded from `App.razor`:

- `src/os-web/wwwroot/themes.css` holds the color palettes (`data-theme` on `<html>`): semantic
  color tokens such as `--surface`, `--text`, `--accent` and the `--shadow` color. Palettes hold
  colors only.
- `src/os-web/wwwroot/designs.css` holds the design style (`data-design` on `<html>`): shape,
  elevation, typography, density, strokes, focus and interaction states, and how navigation,
  lists, cards, buttons, fields and switches look. Fluent is defined on `:root`, so it's the
  default and the fallback for a missing or unknown attribute. Material and Cupertino override
  the tokens in their own `:root[data-design="..."]` rules.

The three styles differ well beyond radius and shadow:

| Part | Fluent (default) | Material | Cupertino |
|---|---|---|---|
| Navigation | Neutral selected item with an accent bar (an underline on horizontal tabs), small corners | Pill-shaped tonal indicator | Selected item filled with the accent |
| Lists | Full-width 1px dividers, compact rows | No dividers; roomier rows | Hairline dividers, taller rows |
| Cards and surfaces | Stroked panes and cards, cards with a light shadow | Elevated, borderless panes and cards; cards are tinted with the accent | Panes take the page background; cards are borderless, unshadowed groups on it |
| Buttons | Outlined secondary, 4px corners, outlined destructive | Outlined pill secondary with accent label, tonal destructive | Borderless accent-tinted secondary, plain destructive label |
| Fields and switches | Stroked fields with a stronger bottom edge and accent underline on focus; small outlined switch | Filled fields with a bottom indicator; tall pill switch whose thumb grows | Rounded, evenly stroked 44px fields; wide switch that fills with the success color |
| Type | Semibold headings, compact scale | Large regular headlines, medium labels, tracked buttons | Bold, tightly tracked titles |
| Focus | 2px text-colored ring with an inner surface ring | 3px accent ring, offset 2px | 4px soft accent halo that hugs the control |

Font stacks are local only. Each style lists its preferred font and then local relatives (Fluent:
Segoe UI, Selawik, Noto Sans; Material: Roboto, Droid Sans, Arimo or Liberation Sans; Cupertino:
the Apple system font, Helvetica, Nimbus Sans). The type scale, weights and tracking differ too, so
the styles stay distinct when every preferred font is missing.

Shared form controls live in `app.css`; Blazor's isolated styles handle component layout and
consume the same tokens. Any style works with any palette, so design tokens reference palette
colors rather than defining their own.

| Group | Tokens |
|---|---|
| Shape | `--radius-xsmall`, `--radius-small`, `--radius`, `--radius-large`, `--radius-pill`; component shapes `--radius-button`, `--radius-field` (text fields and selects), `--radius-card` and `--radius-nav` (navigation items) |
| Surfaces | `--surface-pane`, `--pane-border-color` and `--pane-shadow` (a pane's outer surface); `--surface-card`, `--card-border-color`, `--card-border` and `--card-shadow` (cards and sections). All derive from palette colors |
| Elevation | `--elevation-1` (raised controls), `--elevation-2` (dialogs), `--elevation-3` (popovers and toasts), `--elevation-bar` and `--elevation-sheet` (bottom-docked surfaces) |
| Typography | `--font-body`, `--font-heading`, `--font-mono`, `--font-editorial`; `--type-h1`, `--type-h2`, `--type-h3`, `--heading-tracking`; `--heading-weight` (H1), `--title-weight` (H2), `--subheading-weight` (H3–H5); `--weight-label` (emphasized labels), `--weight-strong` (strong values) and `--weight-medium` (medium metadata) |
| Density | `--control-height-small`, `--control-height`, `--control-height-large`, `--field-min-height`, `--control-padding`, `--touch-target`, `--space-1`…`--space-6`, `--workspace-width`, `--gutter`, `--panel-padding` |
| Strokes and focus | `--control-border-width`, `--focus-ring`, `--focus-ring-width`, `--focus-ring-offset`, `--focus-ring-inner` (optional inner stroke for shared controls) |
| Selection | `--selected-indicator-width` (inset bar on the current row), `--selected-ring-width` (inset ring on the selected item) |
| Navigation | `--nav-selected-bg`, `--nav-selected-text`, `--nav-selected-weight`, `--nav-selected-indicator` (vertical navigation) and `--tab-selected-indicator` (horizontal tabs and segmented navigation) |
| Lists | `--separator` (from `--separator-width` and `--separator-color`) for row and section dividers, `--list-row-padding` |
| Buttons | `--button-bg`, `--button-text`, `--button-border-color`, `--button-weight`, `--button-font-size`, `--button-tracking`, `--button-hover-bg`, `--button-pressed-bg`; `--button-destructive-bg` and `--button-destructive-border-color` |
| Fields | `--field-bg`, `--field-border-color`, `--field-border-bottom-color`, `--field-focus-indicator` |
| Switches | `--switch-width`, `--switch-height`, `--switch-thumb`, `--switch-thumb-checked`, `--switch-track`, `--switch-track-border`, `--switch-thumb-color`, `--switch-track-checked`, `--switch-thumb-checked-color`, `--switch-thumb-shadow`. `app.css` styles every `input[type="checkbox"][role="switch"]` |
| States | `--state-hover` and `--state-pressed` (neutral controls), `--state-hover-accent` (accent-tinted controls), `--state-hover-filled`, `--state-hover-filled-text` and `--state-hover-filled-button` (filled primary links and pane actions, their text, and native filled buttons) |

**Panes use tokens only.** Pane and shell styles take radii, shadows, font stacks, font weights,
control heights, focus rings and hover backgrounds from these tokens, never literal values; `0`,
`none`, `inherit`, `normal` (a regular-weight reset) and `50%` circles are fine. Use `--separator`
for row and section dividers and the card tokens for card-like surfaces. No pane, controller or
renderer switches on the design style or palette. The printable Today
Paper (`today-paper.css` and `TodayPaper.razor.css`) keeps its newspaper weights and shadows, and
the weather radar map keeps its data styling; both are intentionally independent of the style and
its tokens. Calendar swatch colors also keep their own styling.

The theme and design are owner preferences. `wwwroot/designs.json` is the static, data-only catalog of styles:
each entry's stable `id` and `displayName`, in picker order, with the default (Fluent) first. A missing or
unknown saved style, including a retired one, renders as the default with no notice. The host embeds it
(it isn't served) and registers it as `DesignStyleCatalog`. `user.Design` (`IUserDesign`) reads the
owner's effective style and saves a new one through `user.Data`, rejecting IDs the catalog doesn't list;
the platform stores it in `dashboard_preferences` and publishes `IUserDesign.Changed` after the
commit. `IUserDisplayPreferences` uses the same owner-scoped row for Theme and Display time zone,
and publishes its own change topic after commit. `App.razor` renders the profile's `data-design` and
`data-theme` before first paint; signed-out pages use CSS defaults. `AppearanceSync` applies later
changes to an open dashboard. The former browser-local theme key is ignored.
To add a style, add a `:root[data-design="..."]` rule to `designs.css` that sets only tokens and an
entry to `designs.json`; no C# or pane changes are needed.

Keep literal palette colors out of pane styles. To add a theme, add a `:root[data-theme="..."]`
rule in `themes.css` and a matching entry in `DashboardTheme.Choices`. Set `color-scheme` for native
form controls and check text, controls, and focus contrast on every surface. Fonts come from
local system font stacks only; don't add web fonts or external requests.
