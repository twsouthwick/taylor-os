# Developing Taylor OS

For self-hosting and production operations, see the [README](README.md) and
[operations guide](deploy/OPERATIONS.md). This page is the entry point to the contributor guides.

## Developer quick start

1. Install the [prerequisites](docs/developer/development.md#prerequisites).
2. Build the dashboard and run the database-free unit tests:

   ```bash
   dotnet build src/os-web/os-web.csproj --nologo
   dotnet test taylor-os.slnx --filter 'Category!=Integration'
   ```

3. [Start the AppHost](docs/developer/development.md#run-locally) with the development sign-in
   provider. Connected accounts and optional services are not required for the first run.
4. Choose the [architecture](docs/developer/architecture.md), [modules and jobs](docs/developer/modules-and-jobs.md),
   [dashboard](docs/developer/dashboard.md), [data and persistence](docs/developer/data-and-persistence.md),
   [feature chains](docs/developer/features-and-chains.md), or
   [connected accounts and providers](docs/developer/connected-accounts-and-providers.md) guide.
   Use the [test README](tests/os-web.Tests/README.md) to select focused checks and follow the
   [test structure conventions](tests/os-web.Tests/README.md#test-structure): sentence-style names,
   explicit Arrange/Act/Assert with one Act, and outcome assertions through public APIs. Use
   PostgreSQL only for behavior that needs it; [coverage is report-only](tests/os-web.Tests/README.md#coverage-report).

## Repository map

| Area | Source of truth |
|---|---|
| Web host and composition | [`src/os-web`](src/os-web/), [`Program.cs`](src/os-web/Program.cs) |
| Local runtime composition | [`src/TayOs.AppHost`](src/TayOs.AppHost/), [`Program.cs`](src/TayOs.AppHost/Program.cs) |
| Shared contracts and extension points | [`TayOs.Core`](src/TayOs.Core/), [`TayOs.Plugins`](src/TayOs.Plugins/) |
| Platform persistence and jobs | [`TayOs.Data`](src/TayOs.Data/), [`TayOs.Data.Postgres`](src/TayOs.Data.Postgres/), [`TayOs.Jobs`](src/TayOs.Jobs/) |
| Product modules | [`src`](src/) |
| External providers | [`src/Providers`](src/Providers/) |
| Dashboard panes | [`src/TayOs.Panes`](src/TayOs.Panes/); tests in [`tests/TayOs.Panes.Tests`](tests/TayOs.Panes.Tests/) |
| Layer and package rules | [`Directory.Build.targets`](Directory.Build.targets); enforced by [`ProviderBoundaryTests`](tests/os-web.Tests/Unit/ProviderBoundaryTests.cs) |

## Contributor guides

- [Architecture](docs/developer/architecture.md): project boundaries, ownership, application workflows, and service registration.
- [Modules and jobs](docs/developer/modules-and-jobs.md): adding modules, jobs, agent runs, tools, and module primitives.
- [Dashboard](docs/developer/dashboard.md): panes, controls, Settings, visibility, cards, and themes.
- [Development](docs/developer/development.md): prerequisites, local Aspire, optional integrations, builds, and tests.
- [Data and persistence](docs/developer/data-and-persistence.md): current-user scope, migrations, model plugins, and feed state.
- [Feature chains](docs/developer/features-and-chains.md): feature contexts, ordering, keyed hosts, and feature-binding examples.
- [Connected accounts and providers](docs/developer/connected-accounts-and-providers.md): account capabilities, provider authoring, and provider HTTP clients.

For production configuration, backups, upgrades, and monitoring, use
[deploy/OPERATIONS.md](deploy/OPERATIONS.md). For HTTP API and persistence behavior, see
[`src/os-web/Data/README.md`](src/os-web/Data/README.md). Aspire runtime resource wiring belongs in
[`src/TayOs.AppHost/Program.cs`](src/TayOs.AppHost/Program.cs).
