# .NET Aspire orchestration instructions

Use .NET Aspire as the default way to compose this application and any new sibling services.

- The AppHost is the runtime composition root for local development.
- Add new projects with `builder.AddDotnetProject(...)` and new services with `builder.AddContainer(...)`, `builder.AddRedis(...)`, `builder.AddPostgres(...)`, or similar Aspire resources.
- Keep service discovery and environment wiring in the AppHost; avoid custom `localhost` or hardcoded ports in application code.
- When a service is needed, prefer registering it in the AppHost and then referencing it with `WithReference(...)` or `WithEnvironment(...)` from the consuming project.
- Do not add ad hoc startup scripts, local Docker orchestration, or bespoke config loading if Aspire can express the same dependency topology declaratively.

The repository currently has:
- `src/os-web` for the web application
- `src/TayOs.AppHost` for orchestration and service composition

If more services are introduced, add them in the AppHost and keep the application projects ignorant of orchestration details.
