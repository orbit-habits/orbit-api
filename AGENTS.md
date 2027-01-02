# Orbit API

.NET, PostgreSQL through EF Core and MediatR: `Orbit.Api` → `Orbit.Application` → `Orbit.Domain` ← `Orbit.Infrastructure`. The apps that read it are in the repository `orbit-ui-mobile`.

## Commands

- Build and test: `dotnet test`, or `dotnet test --filter "FullyQualifiedName~<name>"`. `tests/README.md` has the test accounts.
- New migration: `dotnet ef migrations add <Name> --project src/Orbit.Infrastructure --startup-project src/Orbit.Api`.
- Run `lefthook install` once in each clone. It formats the staged files.

## Facts

- The day of a person comes from `IUserDateService.GetUserTodayAsync(userId)`, never from a UTC instant or the day of the server.
- Old phone apps stay installed, so a DTO only grows and the API goes live before the apps. A breaking change goes under v2 with its own DTOs. `infra/minimum-supported-version.md` has the procedure that retires an old app.
- A change of a DTO or an endpoint also changes `packages/shared/src/types` and `packages/shared/src/api/endpoints.ts` in `orbit-ui-mobile`.
- A migration only adds, runs again without an error (`IF NOT EXISTS`, `IF EXISTS`) and never changes after it ran. `tests/Orbit.Infrastructure.Tests/Persistence/RollingMigrations.md` has the rolling case.
- An MCP tool sends a mutation through `McpExecutorBridge`, which checks the policy and writes the audit row.
- A Stripe webhook endpoint keeps the API version of its creation, so a new major version of `Stripe.net` needs a new endpoint: `infra/stripe-webhook-version.md`.
- A branch starts with `feature/`, `fix/` or `chore/`. A pull request ends with `Tracks orbit-habits/orbit-tickets#<n>`.
