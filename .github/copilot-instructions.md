# Project guidance

This repo is set up around a minimal .NET Aspire orchestration model. Treat the AppHost project as the composition root for local development and service wiring.

## Aspire rules
- Keep the app host in `src/TayOs.AppHost` and use it to register all runtime dependencies.
- Prefer `builder.AddProject(...)`, `builder.AddContainer(...)`, and `WithReference(...)` patterns from .NET Aspire rather than hardcoding local service URLs in application code.
- Keep application projects focused on business logic and frameworks; do not couple them directly to local infrastructure setup or deployment topology.
- When introducing new dependencies (databases, APIs, queues, caches, background workers), add them to the AppHost first and then reference them from the consuming project.
- Use environment variables and service discovery instead of ad hoc connection strings in app startup code when Aspire can provide the dependency.

## Current topology
- `src/os-web` is the web application.
- `src/TayOs.AppHost` orchestrates the app and can grow to include other services as needed.

## Validation
- Build the app host and consumer projects after changes.
- Prefer `dotnet build` for targeted validation over broad repo-wide commands.
