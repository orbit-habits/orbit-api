# Orbit API

The REST API of Orbit. It runs at `api.useorbit.org`.

## Stack

.NET, C#, PostgreSQL through EF Core, MediatR, FluentValidation, JWT Bearer, OpenAI .NET SDK (Responses API, GPT-6 Luna at low reasoning), Stripe.net, Firebase Admin SDK (FCM), Lib.Net.Http.WebPush (VAPID).

Never upgrade `Stripe.net` to a new major version without a new webhook endpoint. An endpoint keeps the API version of its creation.

## Architecture

The four projects are `Orbit.Api` → `Orbit.Application` → `Orbit.Domain` ← `Orbit.Infrastructure`. MediatR runs the commands and the queries. Each feature has its own folder in `Orbit.Application`. Infrastructure holds a generic repository and a Unit of Work. `Orbit.Api`, `Orbit.Application` and `Orbit.Infrastructure` each have an `AGENTS.md`. Read it before you edit that project.

- Build a domain entity only through its factory method, for example `Habit.Create()`. Give the entity no public setter.
- Keep Domain free of EF. Configure each entity in Infrastructure.

## Rules for all projects

These rules override a project rule that conflicts with them.

- **Timezone:** Get each user-facing date from `IUserDateService.GetUserTodayAsync(userId)`. The analyzer `ORBIT0004` fails CI on `DateOnly.FromDateTime(DateTime.UtcNow...)`.
- **Authorization:** A fallback policy requires an authenticated user on each endpoint. Mark a public endpoint with `[AllowAnonymous]` or `.AllowAnonymous()`.
- **Validation:** Add a validator in `Orbit.Application/<Feature>/Validators/` and a guard in the entity factory or update method. The backend is the source of truth.
- **Comments:** `ORBIT0001` fails CI on a narration comment. Keep only XML documentation and a WHY note with a URL. `dotnet format Orbit.slnx --include <files>` removes the rest.
- **Migrations:** A migration is append-only and idempotent. A raw `CREATE INDEX` needs `IF NOT EXISTS`. A raw `DROP INDEX` needs `IF EXISTS`. The rolling migration rules are in `tests/Orbit.Infrastructure.Tests/Persistence/RollingMigrations.md`.

## Cross-repo parity

The TypeScript consumer is the orbit-ui-mobile repository. It holds the Next.js web app, the Expo mobile app and `@orbit/shared`. Change the consumer together with the API.

| API change | Consumer change |
|---|---|
| New endpoint | `packages/shared/src/api/endpoints.ts` constant, a Server Action (web), an apiClient call (mobile), and a query key if the endpoint reads |
| New DTO field | The Zod schema in `packages/shared/src/types/*.ts` |
| Renamed or removed field | The Zod schema and each callsite in both apps |

Make a DTO change append-only and deploy the API first. A breaking change uses expand-contract and `AppConfig.MinSupportedVersion`. The procedure to raise the floor is in `infra/minimum-supported-version.md`.

## Git workflow

- Name a branch `feature/`, `fix/` or `chore/`. Never reuse a merged branch.
- End a pull request body with `Tracks orbit-habits/orbit-tickets#<n>`.
- `lefthook.yml` runs `dotnet format whitespace` and the dash check on the staged files. Run `lefthook install` once in each clone.

## Testing

- Use xUnit and FluentAssertions. Each new feature needs unit tests for its commands, queries, validators and domain logic.
- A handler test mocks at the ports. A relational query-shape test uses `SqliteOrbitDbContextFactory`. A test that needs Postgres behavior uses `tests/Orbit.Infrastructure.Tests/Persistence/PostgresTestDatabase.cs`.
- A test that sends real HTTP requests to the running API proves a change that no screen shows.
- `tests/Orbit.Infrastructure.Tests/Persistence/QueryRoundTripCountTests.cs` guards against N+1 queries. Read `tests/AGENTS.md` for the test accounts and the run commands.
