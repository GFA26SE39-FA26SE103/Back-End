# Supermarket Ops — Backend

ASP.NET Core API for supermarket monitoring, operational response, staff scheduling and performance reporting.

Part of **Supermarket Ops**, the AI-Powered Smart Supermarket Operations Monitoring System (FA26SE103 / GFA26SE39).

[Backend](https://github.com/GFA26SE39-FA26SE103/Back-End) · [Web](https://github.com/GFA26SE39-FA26SE103/Front-End) · [Mobile](https://github.com/GFA26SE39-FA26SE103/Mobile) · [AI Service](https://github.com/GFA26SE39-FA26SE103/AI-Service) · [Database](https://github.com/GFA26SE39-FA26SE103/Database)

## Responsibilities

- Manage floors, zones, cameras, monitoring configuration and reference catalogs.
- Evaluate observations from the private AI service and coordinate operational events, incidents, SLA policies and Tasks.
- Handle Task offers, execution, evidence, verification and notifications.
- Support Staff shifts, check-in/out, swap/cover requests and Manager reporting.
- Send authenticated SignalR change hints so clients can refresh their existing REST views.

## Architecture

The Backend uses a layered structure with separate API, application, domain and infrastructure projects. SQL Server holds persistent business data; Redis supports caching. The Python AI service handles video analysis, not business-state persistence.

```text
src/
  Supermarket.Api/             HTTP endpoints, authentication and composition
  Supermarket.Application/     Use cases, contracts and orchestration
  Supermarket.Domain/          Domain models and business rules
  Supermarket.Infrastructure/  EF Core persistence, integrations and workers
tests/Supermarket.Tests/       Automated tests
scripts/                      Local startup and database scaffolding
docs/                         API contracts, validation and deployment guides
```

## Prerequisites

- .NET 10 SDK; target framework is declared in [Directory.Build.props](Directory.Build.props).
- An approved SQL Server database with the matching schema from the [Database repository](https://github.com/GFA26SE39-FA26SE103/Database).
- PowerShell for the supplied local startup script.
- Feature-specific services when required: Redis, FFmpeg, the AI service and configured media/notification providers.

## Quick start

Run from the repository root against a development database, not the shared Main database.

1. Restore packages:
   ```powershell
   dotnet restore --configfile NuGet.Config
   ```
2. Copy [appsettings.Local.example.json](src/Supermarket.Api/appsettings.Local.example.json) to `src/Supermarket.Api/appsettings.Local.json` **only if the local file does not already exist**.
3. Fill in `ConnectionStrings:SqlServer`, a private `Jwt:Key` and any integrations needed for your task.
4. Start the API:
   ```powershell
   ./scripts/Start-Local.ps1
   ```

The supplied HTTP launch profile uses `http://localhost:5080`. API routes are under `/api`; Swagger is at `/swagger` when enabled. The startup script does not create or migrate the database. Provisioning the first Administrator is a separate, deliberate step; see the [startup script](scripts/Start-Local.ps1) before using its bootstrap option.

## Configuration

Non-secret defaults live in [appsettings.json](src/Supermarket.Api/appsettings.json). Local overrides are loaded from ignored `appsettings.Local.json`; environment variables can override settings using double underscores.

| Setting | Purpose |
| --- | --- |
| `ConnectionStrings__SqlServer` | Connection to the intended database |
| `Jwt__Key` | Private token-signing key |
| `Cors__Origins__0`, … | Explicit Web origins allowed to call the API |
| `AiPreview__BaseUrl` / `AiPreview__InternalServiceKey` | Private AI endpoint and shared service credential |
| `Realtime__Enabled` | Enable the operations hub; defaults to `true` if omitted |

Keep passwords, signing keys, camera credentials and provider keys out of Git and logs. Camera credentials also depend on the ASP.NET Data Protection key ring; changing the JWT key does not replace it.

## Realtime updates

The authenticated hub is `/hubs/operations`. Messages invalidate client views; REST remains authoritative for commands and data retrieval. Clients retain reconnect/resync and polling fallback. Video transport is separate from SignalR.

The reverse proxy must preserve hub paths and support WebSocket upgrades. See [realtime integration](docs/REALTIME_PHASE1.md). A passing API readiness check alone does not prove end-to-end WebSocket connectivity.

## Development and testing

```powershell
dotnet test --no-restore --filter "Category!=SqlIntegration"
dotnet publish src/Supermarket.Api -c Release --no-restore
```

SQL integration tests require an approved isolated environment. Do not run schema changes or destructive fixtures against shared databases.

This is a database-first project: review versioned SQL in the Database repository, apply it only to the approved target, then re-scaffold persistence models with the supplied tooling. Do not introduce code-first migrations as a shortcut.

## Documentation

| Topic | Guide |
| --- | --- |
| API routes and contracts | [API](docs/API.md), [OpenAPI](docs/openapi.json) |
| Checkout configuration and AI protocol | [Checkout API](docs/CHECKOUT_API.md), [AI protocol](docs/CHECKOUT_AI_PROTOCOL.md) |
| Analytics and recommendations | [Analytics](docs/MANAGER_ANALYTICS_API.md), [Recommendations](docs/RECOMMENDATIONS.md) |
| Main / Dev deployment | [Main](docs/DEPLOY_MAIN.md), [Dev](docs/DEPLOY_DEV.md) |
| Validation evidence | [Validation](docs/VALIDATION.md) |
| Historical implementation notes | [Project context](docs/PROJECT_CONTEXT.md), [previous README](docs/archive/README-before-2026-12-17.md) |

Deployment workflows can run on branch pushes; read the relevant runbook before publishing. API deployment does not implicitly migrate SQL or deploy the AI service and clients.

## Working on this repository

Read [AGENTS.md](AGENTS.md) and the relevant API contract before changing behavior. Coordinate schema and cross-repository changes with the team. Keep test evidence tied to its actual revision and environment rather than treating historical results as production acceptance.
